# Hold / Unhold soak checklist

**Single implementation:** `ICallHoldService` (`CallHoldService.cs`)

Used by:

- `POST /callcontrol/hold` and `/callcontrol/unhold`
- `GET /holduri` and `/unholduri`
- `AmiEventProcessor.HoldCallAsync` / `UnholdCallAsync`

**Mechanism:** AMI SetVar `IS_AGENT` + dual Redirect to `moh-dispatch`, unhold = Bridge. **Not mute.**

---

## Manual soak (required after hold changes)

Use two phones / softphones (agent EXAMPLE101 + external). Watch logs: `journalctl -u AsteriskZoho.service -f`.

| # | Action | Expect (Asterisk) | Expect (Zoho / logs) |
|---|--------|-------------------|----------------------|
| 1 | Outbound click-to-dial, answer | Bridged conversation | `state=answered` |
| 2 | Hold | Both leave bridge; agent + external in MOH contexts | `[Hold] OK …`; **no** `state=ended` |
| 3 | Wait 30–60s on hold | Still MOH / Wait, channels up | No `Customer hung up` / no false `ended` |
| 4 | Unhold | Bridge back; two-way audio | `[Unhold] OK …`; still active call |
| 5 | Hold again, hang up **external** | Agent channel cleared too | One `ended`; `[Hangup while HELD]` optional |
| 6 | New call: hold, hang up **agent** | External cleared too | One `ended` |

### Log greps (success)

```text
[Hold] Holding callrefid=… Agent=SIP/… External=SIP/…
[Hold] OK callrefid=…
[Unhold] OK callrefid=…
```

### Fail signals

```text
MuteCallAsync          # should NEVER appear for hold
No active agent/external channel
Hold operation failed
state=ended within seconds of hold without real hangup
```

---

## Dialplan dependency

`/etc/asterisk/onhold.ael` contexts: `moh-dispatch`, `moh-caller-hold`, `moh-agent-wait`.  
MOH then `Wait(86400)` — do not Hangup immediately after MusicOnHold.
