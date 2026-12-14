#!/usr/bin/env python3
"""
Minimal client for Zadarma's REST API (https://api.zadarma.com).

Credentials are read from /etc/zadarma-recorder.env (ZADARMA_API_KEY /
ZADARMA_API_SECRET), falling back to the same-named environment variables.
Treat those values as a secret; never commit them.

Auth scheme (Zadarma's own, not invented here): HMAC-SHA1 request signing --
see _sign() for the exact steps. Self-throttles to Zadarma's observed rate
limit (~3 requests/minute on the statistics endpoint) and retries on 429s.

Usage as a library:
    from zadarma_client import get_statistics_pbx, request_recording_link

    calls = get_statistics_pbx("2024-02-26 00:00:00", "2024-02-26 23:59:59")
    link = request_recording_link("out_abc123...")

Usage from the CLI (sanity check):
    python3 zadarma_client.py stats "2024-02-26 00:00:00" "2024-02-26 23:59:59"
    python3 zadarma_client.py record out_abc123...
"""

import base64
import hashlib
import hmac
import json
import os
import string
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

ENV_FILE = "/etc/zadarma-recorder.env"
BASE_URL = "https://api.zadarma.com"

MIN_DELAY_BETWEEN_REQUESTS = 20.0  # seconds; Zadarma allows ~3 req/min
MAX_RETRIES_ON_429 = 3
RETRY_BACKOFF_SECONDS = 30.0

_last_request_at = 0.0


def _load_credentials():
    key = os.environ.get("ZADARMA_API_KEY")
    secret = os.environ.get("ZADARMA_API_SECRET")
    if key and secret:
        return key, secret

    if os.path.exists(ENV_FILE):
        values = {}
        with open(ENV_FILE) as f:
            for line in f:
                line = line.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                k, v = line.split("=", 1)
                values[k.strip()] = v.strip().strip('"').strip("'")
        key = values.get("ZADARMA_API_KEY")
        secret = values.get("ZADARMA_API_SECRET")

    if not key or not secret:
        raise RuntimeError(
            f"Zadarma credentials not found in env or {ENV_FILE} "
            "(need ZADARMA_API_KEY / ZADARMA_API_SECRET)"
        )
    return key, secret


API_KEY, API_SECRET = _load_credentials()


# .NET's WebUtility.UrlEncode (used by the reference C# client) is the old
# application/x-www-form-urlencoded style: space -> '+', unreserved marks
# left literal, everything else percent-encoded with UPPERCASE hex. This
# must be replicated exactly (not urllib.parse.quote) since Zadarma's
# signature is computed over the byte-exact encoded query string -- confirmed
# against the live API: params with no ':'/space (balance, tariff, sip)
# succeeded regardless of hex case, but /v1/statistics/pbx/ (date params
# with ':' and spaces) only succeeds with uppercase hex.
_NET_URLENCODE_SAFE = set(string.ascii_letters + string.digits + "-_.")


def _net_url_encode(value):
    out = []
    for byte in str(value).encode("utf-8"):
        ch = chr(byte)
        if byte < 128 and ch in _NET_URLENCODE_SAFE:
            out.append(ch)
        elif byte == 0x20:
            out.append("+")
        else:
            out.append(f"%{byte:02X}")
    return "".join(out)


def _build_query_string(params):
    ordered = sorted(params.items(), key=lambda kv: kv[0])
    return "&".join(
        f"{_net_url_encode(k)}={_net_url_encode(v)}"
        for k, v in ordered
    )


def _sign(path, params):
    qs = _build_query_string(params)
    md5_hex = hashlib.md5(qs.encode()).hexdigest()
    data = path + qs + md5_hex
    hmac_hex_lower = hmac.new(API_SECRET.encode(), data.encode(), hashlib.sha1).hexdigest()
    signature = base64.b64encode(hmac_hex_lower.encode()).decode()
    return f"{API_KEY}:{signature}", qs


def _throttle():
    global _last_request_at
    elapsed = time.time() - _last_request_at
    wait = MIN_DELAY_BETWEEN_REQUESTS - elapsed
    if wait > 0:
        time.sleep(wait)
    _last_request_at = time.time()


def call(path, params=None):
    """Signed GET request against path (e.g. "/v1/statistics/pbx/").
    Paces itself to Zadarma's rate limit and retries on 429."""
    p = dict(params or {}, version="2", format="json")

    for attempt in range(MAX_RETRIES_ON_429 + 1):
        _throttle()
        auth, qs = _sign(path, p)
        url = f"{BASE_URL}{path}?{qs}"
        req = urllib.request.Request(url, headers={"Authorization": auth})
        try:
            with urllib.request.urlopen(req, timeout=60) as resp:
                return json.loads(resp.read().decode())
        except urllib.error.HTTPError as e:
            body = e.read().decode(errors="replace")
            if e.code == 429 and attempt < MAX_RETRIES_ON_429:
                print(f"[warn] 429 rate limited, retrying in {RETRY_BACKOFF_SECONDS}s "
                      f"(attempt {attempt + 1}/{MAX_RETRIES_ON_429})", file=sys.stderr)
                time.sleep(RETRY_BACKOFF_SECONDS)
                continue
            raise RuntimeError(f"HTTP {e.code}: {body}")

    raise RuntimeError("exhausted retries on 429")


def get_statistics_pbx(start, end, limit=1000, skip=0):
    """CDR-style call records for a date range.
    start/end: "YYYY-MM-DD HH:mm:ss" strings.
    Returns the list under result["stats"]."""
    result = call("/v1/statistics/pbx/", {
        "start": start, "end": end, "limit": str(limit), "skip": str(skip),
    })
    if result.get("status") != "success":
        raise RuntimeError(f"unexpected response: {result}")
    return result.get("stats", [])


def get_statistics_pbx_all(start, end, page_size=1000):
    """Paginates get_statistics_pbx over the full date range."""
    skip = 0
    while True:
        page = get_statistics_pbx(start, end, limit=page_size, skip=skip)
        if not page:
            break
        yield from page
        if len(page) < page_size:
            break
        skip += page_size


def request_recording_link(pbx_call_id, lifetime=3600):
    """Requests a signed, time-limited download link for a call's recording.
    lifetime: seconds, clamped by Zadarma to [180, 5184000]."""
    result = call("/v1/pbx/record/request/", {
        "pbx_call_id": pbx_call_id, "lifetime": str(lifetime),
    })
    if result.get("status") != "success":
        raise RuntimeError(f"unexpected response: {result}")
    return result


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        sys.exit(1)

    cmd = sys.argv[1]
    if cmd == "stats":
        start, end = sys.argv[2], sys.argv[3]
        stats = get_statistics_pbx(start, end, limit=int(sys.argv[4]) if len(sys.argv) > 4 else 50)
        print(json.dumps(stats, indent=2))
    elif cmd == "record":
        pbx_call_id = sys.argv[2]
        print(json.dumps(request_recording_link(pbx_call_id), indent=2))
    else:
        print(f"unknown command: {cmd}", file=sys.stderr)
        sys.exit(1)


if __name__ == "__main__":
    main()
