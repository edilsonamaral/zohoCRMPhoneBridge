#!/bin/bash
# Daily catch-up wrapper for migrate_zadarma_audio.py.
# Incremental: skips pbx_call_ids already in zoho_audio_map.
set -euo pipefail

SCRIPT=/zoho/scripts/migrate_zadarma_audio.py
PYTHON=/usr/bin/python3
LOCK=/var/run/migrate_zadarma_audio.lock
LOGDIR=/var/log/migrate_zadarma_audio

mkdir -p "$LOGDIR"
LOG="$LOGDIR/run_$(date +%Y%m%d_%H%M%S).log"
ln -sfn "$LOG" "$LOGDIR/current_log"
find "$LOGDIR" -name 'run_*.log' -mtime +30 -delete 2>/dev/null || true

exec 9>"$LOCK"
if ! /usr/bin/flock -n 9; then
  echo "[info] another migrate_zadarma_audio.py is running; skip" | tee -a "$LOG"
  /usr/bin/logger -t migrate_zadarma_audio -- "skip: already running"
  exit 0
fi

export PYTHONUNBUFFERED=1
set +e
"$PYTHON" "$SCRIPT" >>"$LOG" 2>&1
rc=$?
set -e
echo "EXIT:$rc" >>"$LOG"

done_line=$(grep '^\[done\]' "$LOG" | tail -1 || true)
/usr/bin/logger -t migrate_zadarma_audio -- "${done_line:-no [done] line} EXIT:$rc"
exit "$rc"
