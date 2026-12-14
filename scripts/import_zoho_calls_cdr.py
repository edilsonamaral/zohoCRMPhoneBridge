#!/usr/bin/env python3
"""
Pulls every tenant call record from Zoho CRM (Calls module) and stores it
in zoho.tenant_cdr_import -- a standalone table, kept separate from any
live PBX-generated CDR (asterisk.cdr).

This exists because the Zadarma source DB only covers 2024-02-26 onward, but
Zoho CRM's own call history goes back to 2022-07-12. Zoho itself doesn't
serve recording audio for these older calls (the Voice_Recording__s field is
a PhoneBridge proxy URL that requires the original telephony provider's
extension to be alive -- Zadarma's no longer is), so this only recovers call
*metadata* to feed the CDR, not audio.

Re-runs are idempotent: existing zoho_call_id rows are upserted (ON DUPLICATE
KEY UPDATE), so this can be safely re-run to pick up new/changed calls.

Usage:
    python3 import_zoho_calls_cdr.py
"""

import json
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

import pymysql
import pymysql.cursors

from db_credentials import load_db_credentials

_db = load_db_credentials()
DB_HOST = _db["host"]
DB_USER = _db["user"]
DB_PASS = _db["password"]
DB_NAME = _db["database"]

CRM_API_BASE = "https://www.zohoapis.com/crm/v8/"
ACCOUNTS_TOKEN_URL = "https://accounts.zoho.com/oauth/v2/token"

FIELDS = ",".join([
    "id", "Call_Start_Time", "Call_Duration_in_seconds", "Call_Type",
    "From_Number__s", "To_Number__s", "Subject", "Voice_Recording__s",
    "Telephony_External_ID__s", "Outgoing_Call_Status", "Scheduled_In_CRM",
    "Owner", "Created_Time", "Modified_Time",
])

PBX_CALL_ID_RE = re.compile(r"/recording/([^/?]+)")

BATCH_SIZE = 200


def db_connect():
    return pymysql.connect(
        host=DB_HOST, user=DB_USER, password=DB_PASS, database=DB_NAME,
        cursorclass=pymysql.cursors.DictCursor, autocommit=False,
        charset="utf8mb4",
    )


def get_access_token(conn):
    with conn.cursor() as cur:
        cur.execute("SELECT * FROM zoho_credentials WHERE account_code='TENANT'")
        cred = cur.fetchone()
        cur.execute("SELECT * FROM zoho_tokens WHERE account_code='TENANT'")
        tok = cur.fetchone()

    data = urllib.parse.urlencode({
        "refresh_token": tok["refresh_token"],
        "client_id": cred["client_id"],
        "client_secret": cred["client_secret"],
        "grant_type": "refresh_token",
    }).encode()

    req = urllib.request.Request(ACCOUNTS_TOKEN_URL, data=data, method="POST")
    with urllib.request.urlopen(req) as resp:
        result = json.loads(resp.read())
    return result["access_token"]


def crm_get(token, path, params=None):
    url = CRM_API_BASE + path
    if params:
        url += "?" + urllib.parse.urlencode(params)
    req = urllib.request.Request(url, headers={"Authorization": f"Zoho-oauthtoken {token}"})
    try:
        with urllib.request.urlopen(req) as resp:
            body = resp.read()
            return {"data": []} if not body else json.loads(body)
    except urllib.error.HTTPError as e:
        body = e.read()
        if e.code == 204 or not body:
            return {"data": []}
        raise RuntimeError(f"HTTP {e.code}: {body.decode()}")


def extract_pbx_call_id(voice_recording_url):
    if not voice_recording_url:
        return None
    m = PBX_CALL_ID_RE.search(voice_recording_url)
    return m.group(1) if m else None


def to_mysql_dt(zoho_dt):
    """Zoho datetimes look like 2022-09-28T09:29:13-04:00 -- strip the
    timezone offset, MySQL DATETIME here is naive/local like the rest of
    this schema."""
    if not zoho_dt:
        return None
    return zoho_dt[:19].replace("T", " ")


def upsert_batch(conn, rows):
    if not rows:
        return
    sql = """
        INSERT INTO tenant_cdr_import
            (zoho_call_id, call_start_time, duration_seconds, call_type,
             from_number, to_number, subject, voice_recording_url,
             pbx_call_id, telephony_ext_id, outgoing_status, scheduled_in_crm,
             owner_name, owner_email, created_time, modified_time)
        VALUES (%s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s)
        ON DUPLICATE KEY UPDATE
            call_start_time=VALUES(call_start_time),
            duration_seconds=VALUES(duration_seconds),
            call_type=VALUES(call_type),
            from_number=VALUES(from_number),
            to_number=VALUES(to_number),
            subject=VALUES(subject),
            voice_recording_url=VALUES(voice_recording_url),
            pbx_call_id=VALUES(pbx_call_id),
            telephony_ext_id=VALUES(telephony_ext_id),
            outgoing_status=VALUES(outgoing_status),
            scheduled_in_crm=VALUES(scheduled_in_crm),
            owner_name=VALUES(owner_name),
            owner_email=VALUES(owner_email),
            created_time=VALUES(created_time),
            modified_time=VALUES(modified_time)
    """
    with conn.cursor() as cur:
        cur.executemany(sql, rows)
    conn.commit()


def row_from_record(rec):
    owner = rec.get("Owner") or {}
    voice_url = rec.get("Voice_Recording__s")
    return (
        rec["id"],
        to_mysql_dt(rec.get("Call_Start_Time")),
        rec.get("Call_Duration_in_seconds"),
        rec.get("Call_Type"),
        rec.get("From_Number__s"),
        rec.get("To_Number__s"),
        rec.get("Subject"),
        voice_url,
        extract_pbx_call_id(voice_url),
        rec.get("Telephony_External_ID__s"),
        rec.get("Outgoing_Call_Status"),
        rec.get("Scheduled_In_CRM"),
        owner.get("name"),
        owner.get("email"),
        to_mysql_dt(rec.get("Created_Time")),
        to_mysql_dt(rec.get("Modified_Time")),
    )


def main():
    conn = db_connect()
    token = get_access_token(conn)
    token_fetched_at = time.time()

    page_token = None
    total = 0
    page_num = 0

    while True:
        if time.time() - token_fetched_at > 3000:
            token = get_access_token(conn)
            token_fetched_at = time.time()

        params = {"sort_by": "Created_Time", "sort_order": "asc",
                  "per_page": BATCH_SIZE, "fields": FIELDS}
        if page_token:
            params["page_token"] = page_token

        try:
            r = crm_get(token, "Calls", params)
        except RuntimeError as ex:
            print(f"[error] page {page_num}: {ex}", file=sys.stderr)
            time.sleep(5)
            continue

        data = r.get("data", [])
        if not data:
            break

        rows = [row_from_record(rec) for rec in data]
        upsert_batch(conn, rows)
        total += len(rows)
        page_num += 1
        print(f"[progress] page={page_num} total={total}")

        info = r.get("info", {})
        if not info.get("more_records"):
            break
        page_token = info.get("next_page_token")

    print(f"[done] total imported/updated={total}")
    conn.close()


if __name__ == "__main__":
    main()
