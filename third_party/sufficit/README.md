# Vendored Sufficit AMI fork

MIT-licensed fork of:

- https://github.com/sufficit/sufficit-asterisk-core  
- https://github.com/sufficit/sufficit-asterisk-manager  

**Source of truth for AMI library edits is this tree** (not NuGet, not `/opt/sufficit-userevents`, not `/asternet`).

## Layout

| Path | Role |
|------|------|
| `sufficit-asterisk-core/` | Event types (`GenericUserEvent`, channel events, …) |
| `sufficit-asterisk-manager/` | `ManagerConnection`, `ManagerEventBuilder`, actions |

AsteriskZoho references **Manager** only. Core is pulled via Manager’s sibling `ProjectReference` when present; Shared still comes from NuGet.

## Local patches (vs upstream)

1. **GenericUserEvent** — unregistered dialplan `UserEvent`s become a typed event with a full attribute bag (not `UnknownEvent`).
2. **Scalar AMI keys** — duplicate keys after lowercasing (e.g. `Linkedid` + `LinkedID`) no longer produce `value\nvalue`.
3. **SetAttributes** — string properties use the first scalar segment.

## Trim policy

Do **not** re-add:

- `src/NotTested/`  
- `docs/`, long USAGE / architecture markdowns  
- `.github/` workflows (upstream packaging only)

Keep `license`, minimal README, and buildable `src/`.

## Do not revive AsterNET / PeerStatus

`/asternet` (PeerStatusLib) is **cold standby** and must not be re-added as a project reference without an explicit migration plan. The app uses a **single** Sufficit AMI session + `IAmiChannelService`.
