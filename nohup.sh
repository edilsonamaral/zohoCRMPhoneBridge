#!/usr/bin/env bash
# Start the published Kestrel via systemd. Do not use `dotnet run` on this host:
# that process dies with the terminal and the proxy VM then 502s every Zoho webhook.
set -euo pipefail

SERVICE="${SERVICE:-AsteriskZoho}"

if [[ "$(id -u)" -ne 0 ]]; then
  echo "[ERROR] Must run as root to start $SERVICE (try: sudo $0)" >&2
  exit 1
fi

systemctl start "$SERVICE"
systemctl --no-pager --full status "$SERVICE" | head -20
if systemctl is-active --quiet "$SERVICE"; then
  echo "[INFO] $SERVICE is active — Kestrel on :5001. Logs: /opt/zoho/AsteriskZoho --CLI"
else
  echo "[ERROR] $SERVICE failed to start — journalctl -u $SERVICE -n 50" >&2
  exit 1
fi
