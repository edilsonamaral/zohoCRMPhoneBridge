# Live Monitor browser audio — AudioSocket relay (no Windows Firewall)

Browsers (desktop **and mobile**) only use **HTTPS + SignalR** to EvolveAuth.  
Call audio never requires opening inbound TCP on the Windows app host.

## Architecture

```text
  Mobile/Desktop browser  --HTTPS/SignalR-->  EvolveAuth (any host)
                                                    |
                                          outbound TCP :17889
                                                    v
  Asterisk AudioSocket --> 127.0.0.1:17888  <-- relay.py on zoho -->
  (Local + ChanSpy)                              control :17889
```

| Hop | Direction | Purpose |
|-----|-----------|---------|
| Asterisk → relay | TCP `127.0.0.1:17888` | AudioSocket PCM (same host as Asterisk) |
| EvolveAuth → relay | TCP `zoho:17889` | Outbound only (no Windows inbound rule) |
| Browser → EvolveAuth | HTTPS + SignalR | Play PCM in headphones |

## On zoho (once)

### 1. Install relay

```bash
mkdir -p /opt/evolve-live-monitor-relay
cp relay.py /opt/evolve-live-monitor-relay/
chmod +x /opt/evolve-live-monitor-relay/relay.py

# shared secret (same as appsettings LiveMonitorBridge:RelaySharedSecret)
openssl rand -hex 16 > /opt/evolve-live-monitor-relay/secret
chmod 600 /opt/evolve-live-monitor-relay/secret
SECRET=$(cat /opt/evolve-live-monitor-relay/secret)

# quick start
python3 /opt/evolve-live-monitor-relay/relay.py --secret "$SECRET"
```

### 2. Firewall on **zoho only** (not Windows)

Allow control port from EvolveAuth app hosts / LAN:

```bash
# example: app LAN 10.10.201.0/24
firewall-cmd --permanent --add-rich-rule='rule family="ipv4" source address="10.10.201.0/24" port port="17889" protocol="tcp" accept'
firewall-cmd --reload

# verify from EvolveAuth host:
# Test-NetConnection 127.0.0.1 -Port 17889
```

Do **not** expose `17888` off-box; keep it on `127.0.0.1`.

### 3. Dialplan context `live-monitor-web`

See [live-monitor-web-ael.md](live-monitor-web-ael.md).  
AMI originates `Local/s@live-monitor-web/n` with:

- `__AS_SERVER=127.0.0.1:17888`
- `__AS_UUID=<session-guid>`
- `__SPY_TARGET=SIP/<peer>`

### 4. systemd (optional)

```bash
cp evolve-live-monitor-relay.service /etc/systemd/system/
systemctl daemon-reload
systemctl enable --now evolve-live-monitor-relay
journalctl -u evolve-live-monitor-relay -f
```

## Control protocol

After TCP connect to `:17889`:

```text
REGISTER <uuid> <shared-secret>\n
```

Responses:

- `OK\n` — authenticated (session may still wait for Asterisk AudioSocket)
- `ERR ...\n` — failure; connection closed

After `OK`, the socket carries **AudioSocket frames** (same framing as Asterisk):
UUID `0x01`, PCM `0x10` (8 kHz s16le mono), hangup `0x00`.

## EvolveAuth config

```json
"LiveMonitorBridge": {
  "Enabled": true,
  "Mode": "Relay",
  "AdvertiseHost": "127.0.0.1",
  "ListenPort": 17888,
  "LocalContext": "live-monitor-web",
  "RelayHost": "127.0.0.1",
  "RelayPort": 17889,
  "RelaySharedSecret": "<same as zoho --secret>"
}
```

```bash
dotnet user-secrets set "LiveMonitorBridge:RelaySharedSecret" "<secret>"
```

## What you should **not** do

- Open Windows Firewall for 17888 on developer PCs  
- Point `AdvertiseHost` at a laptop IP for production  
- Expect mobile browsers to open UDP to Janus (optional fallback only)

## Verify

1. Relay running: `ss -lntp | grep -E '17888|17889'`
2. From app host: `Test-NetConnection 127.0.0.1 -Port 17889`
3. Asterisk: `dialplan show live-monitor-web`
4. Live Monitor UI → headphones on an in-call peer  
5. Relay log: `REGISTER` then `AudioSocket matched` then EvolveAuth `Relay CONNECTED`
