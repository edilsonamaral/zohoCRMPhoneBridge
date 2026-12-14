#!/usr/bin/env python3
"""
Migrates recorded call audio from the old Zadarma vendor DB into the new
voipuser_media.audiofiles store (mail.example.com), for a sample tenant.

Source (read-only, never written to):
    zadarma.recorded_calls / recording_files on 127.0.0.1

Destination (writes here only):
    voipuser_media.audiofiles + voipuser_media.zoho_audio_map on mail.example.com

Per call:
    - Every part (recording_files row) for a pbx_call_id is decoded and
      validated individually. Parts that fail to decode cleanly are dropped.
    - The remaining good parts are concatenated in part_index order (as raw
      PCM, to avoid container-level splice artifacts), then encoded once to
      Opus. One merged file -> one row in audiofiles.
    - If zero parts decode cleanly, the call is skipped entirely (logged).
    - Encode matches sipmain saveMixMonitorToDatabase.agi: dynaudnorm per
      channel (f=250:g=15:m=20:p=0.95:r=0.1), stereo sources stay stereo
      (left/right amerge), then libopus 8k VBR voip / frame_duration 60 /
      cutoff 4000. Source Zadarma blobs are typically 8 kHz mono MP3; those
      stay mono after dynaudnorm (sipmain's mix-WAV fallback, plus the same
      volume balance used on split files).

apiUniqueId = pbx_call_id (no part suffix -- there's only one merged file
per call now, matching Zoho's Voice_Recording__s URL format directly).
Confirmed directly against Zadarma's live Statistics API (/v1/statistics/pbx/,
see scripts/zadarma_client.py): the ID embedded in Zoho's Voice_Recording__s
URL (e.g. "out_8d94a04325daf1975708a4296e45aeddc15faa28") matches Zadarma's
own pbx_call_id field one-to-one -- not the epoch.sequence-style call_id
field (e.g. "1709247073.324877"), which never appears on the Zoho side.

Includes rows marked status='failed' when the failure is the known
stale-unique-key artifact (last_error references the old single-column
uq_pbx_call_id constraint, superseded by uq_file_part(pbx_call_id,
part_index)) -- confirmed these blobs download fine; the pipeline mislabels
them purely because of that leftover constraint.

Idempotent: skips any pbx_call_id whose apiUniqueId is already present in
zoho_audio_map. --redo deletes matching destination rows first (requires
--since) so a date window can be re-encoded.

Usage:
    python3 migrate_zadarma_audio.py [--limit N] [--dry-run]
    python3 migrate_zadarma_audio.py --since 2026-10-01 --until 2026-11-01 --redo
"""

import argparse
import subprocess
import sys
import threading
import uuid
from collections import OrderedDict
from concurrent.futures import ThreadPoolExecutor, as_completed

import pymysql
import pymysql.cursors

from db_credentials import load_db_credentials

_db = load_db_credentials()
SRC_HOST = "127.0.0.1"
SRC_DB = "zadarma"
DST_HOST = "mail.example.com"
DST_DB = "voipuser_media"
DB_USER = _db["user"]
DB_PASS = _db["password"]
ACCOUNT_CODE = "TENANT"
BATCH_SIZE = 200
FFMPEG_BIN = "/usr/bin/ffmpeg"

PCM_RATE = 8000
PCM_FORMAT = "s16le"
# Same dynaudnorm as sipmain saveMixMonitorToDatabase.agi (Sep 2026).
BALANCE = "dynaudnorm=f=250:g=15:m=20:p=0.95:r=0.1,aformat=sample_fmts=s16:channel_layouts=mono"
OPUS_ARGS = [
    "-c:a", "libopus", "-b:a", "8k", "-application", "voip",
    "-vbr", "on", "-frame_duration", "60", "-cutoff", "4000",
]


def probe_channels(blob):
    """Channel count from the container header. Defaults to 1 if probe fails."""
    proc = subprocess.run(
        [
            "ffprobe", "-v", "error", "-select_streams", "a:0",
            "-show_entries", "stream=channels", "-of", "csv=p=0", "pipe:0",
        ],
        input=blob[:65536] if blob and len(blob) > 65536 else blob,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    try:
        n = int((proc.stdout or b"").decode().strip().splitlines()[0])
        return n if n >= 1 else 1
    except (ValueError, IndexError):
        return 1


def decode_to_pcm(blob, channels):
    """Decodes a source blob to raw PCM at 8 kHz s16le with `channels`.
    Returns None if it doesn't decode cleanly."""
    proc = subprocess.run(
        [
            FFMPEG_BIN, "-v", "error", "-i", "pipe:0",
            "-ar", str(PCM_RATE), "-ac", str(channels),
            "-f", PCM_FORMAT, "pipe:1",
        ],
        input=blob,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    if proc.returncode != 0 or not proc.stdout:
        return None
    return proc.stdout


def encode_pcm_to_opus(pcm_bytes, channels):
    """Opus 8kbps VBR voip, matching sipmain saveMixMonitorToDatabase.agi.
    Stereo: per-channel dynaudnorm then amerge (left/right preserved).
    Mono: dynaudnorm on the single mix, then encode (no downmix flag)."""
    if channels >= 2:
        filt = (
            f"[0:a]channelsplit=channel_layout=stereo[s][h];"
            f"[s]{BALANCE}[a0];[h]{BALANCE}[a1];"
            f"[a0][a1]amerge=inputs=2[a]"
        )
        cmd = [
            FFMPEG_BIN, "-y", "-v", "error",
            "-f", PCM_FORMAT, "-ar", str(PCM_RATE), "-ac", str(channels),
            "-i", "pipe:0",
            "-filter_complex", filt, "-map", "[a]", "-ac", "2",
            *OPUS_ARGS, "-f", "ogg", "pipe:1",
        ]
    else:
        cmd = [
            FFMPEG_BIN, "-y", "-v", "error",
            "-f", PCM_FORMAT, "-ar", str(PCM_RATE), "-ac", "1",
            "-i", "pipe:0",
            "-af", "dynaudnorm=f=250:g=15:m=20:p=0.95:r=0.1",
            *OPUS_ARGS, "-f", "ogg", "pipe:1",
        ]
    proc = subprocess.run(
        cmd,
        input=pcm_bytes,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=True,
    )
    return proc.stdout


def connect(host, db):
    return pymysql.connect(
        host=host,
        user=DB_USER,
        password=DB_PASS,
        database=db,
        cursorclass=pymysql.cursors.DictCursor,
        autocommit=False,
    )


def fetch_existing_api_ids(dst_conn):
    with dst_conn.cursor() as cur:
        cur.execute("SELECT apiUniqueId FROM zoho_audio_map")
        return {row["apiUniqueId"] for row in cur.fetchall()}


def fetch_calls(src_conn, limit=None, since=None, until=None):
    """Groups recording_files parts by pbx_call_id, in part_index order,
    with each call's metadata from recorded_calls. Calls ordered by
    started_at (oldest first)."""
    where = [
        """(rf.status = 'done'
           OR (rf.status = 'failed'
               AND rf.byte_length > 0
               AND rf.last_error LIKE 'Duplicate entry%%uq_pbx_call_id%%'))"""
    ]
    params = []
    if since:
        where.append("rc.started_at >= %s")
        params.append(since)
    if until:
        where.append("rc.started_at < %s")
        params.append(until)
    sql = f"""
        SELECT rf.pbx_call_id, rf.part_index,
               rc.call_id, rc.started_at, rc.from_number, rc.to_number,
               rc.duration_sec
        FROM recording_files rf
        JOIN recorded_calls rc ON rc.pbx_call_id = rf.pbx_call_id
        WHERE {' AND '.join(where)}
        ORDER BY rc.started_at ASC, rf.pbx_call_id ASC, rf.part_index ASC
    """
    with src_conn.cursor() as cur:
        cur.execute(sql, params)
        all_rows = cur.fetchall()

    calls = OrderedDict()
    for row in all_rows:
        pbx_call_id = row["pbx_call_id"]
        if pbx_call_id not in calls:
            calls[pbx_call_id] = {
                "pbx_call_id": pbx_call_id,
                "call_id": row["call_id"],
                "started_at": row["started_at"],
                "from_number": row["from_number"],
                "to_number": row["to_number"],
                "duration_sec": row["duration_sec"],
                "part_indexes": [],
            }
        calls[pbx_call_id]["part_indexes"].append(row["part_index"])

    result = list(calls.values())
    if limit:
        result = result[:limit]
    return result


def fetch_blob(src_conn, pbx_call_id, part_index):
    with src_conn.cursor() as cur:
        cur.execute(
            "SELECT file_blob FROM recording_files WHERE pbx_call_id = %s AND part_index = %s",
            (pbx_call_id, part_index),
        )
        row = cur.fetchone()
        return row["file_blob"] if row else None


def build_merged_pcm(src_conn, call, warn):
    """Decodes and validates each part. Returns (pcm_bytes, channels) from
    the parts that decode cleanly (in part_index order), or (None, 0)."""
    good_pcm = []
    channels = 1
    for part_index in call["part_indexes"]:
        blob = fetch_blob(src_conn, call["pbx_call_id"], part_index)
        if not blob:
            warn(f"part_index={part_index} has no blob, skipping part")
            continue
        part_ch = probe_channels(blob)
        if not good_pcm:
            channels = part_ch
        elif part_ch != channels:
            warn(f"part_index={part_index} has {part_ch}ch, using {channels}ch")
        pcm = decode_to_pcm(blob, channels)
        if pcm is None:
            warn(f"part_index={part_index} failed to decode cleanly, dropping part")
            continue
        good_pcm.append(pcm)

    if not good_pcm:
        return None, 0
    return b"".join(good_pcm), channels


def delete_migrated(dst_conn, pbx_call_ids):
    """Removes existing tenant audiofiles + zoho_audio_map rows for the
    given pbx_call_id list, in small PK batches (blob table)."""
    if not pbx_call_ids:
        return 0
    ids = list(pbx_call_ids)
    deleted = 0
    chunk = 50
    with dst_conn.cursor() as cur:
        for i in range(0, len(ids), chunk):
            batch = ids[i:i + chunk]
            fmt = ",".join(["%s"] * len(batch))
            cur.execute(
                f"""
                SELECT a.id
                FROM audiofiles a
                JOIN zoho_audio_map m ON m.id_UUID = a.id_UUID
                WHERE m.accountcode = %s AND m.apiUniqueId IN ({fmt})
                """,
                [ACCOUNT_CODE, *batch],
            )
            row_ids = [r["id"] for r in cur.fetchall()]
            if not row_ids:
                dst_conn.commit()
                continue
            id_fmt = ",".join(["%s"] * len(row_ids))
            cur.execute(
                f"""
                DELETE m FROM zoho_audio_map m
                JOIN audiofiles a ON a.id_UUID = m.id_UUID
                WHERE a.id IN ({id_fmt})
                """,
                row_ids,
            )
            cur.execute(
                f"DELETE FROM audiofiles WHERE id IN ({id_fmt})",
                row_ids,
            )
            dst_conn.commit()
            deleted += len(row_ids)
            if deleted % 200 == 0 or i + chunk >= len(ids):
                print(f"[info] deleted {deleted} existing destination rows")
    return deleted


def migrate_call(dst_conn, src_conn, call, dry_run):
    pcm, channels = build_merged_pcm(src_conn, call, warn=lambda msg: print(
        f"[warn] pbx_call_id={call['pbx_call_id']}: {msg}", file=sys.stderr))

    if pcm is None:
        raise RuntimeError("no parts decoded cleanly -- call skipped")

    if dry_run:
        return

    opus_blob = encode_pcm_to_opus(pcm, channels)

    # The audiofiles trigger relies on MySQL's UUID_TO_BIN(), which does not
    # exist on this MariaDB server (confirmed: "FUNCTION UUID_TO_BIN does not
    # exist") -- so the trigger's NULL-fill branch is dead here. Generate and
    # supply id_UUID ourselves instead of relying on it.
    id_uuid = uuid.uuid4().bytes

    with dst_conn.cursor() as cur:
        cur.execute(
            """
            INSERT INTO audiofiles
                (accountcode, file, name, calldate, callername,
                 filesize, callernum, calleenum, cdruniqueid, id_UUID,
                 duration)
            VALUES (%s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s)
            """,
            (
                ACCOUNT_CODE,
                opus_blob,
                call["pbx_call_id"],
                call["started_at"],
                None,
                len(opus_blob),
                (call["from_number"] or "")[:15],
                (call["to_number"] or "")[:15],
                call["call_id"],
                id_uuid,
                call.get("duration_sec"),
            ),
        )

        cur.execute(
            """
            INSERT INTO zoho_audio_map (id_UUID, apiUniqueId, accountcode)
            VALUES (%s, %s, %s)
            """,
            (id_uuid, call["pbx_call_id"], ACCOUNT_CODE),
        )
    dst_conn.commit()


_thread_local = threading.local()


def get_thread_connections():
    """One src+dst connection pair per worker thread (pymysql connections
    aren't safe to share across threads)."""
    if not hasattr(_thread_local, "src"):
        _thread_local.src = connect(SRC_HOST, SRC_DB)
        _thread_local.dst = connect(DST_HOST, DST_DB)
    return _thread_local.src, _thread_local.dst


def process_call(call, dry_run):
    src_conn, dst_conn = get_thread_connections()
    try:
        migrate_call(dst_conn, src_conn, call, dry_run)
        return ("ok", call["pbx_call_id"], None)
    except Exception as ex:
        dst_conn.rollback()
        return ("error", call["pbx_call_id"], str(ex))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--limit", type=int, default=None,
                         help="Only process the first N calls (for testing)")
    parser.add_argument("--dry-run", action="store_true",
                         help="List what would be migrated without writing anything")
    parser.add_argument("--workers", type=int, default=4,
                         help="Number of parallel worker threads (default 4, matches CPU cores)")
    parser.add_argument("--since", metavar="YYYY-MM-DD",
                         help="Only calls with started_at >= this date")
    parser.add_argument("--until", metavar="YYYY-MM-DD",
                         help="Only calls with started_at < this date (exclusive)")
    parser.add_argument("--redo", action="store_true",
                         help="Delete existing destination rows in the date window, then re-encode. Requires --since.")
    args = parser.parse_args()

    if args.redo and not args.since:
        parser.error("--redo requires --since so the whole archive is not rewritten")

    setup_conn = connect(DST_HOST, DST_DB)
    existing = fetch_existing_api_ids(setup_conn)
    print(f"[info] {len(existing)} rows already present in zoho_audio_map")

    src_conn = connect(SRC_HOST, SRC_DB)
    calls = fetch_calls(src_conn, args.limit, since=args.since, until=args.until)
    src_conn.close()
    print(f"[info] {len(calls)} calls to consider"
          f"{' since ' + args.since if args.since else ''}"
          f"{' until ' + args.until if args.until else ''}")

    if args.redo:
        redo_ids = [c["pbx_call_id"] for c in calls if c["pbx_call_id"] in existing]
        print(f"[info] --redo: {len(redo_ids)} existing rows in window")
        if not args.dry_run:
            deleted = delete_migrated(setup_conn, redo_ids)
            print(f"[info] --redo: deleted {deleted} destination rows")
        todo = list(calls)
        skipped = 0
    else:
        todo = [c for c in calls if c["pbx_call_id"] not in existing]
        skipped = len(calls) - len(todo)
    setup_conn.close()
    migrated = 0
    failed = 0

    with ThreadPoolExecutor(max_workers=args.workers) as executor:
        futures = [executor.submit(process_call, call, args.dry_run) for call in todo]
        for future in as_completed(futures):
            status, pbx_call_id, err = future.result()
            if status == "ok":
                migrated += 1
                if migrated % BATCH_SIZE == 0:
                    print(f"[progress] migrated={migrated} skipped={skipped} failed={failed}")
            else:
                failed += 1
                print(f"[error] pbx_call_id={pbx_call_id}: {err}", file=sys.stderr)

    mode = "DRY RUN — " if args.dry_run else ""
    print(f"[done] {mode}migrated={migrated} skipped(already present)={skipped} failed={failed}")


if __name__ == "__main__":
    main()
