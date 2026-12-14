#!/usr/bin/env bash
# deploy.sh — publish self-contained single-file binary and install to /opt/zoho
#
# Usage:
#   ./deploy.sh              # publish + deploy + restart service
#   ./deploy.sh --no-restart # publish + deploy only
#   ./deploy.sh --clean-only # remove leftover multi-file/DLL junk from DEST (no publish)
#   SKIP_PUBLISH=1 ./deploy.sh  # deploy existing ./publish without rebuilding
#
# Publish is SDK 9.0.124 via publish.sh (DOTNET_SDK_VERSION override). Keep
# net9.0; do not let the host default SDK 10.0.115 restore/rebuild.
#
# Layout after deploy (only what is needed to run):
#   /opt/zoho/AsteriskZoho
#   /opt/zoho/appsettings.json          (preserved if already present; git copy is a template)
#   /opt/zoho/usersMasterKey.json       (preserved; untracked)
#   /opt/zoho/zoho_tokens.json          (preserved; untracked)
#   /opt/zoho/wwwroot/
#   /opt/zoho/tmp/                      (runtime, preserved)
#   /opt/zoho/cli.sock                  (runtime, recreated)
#
# Never deploys the source tree or a nested publish/ folder into DEST.

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"

DEST="${DEST:-/opt/zoho}"
SERVICE="${SERVICE:-AsteriskZoho}"
APP_USER="${APP_USER:-AsteriskZoho}"
APP_GROUP="${APP_GROUP:-AsteriskZoho}"
PUBLISH_DIR="${PUBLISH_DIR:-$ROOT/publish}"
KEEP_BACKUPS="${KEEP_BACKUPS:-1}"   # number of AsteriskZoho.bak.* to retain after deploy
NO_RESTART=0
CLEAN_ONLY=0
SKIP_PUBLISH="${SKIP_PUBLISH:-0}"

for arg in "$@"; do
  case "$arg" in
    --no-restart) NO_RESTART=1 ;;
    --clean-only) CLEAN_ONLY=1 ;;
    -h|--help)
      sed -n '2,22p' "$0"
      exit 0
      ;;
    *)
      echo "Unknown option: $arg" >&2
      exit 1
      ;;
  esac
done

info() { echo "[INFO] $*"; }
warn() { echo "[WARN] $*" >&2; }
die()  { echo "[ERROR] $*" >&2; exit 1; }

need_root() {
  if [[ "$(id -u)" -ne 0 ]]; then
    die "Must run as root to write $DEST and manage $SERVICE (try: sudo $0 $*)"
  fi
}

# Remove multi-file publish leftovers and nested publish/ that should never live in DEST.
clean_dest_junk() {
  local dest="$1"
  [[ -d "$dest" ]] || return 0

  info "Cleaning multi-file leftovers under $dest ..."

  # Nested publish (e.g. /opt/zoho/publish or /opt/zoho/publish/publish)
  if [[ -d "$dest/publish" ]]; then
    info "Removing nested $dest/publish"
    rm -rf "$dest/publish"
  fi

  # Framework-dependent / multi-file publish noise
  find "$dest" -maxdepth 1 -type f \( \
      -name '*.dll' -o \
      -name '*.so' -o \
      -name 'createdump' -o \
      -name 'web.config' -o \
      -name 'AsteriskZoho.deps.json' -o \
      -name 'AsteriskZoho.runtimeconfig.json' -o \
      -name 'AsteriskZoho.dll' -o \
      -name 'PeerStatusLib.pdb' -o \
      -name 'AsterNET.dll' \
    \) -print -delete 2>/dev/null || true

  # Stale config backups
  find "$dest" -maxdepth 1 -type f -name 'appsettings.json.bak.*' -print -delete 2>/dev/null || true
}

# Keep only the N newest AsteriskZoho.bak.* files.
prune_backups() {
  local dest="$1"
  local keep="$2"
  mapfile -t baks < <(ls -1t "$dest"/AsteriskZoho.bak.* 2>/dev/null || true)
  local n="${#baks[@]}"
  if (( n <= keep )); then
    info "Binary backups: $n (keeping up to $keep)"
    return 0
  fi
  info "Pruning binary backups: keeping $keep of $n"
  local i
  for (( i = keep; i < n; i++ )); do
    info "  rm ${baks[$i]}"
    rm -f "${baks[$i]}"
  done
}

publish_app() {
  if [[ ! -x "$ROOT/publish.sh" ]]; then
    die "publish.sh not found or not executable at $ROOT/publish.sh"
  fi
  info "Building self-contained single-file publish → $PUBLISH_DIR (SDK ${DOTNET_SDK_VERSION:-9.0.124})"
  "$ROOT/publish.sh"
  [[ -x "$PUBLISH_DIR/AsteriskZoho" ]] || die "Publish did not produce $PUBLISH_DIR/AsteriskZoho"
}

deploy_to_dest() {
  local src="$1"
  local dest="$2"

  [[ -d "$src" ]] || die "Publish output missing: $src (run without SKIP_PUBLISH)"
  [[ -x "$src/AsteriskZoho" ]] || die "Missing executable: $src/AsteriskZoho"
  mkdir -p "$dest"

  # One rolling backup of the live binary (if present and different size/mtime)
  if [[ -f "$dest/AsteriskZoho" ]]; then
    local stamp
    stamp="$(date +%Y%m%d%H%M%S)"
    info "Backing up current binary → AsteriskZoho.bak.$stamp"
    cp -a "$dest/AsteriskZoho" "$dest/AsteriskZoho.bak.$stamp"
  fi

  # Preserve production secrets/config if already installed.
  # New install: copy appsettings from publish; tokens/master key only if absent.
  local preserve=(
    --exclude 'zoho_tokens.json'
    --exclude 'usersMasterKey.json'
    --exclude 'tmp/'
    --exclude 'cli.sock'
    --exclude 'AsteriskZoho.bak.*'
    --exclude 'appsettings.json.bak.*'
    --exclude 'publish/'
  )

  if [[ -f "$dest/appsettings.json" ]]; then
    info "Preserving existing $dest/appsettings.json"
    preserve+=(--exclude 'appsettings.json')
  fi

  info "Rsync single-file publish → $dest"
  # --delete removes leftover DLLs/SOs/nested dirs that are no longer in publish output
  rsync -a --delete \
    "${preserve[@]}" \
    "$src"/ "$dest"/

  # Ensure runtime dirs and ownership
  mkdir -p "$dest/tmp" "$dest/wwwroot"
  if id "$APP_USER" &>/dev/null; then
    chown -R "$APP_USER:$APP_GROUP" "$dest"
    # tokens often need group write; keep executable bit on binary
    chmod 755 "$dest/AsteriskZoho"
    [[ -f "$dest/zoho_tokens.json" ]] && chmod 660 "$dest/zoho_tokens.json" || true
  fi

  clean_dest_junk "$dest"
  prune_backups "$dest" "$KEEP_BACKUPS"

  info "Deployed layout:"
  ls -lah "$dest" | sed 's/^/  /'
}

restart_service() {
  if ! systemctl cat "$SERVICE" &>/dev/null; then
    warn "systemd unit $SERVICE not found; skip restart"
    return 0
  fi
  info "Restarting $SERVICE ..."
  systemctl restart "$SERVICE"
  sleep 1
  systemctl --no-pager --full status "$SERVICE" | head -20 || true
  if systemctl is-active --quiet "$SERVICE"; then
    info "$SERVICE is active"
  else
    die "$SERVICE failed to start — check: journalctl -u $SERVICE -n 50"
  fi
}

# --- main ---
need_root "$@"

if [[ "$CLEAN_ONLY" -eq 1 ]]; then
  clean_dest_junk "$DEST"
  prune_backups "$DEST" "$KEEP_BACKUPS"
  info "Clean-only done. Layout:"
  ls -lah "$DEST" | sed 's/^/  /'
  exit 0
fi

if [[ "$SKIP_PUBLISH" != "1" ]]; then
  # publish.sh need not be root; run as current (root is fine)
  publish_app
else
  info "SKIP_PUBLISH=1 — using existing $PUBLISH_DIR"
fi

if [[ "$NO_RESTART" -eq 0 ]] && systemctl cat "$SERVICE" &>/dev/null; then
  info "Stopping $SERVICE before deploy ..."
  systemctl stop "$SERVICE" || true
fi

deploy_to_dest "$PUBLISH_DIR" "$DEST"

if [[ "$NO_RESTART" -eq 0 ]]; then
  restart_service
else
  info "Skipped restart (--no-restart). Start with: systemctl start $SERVICE"
fi

info "Done."
