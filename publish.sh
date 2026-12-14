#!/bin/bash
set -euo pipefail

# ------------------------------------------------------------------------------
# dotnet publish helper script
# Builds and publishes your .NET project as a self-contained, single-file binary
# for Linux x64, into ./publish (or $PUBLISH_DIR).
#
# Always pin SDK 9.0.124 for this publish. The host default (10.0.115) treats
# expected NU1605 package-pin warnings as restore errors, and SDK-10 rebuilds
# have failed AMI login. global.json is temporary and is removed on exit.
# ------------------------------------------------------------------------------

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"

CONFIGURATION="${CONFIGURATION:-Release}"
RUNTIME="${RUNTIME:-linux-x64}"
OUTPUT_DIR="${PUBLISH_DIR:-./publish}"
SDK_VERSION="${DOTNET_SDK_VERSION:-9.0.124}"
GLOBAL_JSON="$ROOT/global.json"

cleanup() {
  rm -f "$GLOBAL_JSON"
  rm -f "$OUTPUT_DIR/global.json"
}
trap cleanup EXIT

echo "[INFO] Pinning SDK $SDK_VERSION for this publish (temporary global.json)"
cat > "$GLOBAL_JSON" <<EOF
{
  "sdk": {
    "version": "$SDK_VERSION",
    "rollForward": "disable"
  }
}
EOF

echo "[INFO] Cleaning old publish folder..."
rm -rf "$OUTPUT_DIR"

echo "[INFO] Publishing project..."
# NU1605 (Microsoft.Extensions.* pin vs MySqlConnector/Sufficit 9.0.21) is expected.
# Do not bump package versions to clear it.
dotnet publish \
    "$ROOT/AsteriskZoho.csproj" \
    -c "$CONFIGURATION" \
    -r "$RUNTIME" \
    --self-contained true \
    /p:PublishSingleFile=true \
    /p:WarningsAsErrors= \
    -o "$OUTPUT_DIR"

rm -f "$OUTPUT_DIR/global.json"

echo "[INFO] Publish completed successfully!"
echo "       Output directory: $OUTPUT_DIR"
ls -lh "$OUTPUT_DIR"
