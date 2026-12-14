# CLAUDE.md

## Zadarma API client (`scripts/zadarma_client.py`)

Python client for Zadarma's REST API (`https://api.zadarma.com`), used to pull
CDR/call statistics and request recording download links directly from
Zadarma, independent of the local `zadarma` mirror DB (127.0.0.1) or Zoho
CRM's call records.

### Credentials

Read from `/etc/zadarma-recorder.env` (root-only, mode 600), falling back to
the `ZADARMA_API_KEY` / `ZADARMA_API_SECRET` environment variables if set.
Treat those values as a secret; never commit them.

### Usage

As a library:

```python
from zadarma_client import get_statistics_pbx, get_statistics_pbx_all, request_recording_link

# One page of CDR-style call records for a date range
calls = get_statistics_pbx("2024-02-26 00:00:00", "2024-02-26 23:59:59")

# All records across a range, auto-paginated
for call in get_statistics_pbx_all("2024-02-26 00:00:00", "2024-02-27 23:59:59"):
    print(call["pbx_call_id"], call["callstart"])

# Signed, time-limited download link for a call's recording
link = request_recording_link("out_abc123...")
```

From the CLI (sanity checks / ad hoc lookups):

```bash
python3 scripts/zadarma_client.py stats "2024-02-26 00:00:00" "2024-02-26 23:59:59" [limit]
python3 scripts/zadarma_client.py record <pbx_call_id>
```

### Auth scheme (Zadarma's own — do not "simplify" this)

Every request needs `Authorization: {key}:{signature}`, computed as:

1. Take all query params (including `version`/`format`), sort by key
   (ordinal/byte order).
2. Build `key1=value1&key2=value2&...`, URL-encoding each key/value using
   **.NET's `WebUtility.UrlEncode` rules, not Python's `urllib.parse.quote`**:
   letters/digits/`-_.` left literal, space → `+`, everything else →
   `%XX` with **UPPERCASE** hex.
   - This exact byte-for-byte encoding matters: get it wrong (e.g. `%20`
     instead of `+`, or lowercase hex) and Zadarma returns `HTTP 401
     "Not authorized"` — which looks exactly like bad credentials but isn't.
     Confirmed by testing: endpoints with no special characters in their
     params (balance, tariff, sip, pbx/internal) succeed either way, but
     `/v1/statistics/pbx/` (date params containing `:` and spaces) only
     succeeds with the uppercase-hex encoding implemented here.
3. `md5hex = lowercase_hex(MD5(query_string))`.
4. `data = path + query_string + md5hex` (path only, no host/leading `?`).
5. `hmac_hex_lower = lowercase_hex(HMAC-SHA1(key=secret, message=data))`.
6. `signature = base64(hmac_hex_lower as ASCII text)` — base64 of the hex
   *string*, not of the raw HMAC bytes.
7. Header: `{api_key}:{signature}`.

### Rate limits

Statistics endpoints (`/v1/statistics/`, `/v1/statistics/pbx/`) are limited
to ~3 requests/minute; other endpoints tested so far (balance, tariff, sip,
pbx/internal) are not similarly throttled. `zadarma_client.py` self-throttles
every call to one request per 20 seconds and retries up to 3 times with a
30s backoff on `HTTP 429`. When pulling large date ranges, chunk into
multi-day windows rather than one huge range.

## Transfer isolation (blind vs. warm/attended)

Every consult/transfer `CallState` carries `Kind` (`TransferKind`: `Blind`, `Attended`,
`NWay`, or `Unknown` when the creating path can't tell, e.g. NewChannel/NewState
transfer-back). It is set where the call is created (`BeginTransferToAgentAsync`,
`BuildConsultationCallState`).

Rules:
- Logic that applies to only one kind MUST check `call.Kind`. Never infer the kind from
  `IsConsultation` / `TransferSucceeded` — both are shared by blind and warm.
- Treat `Unknown` as "keep today's behavior"; do not add a branch that changes it.
- Existing shared paths (`AnswerLegAsync` → `CompleteAttendedTransferAsync`,
  `DetectTransferCompletionAsync`, Agent2 `BridgeLeave`) are not yet gated. Gate them one at a
  time, in separate commits, never together with a behavior change for the other kind.
- Code layout (pure move, no logic change): blind-transfer entry points live in
  `AmiEventProcessor.Transfers.Blind.cs`, attended/warm in `AmiEventProcessor.Transfers.Attended.cs`,
  and plumbing used by both in `AmiEventProcessor.Transfers.Common.cs`. A change for one kind
  must not edit the other kind's file; changing Common affects both, so treat it as high risk.
- Do not deploy transfer changes without the user's go-ahead.

## Zoho callnotify From / To (v3_WarmTransfer.pdf)

Two IDs, `type=received` throughout. Do not send `transferredcallid`. Never send a company/main number or trunk/DID as `from`.

- **callrefid1 (Agent 1):** ringing / answered / ended are `from=customer E.164`, `to=Agent1`. On deny, Agent1 ended waits until Agent1 or the customer hangs up.
- **callrefid2 (Agent 2), consult still live (`!TransferSucceeded`):** ringing, answered, and **denied ended** are `from=Agent1`, `to=Agent2`.
- **callrefid2 after transfer completes:** surviving ended is `from=customer E.164`, `to=Agent2`.

Blind, n-way, and `TransferKind.Unknown` keep `from=customer E.164`. Phone-warm deny (2026-10-14 15:20) left `TransferSucceeded=false`, so denied ended uses Agent1 as From. Zoho CRM Calls freezes `From_Number` from ringing (PUT 403); that is a Zoho limit, not a reason to send customer on deny ringing/answered/ended.
