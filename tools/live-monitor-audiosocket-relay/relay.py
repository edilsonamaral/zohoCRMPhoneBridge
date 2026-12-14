#!/usr/bin/env python3
"""
Live Monitor AudioSocket relay (zoho / Asterisk host).

Asterisk (AudioSocket app)  -->  127.0.0.1:17888  (PCM / AudioSocket framing)
EvolveAuth (outbound TCP)   -->  0.0.0.0:17889    (control + PCM)

Browsers never open ports on the Windows app host: they only use HTTPS/SignalR
to EvolveAuth, which pulls audio from this relay over an outbound TCP session.

Control protocol (line-oriented, then binary AudioSocket frames)::

    client -> server:  REGISTER <uuid> <secret>\\n
    server -> client:  OK\\n                 (auth ok; may still be waiting for Asterisk)
                       ERR <reason>\\n       (auth / parse failure; connection closed)

After OK, the relay bridges AudioSocket frames both ways once Asterisk has
connected with the same UUID. Listen-only monitors typically only need the
Asterisk -> EvolveAuth direction (type 0x10 PCM).

Environment:
  RELAY_SECRET          shared secret (required unless --secret / --secret-file)
  RELAY_AUDIO_HOST      default 127.0.0.1
  RELAY_AUDIO_PORT      default 17888
  RELAY_CONTROL_HOST    default 0.0.0.0
  RELAY_CONTROL_PORT    default 17889
  RELAY_MATCH_TIMEOUT   seconds to wait for the other side (default 120)
"""

from __future__ import annotations

import argparse
import asyncio
import logging
import os
import secrets
import signal
import struct
import sys
import uuid
from dataclasses import dataclass, field
from typing import Dict, Optional, Tuple

LOG = logging.getLogger("live-monitor-relay")

# AudioSocket header: 1 byte type + 2 byte big-endian length
AS_HDR = struct.Struct("!BH")
AS_TYPE_HANGUP = 0x00
AS_TYPE_UUID = 0x01


def normalize_uuid(value: str) -> str:
    """Return canonical lowercase UUID string, or raise ValueError."""
    return str(uuid.UUID(value.strip()))


def uuid_from_bytes(b: bytes) -> str:
    return str(uuid.UUID(bytes=b))


async def read_exactly(reader: asyncio.StreamReader, n: int) -> bytes:
    return await reader.readexactly(n)


async def read_as_frame(reader: asyncio.StreamReader) -> Tuple[int, bytes]:
    hdr = await read_exactly(reader, AS_HDR.size)
    ftype, length = AS_HDR.unpack(hdr)
    payload = b""
    if length:
        payload = await read_exactly(reader, length)
    return ftype, payload


def pack_as_frame(ftype: int, payload: bytes = b"") -> bytes:
    return AS_HDR.pack(ftype, len(payload)) + payload


@dataclass
class PendingSide:
    role: str  # "audio" | "control"
    reader: asyncio.StreamReader
    writer: asyncio.StreamWriter
    peer: str
    uuid_str: Optional[str] = None
    # Set when session fully ends (bridge finished or cancelled)
    done: asyncio.Event = field(default_factory=asyncio.Event)
    # Bytes to prepend when sending audio -> control (re-emit UUID frame)
    prelude_to_control: bytes = b""
    partner: Optional["PendingSide"] = None


class SessionHub:
    """Match AudioSocket (Asterisk) and control (EvolveAuth) sides by UUID."""

    def __init__(self, shared_secret: str, match_timeout: float) -> None:
        self._secret = shared_secret.encode("utf-8")
        self._match_timeout = match_timeout
        self._lock = asyncio.Lock()
        self._waiters: Dict[str, PendingSide] = {}

    def check_secret(self, provided: str) -> bool:
        try:
            return secrets.compare_digest(self._secret, provided.encode("utf-8"))
        except Exception:
            return False

    async def pair(self, side: PendingSide, uuid_str: str) -> bool:
        """
        Register side for uuid_str.

        Returns True if *this* side should run the bridge (second arriver).
        Returns False if this side was first and should wait on side.done.
        Raises on timeout / replace errors handled by caller.
        """
        uuid_str = normalize_uuid(uuid_str)
        side.uuid_str = uuid_str

        async with self._lock:
            other = self._waiters.get(uuid_str)
            if other is not None and other.role == side.role:
                LOG.warning(
                    "Replacing stale %s waiter for %s (peer %s)",
                    side.role,
                    uuid_str,
                    other.peer,
                )
                self._waiters.pop(uuid_str, None)
                try:
                    other.writer.close()
                except Exception:
                    pass
                other.done.set()
                other = None

            if other is None:
                self._waiters[uuid_str] = side
                LOG.info(
                    "Waiting for partner uuid=%s role=%s peer=%s",
                    uuid_str,
                    side.role,
                    side.peer,
                )
                is_bridger = False
            else:
                # Second arriver — pair and bridge
                self._waiters.pop(uuid_str, None)
                side.partner = other
                other.partner = side
                is_bridger = True
                LOG.info(
                    "AudioSocket matched uuid=%s audio=%s control=%s",
                    uuid_str,
                    other.peer if other.role == "audio" else side.peer,
                    other.peer if other.role == "control" else side.peer,
                )
                return True

        # First arriver: wait until partner bridges and finishes, or timeout
        try:
            await asyncio.wait_for(side.done.wait(), timeout=self._match_timeout)
        except asyncio.TimeoutError:
            async with self._lock:
                if self._waiters.get(uuid_str) is side:
                    self._waiters.pop(uuid_str, None)
            raise
        return False

    async def cancel_waiter(self, side: PendingSide) -> None:
        if not side.uuid_str:
            return
        async with self._lock:
            if self._waiters.get(side.uuid_str) is side:
                self._waiters.pop(side.uuid_str, None)
        side.done.set()


async def pipe_frames(
    src: asyncio.StreamReader,
    dst: asyncio.StreamWriter,
    label: str,
    *,
    already_read: bytes = b"",
) -> None:
    """Copy AudioSocket frames from src to dst until hangup or EOF."""
    try:
        if already_read:
            dst.write(already_read)
            await dst.drain()

        while True:
            ftype, payload = await read_as_frame(src)
            if ftype == AS_TYPE_HANGUP:
                LOG.info("%s hangup frame", label)
                try:
                    dst.write(pack_as_frame(AS_TYPE_HANGUP))
                    await dst.drain()
                except Exception:
                    pass
                return
            dst.write(pack_as_frame(ftype, payload))
            await dst.drain()
    except (asyncio.IncompleteReadError, ConnectionResetError, BrokenPipeError) as exc:
        LOG.info("%s stream ended: %s", label, type(exc).__name__)
    except Exception:
        LOG.exception("%s pipe error", label)


async def bridge(a: PendingSide, b: PendingSide) -> None:
    audio, control = (a, b) if a.role == "audio" else (b, a)
    prelude = audio.prelude_to_control

    t1 = asyncio.create_task(
        pipe_frames(
            audio.reader,
            control.writer,
            f"audio->control[{audio.uuid_str}]",
            already_read=prelude,
        )
    )
    t2 = asyncio.create_task(
        pipe_frames(
            control.reader,
            audio.writer,
            f"control->audio[{audio.uuid_str}]",
        )
    )
    _done, pending = await asyncio.wait({t1, t2}, return_when=asyncio.FIRST_COMPLETED)
    for t in pending:
        t.cancel()
        try:
            await t
        except asyncio.CancelledError:
            pass
    for side in (audio, control):
        try:
            side.writer.close()
            await side.writer.wait_closed()
        except Exception:
            pass
        side.done.set()
    LOG.info("Session closed uuid=%s", audio.uuid_str)


async def handle_audio(
    reader: asyncio.StreamReader,
    writer: asyncio.StreamWriter,
    hub: SessionHub,
) -> None:
    peer = writer.get_extra_info("peername")
    peer_s = f"{peer[0]}:{peer[1]}" if peer else "?"
    LOG.info("AudioSocket connect from %s", peer_s)
    side = PendingSide(role="audio", reader=reader, writer=writer, peer=peer_s)
    try:
        ftype, payload = await asyncio.wait_for(read_as_frame(reader), timeout=30)
        if ftype != AS_TYPE_UUID or len(payload) != 16:
            LOG.warning(
                "AudioSocket from %s: expected UUID frame, got type=0x%02x len=%d",
                peer_s,
                ftype,
                len(payload),
            )
            writer.close()
            return
        uuid_str = uuid_from_bytes(payload)
        LOG.info("AudioSocket UUID %s from %s", uuid_str, peer_s)
        # Re-send UUID frame to control so EvolveAuth sees a full AudioSocket stream
        side.prelude_to_control = pack_as_frame(AS_TYPE_UUID, payload)

        is_bridger = await hub.pair(side, uuid_str)
        if is_bridger:
            partner = side.partner
            assert partner is not None
            await bridge(side, partner)
        # else: partner ran bridge; side.done already set when bridge finished
    except asyncio.TimeoutError:
        LOG.warning("AudioSocket from %s: wait/UUID timeout", peer_s)
        await hub.cancel_waiter(side)
        try:
            writer.close()
        except Exception:
            pass
    except Exception as exc:
        LOG.warning("AudioSocket from %s failed: %s", peer_s, exc)
        await hub.cancel_waiter(side)
        try:
            writer.close()
        except Exception:
            pass


async def handle_control(
    reader: asyncio.StreamReader,
    writer: asyncio.StreamWriter,
    hub: SessionHub,
) -> None:
    peer = writer.get_extra_info("peername")
    peer_s = f"{peer[0]}:{peer[1]}" if peer else "?"
    LOG.info("Control connect from %s", peer_s)
    side = PendingSide(role="control", reader=reader, writer=writer, peer=peer_s)
    try:
        line = await asyncio.wait_for(reader.readline(), timeout=30)
        if not line:
            writer.close()
            return
        text = line.decode("utf-8", errors="replace").strip()
        parts = text.split()
        if len(parts) < 3 or parts[0].upper() != "REGISTER":
            LOG.warning("Control %s bad handshake: %r", peer_s, text[:80])
            writer.write(b"ERR bad handshake\n")
            await writer.drain()
            writer.close()
            return

        uuid_raw = parts[1]
        secret = " ".join(parts[2:])
        try:
            uuid_str = normalize_uuid(uuid_raw)
        except ValueError:
            writer.write(b"ERR bad uuid\n")
            await writer.drain()
            writer.close()
            return

        if not hub.check_secret(secret):
            LOG.warning("Control %s REGISTER auth failed uuid=%s", peer_s, uuid_str)
            writer.write(b"ERR unauthorized\n")
            await writer.drain()
            writer.close()
            return

        LOG.info("REGISTER uuid=%s from %s", uuid_str, peer_s)
        writer.write(b"OK\n")
        await writer.drain()

        is_bridger = await hub.pair(side, uuid_str)
        if is_bridger:
            partner = side.partner
            assert partner is not None
            await bridge(side, partner)
    except asyncio.TimeoutError:
        LOG.warning("Control %s handshake/match timeout", peer_s)
        await hub.cancel_waiter(side)
        try:
            writer.close()
        except Exception:
            pass
    except Exception as exc:
        LOG.warning("Control %s failed: %s", peer_s, exc)
        await hub.cancel_waiter(side)
        try:
            writer.close()
        except Exception:
            pass


async def run_server(
    secret: str,
    audio_host: str,
    audio_port: int,
    control_host: str,
    control_port: int,
    match_timeout: float,
) -> None:
    hub = SessionHub(secret, match_timeout)

    async def on_audio(r, w):
        await handle_audio(r, w, hub)

    async def on_control(r, w):
        await handle_control(r, w, hub)

    audio_srv = await asyncio.start_server(on_audio, audio_host, audio_port)
    control_srv = await asyncio.start_server(on_control, control_host, control_port)

    a_socks = ", ".join(str(s.getsockname()) for s in audio_srv.sockets or [])
    c_socks = ", ".join(str(s.getsockname()) for s in control_srv.sockets or [])
    LOG.info("Listening AudioSocket %s  control %s", a_socks, c_socks)

    stop = asyncio.Event()

    def _stop(*_args):
        LOG.info("Shutdown signal received")
        stop.set()

    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        try:
            loop.add_signal_handler(sig, _stop)
        except NotImplementedError:
            pass

    async with audio_srv, control_srv:
        await stop.wait()
        audio_srv.close()
        control_srv.close()
        await audio_srv.wait_closed()
        await control_srv.wait_closed()


def main(argv: Optional[list] = None) -> int:
    p = argparse.ArgumentParser(description="EvolveAuth Live Monitor AudioSocket relay")
    p.add_argument(
        "--secret",
        default=os.environ.get("RELAY_SECRET", ""),
        help="Shared secret (or RELAY_SECRET env / --secret-file)",
    )
    p.add_argument(
        "--secret-file",
        default="",
        help="Read secret from file (e.g. /opt/evolve-live-monitor-relay/secret)",
    )
    p.add_argument("--audio-host", default=os.environ.get("RELAY_AUDIO_HOST", "127.0.0.1"))
    p.add_argument(
        "--audio-port", type=int, default=int(os.environ.get("RELAY_AUDIO_PORT", "17888"))
    )
    p.add_argument(
        "--control-host", default=os.environ.get("RELAY_CONTROL_HOST", "0.0.0.0")
    )
    p.add_argument(
        "--control-port",
        type=int,
        default=int(os.environ.get("RELAY_CONTROL_PORT", "17889")),
    )
    p.add_argument(
        "--match-timeout",
        type=float,
        default=float(os.environ.get("RELAY_MATCH_TIMEOUT", "120")),
        help="Seconds to wait for the other hop to connect",
    )
    p.add_argument("-v", "--verbose", action="store_true")
    args = p.parse_args(argv)

    logging.basicConfig(
        level=logging.DEBUG if args.verbose else logging.INFO,
        format="%(asctime)s %(levelname)s %(message)s",
        datefmt="%Y-%m-%dT%H:%M:%S",
    )

    secret = args.secret
    if args.secret_file:
        with open(args.secret_file, "r", encoding="utf-8") as fh:
            secret = fh.read().strip()
    if not secret:
        default_path = "/opt/evolve-live-monitor-relay/secret"
        if os.path.isfile(default_path):
            with open(default_path, "r", encoding="utf-8") as fh:
                secret = fh.read().strip()
    if not secret:
        LOG.error("Secret required: --secret, --secret-file, or RELAY_SECRET")
        return 2

    try:
        asyncio.run(
            run_server(
                secret=secret,
                audio_host=args.audio_host,
                audio_port=args.audio_port,
                control_host=args.control_host,
                control_port=args.control_port,
                match_timeout=args.match_timeout,
            )
        )
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
