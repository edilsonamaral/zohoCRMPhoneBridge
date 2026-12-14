# Dialplan: `live-monitor-web`

Listen-only browser Live Monitor uses **Local + ChanSpy + AudioSocket**.

## Expected AEL (on Asterisk / zoho)

```ael
context live-monitor-web {
        s => {
                NoOp(LiveMonitor web AS_UUID=${AS_UUID} AS_SERVER=${AS_SERVER});
                Answer();
                AudioSocket(${AS_UUID},${AS_SERVER});
                Hangup();
        }
        h => {
                Hangup();
        }
}
```

## AMI originate (from EvolveAuth)

EvolveAuth originates a Local channel that runs this context on one leg and
**ChanSpy** on the other (via `Application` / `Data`, or an equivalent Local
bridge). Channel variables:

| Variable | Example | Purpose |
|----------|---------|---------|
| `__AS_SERVER` | `127.0.0.1:17888` | AudioSocket TCP target (relay audio port, loopback only) |
| `__AS_UUID` | session GUID | Correlates Asterisk ↔ relay ↔ EvolveAuth |
| `__SPY_TARGET` | `SIP/1001` | Peer (or channel prefix) to ChanSpy |

Example pattern:

```text
Channel: Local/s@live-monitor-web/n
Application: ChanSpy
Data: SIP/1001,q
Variable: __AS_UUID=<guid>,__AS_SERVER=127.0.0.1:17888
```

- `/n` keeps the Local; one side runs `AudioSocket`, the other runs `ChanSpy`.
- Quiet spy (`q`) — no beep for the agent.
- Do **not** expose port `17888` off-box; only `127.0.0.1`.

## Verify

```bash
asterisk -rx "dialplan show live-monitor-web"
asterisk -rx "module show like audiosocket"
```
