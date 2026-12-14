#!/usr/bin/env bash
# backup.sh — create a compressed source backup of this project, excluding
# rebuildable/build/cache/log noise (bin/, obj/, publish binaries, etc.).
#
# Usage:
#   ./backup.sh                  # write /zohoYYYY-MM-DD_HH-MM-SS.tar.zst (.git/ excluded)
#   ./backup.sh -o /path/to/dir  # put archive in that directory
#   ./backup.sh --dry-run        # list what would be archived (no file written)
#   ./backup.sh --git            # also include .git/
#   ./backup.sh -q               # quieter tar (no per-file listing)
#
# Equivalent of:
#   tar -cvf - . | zstd -T0 -19 -o /zoho$(date +%F_%H-%M-%S).tar.zst
# but with sensible excludes so bin/, obj/, logs, and prior archives are skipped.
# .git/ is excluded by default since history lives on origin — pass --git to include it.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SOURCE_DIR="${SCRIPT_DIR}"
OUT_DIR="/"
INCLUDE_GIT=0
DRY_RUN=0
VERBOSE=1
ZSTD_LEVEL="-22 --ultra -T0"
# Extra patterns (append with -e / --exclude)
EXTRA_EXCLUDES=()

usage() {
  cat <<'EOF'
backup.sh — compressed source backup of this project (skips bin/, obj/, etc.)

Usage:
  ./backup.sh                  # write /zohoYYYY-MM-DD_HH-MM-SS.tar.zst (.git/ excluded)
  ./backup.sh -o /path/to/dir  # put archive in that directory
  ./backup.sh --dry-run        # list what would be archived (no file written)
  ./backup.sh --git            # also include .git/
  ./backup.sh -q               # quieter tar (no per-file listing)
  ./backup.sh -e PATTERN       # extra exclude (repeatable)
  ./backup.sh --zstd-opt -9    # faster/weaker zstd (default: -22 --ultra -T0)

Examples:
  ./backup.sh
  ./backup.sh -o /root/backups -q
  ./backup.sh --dry-run
EOF
  exit "${1:-0}"
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    -h|--help) usage 0 ;;
    -o|--output-dir)
      OUT_DIR="${2:?--output-dir requires a path}"
      shift 2
      ;;
    --git) INCLUDE_GIT=1; shift ;;
    --no-git) INCLUDE_GIT=0; shift ;;
    --dry-run|-n) DRY_RUN=1; shift ;;
    -q|--quiet) VERBOSE=0; shift ;;
    -e|--exclude)
      EXTRA_EXCLUDES+=("${2:?--exclude requires a pattern}")
      shift 2
      ;;
    --zstd-opt)
      ZSTD_LEVEL="${2:?--zstd-opt requires a value (e.g. -9 or -19 -T0)}"
      shift 2
      ;;
    *)
      echo "Unknown option: $1" >&2
      usage 1
      ;;
  esac
done

if [[ ! -d "$SOURCE_DIR" ]]; then
  echo "Source directory not found: $SOURCE_DIR" >&2
  exit 1
fi

TIMESTAMP="$(date +%F_%H-%M-%S)"
# Same naming style as: /zoho$(date +%F_%H-%M-%S).tar.zst
ARCHIVE_NAME="zoho${TIMESTAMP}.tar.zst"
ARCHIVE_PATH="${OUT_DIR%/}/${ARCHIVE_NAME}"

# Patterns relative to SOURCE_DIR (tar -C SOURCE_DIR).
# Keep in sync with .gitignore + common local junk.
EXCLUDES=(
  # .NET build / publish (rebuild with dotnet build / publish)
  './bin'
  './obj'
  './publish/AsteriskZoho'
  './publish/*.pdb'
  './publish/wwwroot/*.br'
  './publish/wwwroot/*.gz'

  # Python
  './scripts/__pycache__'
  './**/__pycache__'
  './**/*.pyc'
  './**/*.pyo'

  # Logs / runtime noise
  './app.log'
  './nohup.out'
  './**/*.log'
  './tmp'
  './tmp/**'

  # Nested / previous backups (avoid packing archives into archives)
  './**/*.tar'
  './**/*.tar.gz'
  './**/*.tar.xz'
  './**/*.tar.zst'
  './**/*.tgz'
  './**/*.zip'
  './zoho*.tar.xz'
  './zoho*.tar.zst'

  # Editor / OS clutter
  './**/.DS_Store'
  './**/*~'
  './**/*.swp'
  './**/*.swo'
)

if [[ "$INCLUDE_GIT" -eq 0 ]]; then
  EXCLUDES+=('./.git')
fi

for p in "${EXTRA_EXCLUDES[@]}"; do
  # Allow user to pass "bin" or "./bin"
  [[ "$p" == ./* || "$p" == /* ]] || p="./${p}"
  EXCLUDES+=("$p")
done

EXCLUDE_ARGS=()
for p in "${EXCLUDES[@]}"; do
  EXCLUDE_ARGS+=(--exclude="$p")
done

TAR_VERBOSE=()
if [[ "$VERBOSE" -eq 1 ]]; then
  TAR_VERBOSE=(-v)
fi

echo "Source : $SOURCE_DIR"
if [[ "$DRY_RUN" -eq 1 ]]; then
  echo "Mode   : dry-run (listing only)"
else
  echo "Archive: $ARCHIVE_PATH"
fi
echo "ZSTD   : $ZSTD_LEVEL"
echo "Git    : $([[ "$INCLUDE_GIT" -eq 1 ]] && echo include || echo exclude)"
echo

# Show approximate sizes so the exclude list is obvious.
if command -v du >/dev/null 2>&1; then
  echo "Rough sizes (before exclude):"
  du -sh "$SOURCE_DIR" 2>/dev/null | awk '{print "  total: " $1}'
  for d in bin obj publish .git; do
    if [[ -e "$SOURCE_DIR/$d" ]]; then
      du -sh "$SOURCE_DIR/$d" 2>/dev/null | awk -v n="$d" '{print "  " n ": " $1}'
    fi
  done
  echo
fi

if [[ "$DRY_RUN" -eq 1 ]]; then
  # List members that would be archived.
  tar -C "$SOURCE_DIR" -cf - "${EXCLUDE_ARGS[@]}" . 2>/dev/null \
    | tar -t \
    | head -n 200
  count="$(tar -C "$SOURCE_DIR" -cf - "${EXCLUDE_ARGS[@]}" . 2>/dev/null | tar -t | wc -l | tr -d ' ')"
  echo
  echo "Would archive ~${count} paths (first 200 listed above)."
  exit 0
fi

mkdir -p "$OUT_DIR"

# Don't clobber an existing archive with the same second-resolution name.
if [[ -e "$ARCHIVE_PATH" ]]; then
  echo "Refusing to overwrite existing file: $ARCHIVE_PATH" >&2
  exit 1
fi

# Create archive from inside the project so paths are ./file not zoho/file.
tar -C "$SOURCE_DIR" --use-compress-program="zstd ${ZSTD_LEVEL}" \
  -cf "$ARCHIVE_PATH" "${TAR_VERBOSE[@]}" "${EXCLUDE_ARGS[@]}" .

# Drop the in-progress name only after success (set -e already exits on failure).
if [[ ! -s "$ARCHIVE_PATH" ]]; then
  echo "Archive missing or empty: $ARCHIVE_PATH" >&2
  exit 1
fi

echo
echo "Done."
ls -lh "$ARCHIVE_PATH"
echo "Restore example:"
echo "  tar --use-compress-program=zstd -xf $ARCHIVE_PATH -C /path/to/restore"
