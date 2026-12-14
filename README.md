# Asterisk ↔ Zoho Bridge (ASP.NET Core)

Sanitized public snapshot of an Asterisk AMI → Zoho PhoneBridge integration. Live credentials, customer data, production hostnames, and git history from the private repo are not included. Configure OAuth, AMI, and MySQL locally via gitignored `appsettings.Production.json`.

> ASP.NET Core service that listens to **Asterisk AMI** events and syncs call state to **Zoho PhoneBridge**. Includes OAuth, click-to-dial, call control, recording URLs, and MySQL persistence.

**Quick setup (example URLs — replace with your values):**

```
https://your-host/setup?clientId=1000.ABC123&clientSecret=your-secret&redirectUri=https://your-host/callback
https://your-host/authorize
```

---

## Table of Contents

- [Project Overview](#project-overview)
- [Architecture](#architecture)
- [HTTP Endpoints](#http-endpoints)
- [AMI Event Processing](#ami-event-processing)
- [Database](#database)
- [Configuration](#configuration)
- [Static Assets](#static-assets)
- [Key Concepts](#key-concepts)
- [Local Dev](#local-dev)
- [Folder Structure](#folder-structure)
- [License](#license)

---

## Project Overview

**ASP.NET Core web app** targeting **.NET 9.0** (`AsteriskZoho.csproj`). Main dependencies:

| Package / reference | Purpose |
|---|---|
| `MySqlConnector` | MySQL access with Polly retry policies |
| Vendored Sufficit (`third_party/sufficit`) | Sole AMI stack: events (`GenericUserEvent`), actions, reconnect (replaces NuGet + PeerStatus/AsterNET) |
| `Serilog` | Structured logging to console, file, and live CLI clients |
| `Polly` | Resilience for database operations |

**What it does**

1. Connects to Asterisk via AMI and processes bridge, hangup, dial, and user events.
2. Correlates PBX channels/linked IDs to stable API call IDs for Zoho.
3. Notifies Zoho PhoneBridge on call lifecycle changes (ringing, answered, ended, transfer).
4. Exposes HTTP endpoints for OAuth, click-to-dial, call control, and media serving.
5. Persists tokens, user mappings, and credentials in MySQL (or a local token file).

**Runtime state**

`CallTrackingStore` is the single owner of call correlation maps, live AMI call graphs, click-to-dial dedupe state, and background channels. `Program.*` static accessors forward to that store for compatibility. `CallCleanupWorker` runs one unified TTL cleanup loop (every 60s).

**Startup**

On boot the app:

- Enforces a single running instance via a global mutex.
- Loads `appsettings.json` (with optional environment overrides).
- Connects AMI (single Sufficit `ManagerConnection` + `IAmiChannelService`).
- Registers minimal API routes (`mapget.cs`, `mappost.cs`).
- Enables Zoho click-to-dial and call control.
- Starts hosted background workers (token refresh, AMI reconnect, user sync, cleanup).
- Listens on `http://0.0.0.0:5001` (Kestrel). TLS and reverse proxy live on a separate VM; this host does not run nginx.
- Starts a Unix-domain CLI pipe so `AsteriskZoho --CLI` can stream live logs.

---

## Architecture

```mermaid
flowchart LR
  ZOHO[Zoho PhoneBridge / CRM]
  NGINX[proxy VM nginx TLS]
  APP[Kestrel :5001 /opt/zoho]
  Asterisk[Asterisk PBX]
  DB[(MySQL)]

  ZOHO <-- HTTPS --> NGINX
  NGINX <-- HTTP :5001 --> APP
  Asterisk <-- AMI events / actions --> APP
  DB <-- tokens, users, media --> APP

  subgraph Workers[Background Workers]
    W1[ZohoTokenRefresher]
    W2[AmiReconnectWorker]
    W3[ZohoNotificationWorker]
    W4[ZohoUserSyncWorker]
    W5[CallCleanupWorker]
  end

  subgraph State[In-Memory State]
    D0[CallTrackingStore]
    D1[Correlation maps]
    D2[Live AMI CallState graphs]
    D3[Active channels + pending originates]
  end

  APP --> Workers
  APP --> State
```

**Single AMI path (vendored Sufficit)**

- **Sufficit `ManagerConnection`** — project ref `third_party/sufficit/sufficit-asterisk-manager` (Core is sibling). Originates, redirects, standard AMI events, dialplan **UserEvents** via `GenericUserEvent`, mute/hold/setvar/peer-check via `IAmiChannelService`. Reconnect/dispose owned by `AmiReconnectWorker`.
- **Do not** re-add `/asternet` PeerStatusLib / AsterNET as a second AMI login (cold standby only if kept on the server).
- **Do not** re-add NuGet `Sufficit.Asterisk.Manager` next to the vendor tree (duplicate type conflicts).

**Repo layout (maintainability)**

| Path | Notes |
|------|--------|
| `third_party/sufficit/` | Forked AMI library (trimmed: no NotTested/docs/.github) |
| `AmiChannelService.cs` / `AmiModels.cs` | App façade over Sufficit |

See `third_party/sufficit/README.md` for fork patches and trim policy.

**Hold / unhold**

- Single implementation: `ICallHoldService` (redirect → `moh-dispatch`, unhold = Bridge — **not** mute).
- Entry points: `POST /callcontrol/{hold|unhold}`, `GET /holduri` / `/unholduri` — all go through `ICallHoldService`.
- Manual soak: `docs/HOLD_SOAK_CHECKLIST.md`.

**Debug**

- Assembly dump at process start is **off** in Production.  
- Enable with `ASTERISKZOHO_DEBUG_ASSEMBLIES=1` or `DOTNET_ENVIRONMENT=Development`.

---

## HTTP Endpoints

### Health & status

| Method | Path | Description |
|---|---|---|
| `GET` | `/` | Simple JSON health: `{ status: "ok" }` |
| `GET` | `/healthz` | Checks MySQL (`SELECT 1`) and AMI connectivity |
| `GET` | `/zoho-status` | Verifies Zoho tokens for an account (`accountCode` + `hash` query params; hash = MD5 of `StatusApiSeed + accountCode`) |

### Zoho OAuth & integration

| Method | Path | Description |
|---|---|---|
| `GET` | `/setup` | Saves OAuth credentials (DB or `appsettings.json` temp fields), then redirects to `/authorize` |
| `GET` | `/authorize` | Starts Zoho OAuth flow (supports `?accountCode=` for multi-tenant) |
| `GET` | `/callback` | OAuth callback; exchanges code for tokens and stores them |
| `GET` | `/integrate` | Calls Zoho PhoneBridge `integrate` API to enable the bridge |
| `GET` | `/enable-clicktodial` | Registers click-to-dial webhooks with Zoho |
| `GET` | `/enable-callcontrol` | Registers call-control URLs with Zoho |
| `GET` | `/test-clicktodial-placeholders` | Dev helper to test placeholder registration (`user`, `webhook`, `placeholders` query params) |

### Call control & dialing

| Method | Path | Description |
|---|---|---|
| `POST` | `/clicktodial` | Zoho click-to-dial webhook; originates an outbound call via AMI |
| `POST` | `/callcontrol/{action}` | Zoho call-control webhook. Actions: `hold`, `unhold`, `hangup`, `answer`, `mute`, `unmute`, `keypress`. Expects `callrefid` (query or form). |
| `GET` | `/holduri` | Alternate hold endpoint (`id`, `from`, `to`, `zohouser` query params) |
| `GET` | `/unholduri` | Alternate unhold endpoint (same query params) |

### Media

| Method | Path | Description |
|---|---|---|
| `GET` | `/audio/{accountcode}/{apiUniqueId}` | Serves call recording from `voipuser_media.audiofiles` (48-char reversible ID or legacy 32-char hex) |
| `GET` | `/voicemail/{msgid}` | Serves voicemail blob from `asterisk_vm.voicemessages` |

---

## AMI Event Processing

AMI handling lives in the `AmiEventProcessor` partial class:

| File | Responsibility |
|---|---|
| `AmiEventProcessor.cs` | Wiring, constructor, dialplan `UserEvent` hook |
| `AmiEventProcessor.AmiEvents.cs` | Bridge, hangup, dial, and standard AMI event handlers |
| `AmiEventProcessor.Incoming.cs` | Inbound `StartExternalIncoming` user events |
| `AmiEventProcessor.Outgoing.cs` | Outbound / click-to-dial originate flows |
| `AmiEventProcessor.Zoho.cs` | Builds Zoho notification payloads and recording URLs |
| `AmiEventProcessor.Helpers.cs` | Shared AMI helper routines |
| `AmiEventProcessor.Models.cs` | `CallState`, channel roles, and related models |

**Notification flow**

1. AMI or dialplan `UserEvent` updates `CallState`.
2. `NotifyZohoAsync` builds PhoneBridge fields (direction, numbers, recording URL, etc.).
3. Notification is queued on `CallTrackingStore.ZohoNotificationChannel`.
4. `ZohoNotificationWorker` calls `IHelpers.NotifyZohoCallAsync`.

---

## Database

`Database.cs` provides `IDatabaseAccess` with async MySQL operations, Polly retry on transient errors, and scoped reader/transaction helpers.

**Typical tables / schemas used**

| Schema / table | Usage |
|---|---|
| `zoho_credentials` | Per-account OAuth client ID/secret (when `UseDbTokenStore` is enabled) |
| `zoho_tokens` | Stored access/refresh tokens per account |
| `zoho_users` | Extension ↔ Zoho user ↔ account code mappings |
| `voipuser_media.audiofiles` | Call recording blobs served at `/audio/...` |
| `asterisk_vm.voicemessages` | Voicemail blobs served at `/voicemail/...` |

Token storage mode is controlled by `Zoho:UseDbTokenStore` — `true` uses the database; `false` writes to `Zoho:TokenFilePath`.

---

## Configuration

Tracked `appsettings.json` is a template: AMI password, Zoho client id/secret, `StatusApiSeed`, and the MySQL password are empty. Live values belong in gitignored `appsettings.Production.json` (this host) or `/opt/zoho/appsettings.json` (deploy preserves that file). `zoho_tokens.json` and `usersMasterKey.json` are untracked; deploy also preserves them under `/opt/zoho`.

| Section | Key settings |
|---|---|
| `Ami` | `Host`, `Port`, `Username`, `Password`, `UseMD5Authentication` |
| `Zoho` | OAuth URLs, `ClientId`/`ClientSecret`, `RedirectUri`, `ApiUrl`, `Scope`, `RecordingBaseUri`, `ClickToDialUri`, `CallControlBase`, `UseDbTokenStore`, `StatusApiSeed` |
| `ConnectionStrings:MySql` | MySQL connection string |
| `Asterisk:RecordingPath` | Local path to Asterisk monitor recordings |
| `Serilog` | Log levels and file output (`/var/log/asteriskzoho/log-.txt`) |

Environment variables and `appsettings.{Environment}.json` override base settings. Command-line args are also supported. Python maintenance scripts read the MySQL password from `ZOHO_DB_PASSWORD`, `/etc/zoho-db.env`, or those appsettings files.

**Multi-account OAuth**

When `Zoho:UseDbTokenStore` is `true`, pass `accountCode` to `/setup` and `/authorize`. Tokens and credentials are stored per account in MySQL.

---

## Static Assets

`wwwroot/index.html` — simple landing page with a **Connect to Zoho** button linking to `/authorize`. Served via `UseDefaultFiles()` + `UseStaticFiles()`.

---

## Key Concepts

**API call ID**

A stable identifier sent to Zoho for a single logical call. PBX keys (linked ID, channel name, unique ID) map to one API call ID so ringing, answered, and ended events stay correlated.

**Click-to-dial deduplication**

Recent requests are tracked in `RecentClickToDialRequests` / `ClickToDialInFlight` to suppress duplicate originates within a short window.

**CLI log streaming**

Run the published binary with `--CLI` to attach to a running daemon and stream colored logs over a Unix domain socket (`CliServer.cs` / `CliSink`). On connect, the last ~2000 log lines from the current process (including startup/init) are replayed first, then live output continues. History is in-memory only and resets when the daemon restarts.

**Single instance**

Only one daemon may run at a time (`Global\AsteriskZohoAppMutex`). The `--CLI` flag bypasses the mutex so you can attach without starting a second server.

---

## Local Dev

**Prerequisites**

- .NET 9 SDK
- MySQL with required schemas/tables
- Asterisk with AMI enabled and reachable
- Vendored Sufficit at `third_party/sufficit/` (Manager + Core ProjectReference; GenericUserEvent + scalar AMI key fix — see `third_party/sufficit/README.md`)

**Production on this host**

Kestrel is the app server. It must run as the published systemd unit, never as `dotnet run`:

```bash
sudo ./deploy.sh                 # publish → /opt/zoho + restart AsteriskZoho.service
systemctl status AsteriskZoho    # must stay active
/opt/zoho/AsteriskZoho --CLI     # attach live logs; does not start a second server
```

`nohup.sh` also starts `AsteriskZoho.service`. Stopping the unit to run `dotnet run` takes down every Zoho webhook (the proxy VM then returns 502).

**Publish only (no restart)**

```bash
./publish.sh
# Output: ./publish/
sudo SKIP_PUBLISH=1 ./deploy.sh --no-restart
```

**Compile check (not for serving HTTP)**

```bash
dotnet restore
dotnet build
```

**Typical first-time Zoho setup**

1. Visit `/setup?clientId=...&clientSecret=...&redirectUri=...` (add `&accountCode=...` if using DB token store).
2. Complete OAuth at `/authorize` → Zoho → `/callback`.
3. Hit `/integrate` to enable PhoneBridge.
4. Call `/enable-clicktodial` and `/enable-callcontrol` to register webhooks.

---

## Folder Structure

```
/zoho
├── Program.cs                 # Entry point, DI, AMI bootstrap, route mapping
├── AmiSession.cs              # Sufficit AMI login / re-auth
├── AmiChannelService.cs       # Mute, hold, hangup, setvar, peer-check
├── CallHoldService.cs         # Hold/unhold (moh-dispatch + Bridge)
├── CallTrackingStore.cs       # In-memory call correlation + queues
├── settings.cs                # Config models, records, enums
├── helpers.cs                 # Zoho API helpers, token refresh, user sync
├── Database.cs                # MySQL access layer
├── mapget.cs                  # GET minimal API routes
├── mappost.cs                 # POST routes (click-to-dial, call control)
├── clicktodial.cs             # Click-to-dial handler (partial MapPostExtensions)
├── BackgroundTasks.cs         # Hosted workers (cleanup, AMI reconnect, etc.)
├── CliServer.cs               # Unix socket + Serilog CLI sink
├── AmiEventProcessor*.cs      # AMI event processing (partial class)
├── audio.cs                   # MIME detection for served blobs
├── createCallId.cs            # API call ID generation
├── appsettings.json           # Runtime configuration
├── wwwroot/index.html         # OAuth landing page
├── publish.sh                 # Self-contained publish script
└── third_party/sufficit/      # Vendored AMI library
```

---

## License

No license file is included in this repository. Treat as proprietary unless otherwise specified by the project owner.