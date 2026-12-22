#!/bin/bash
# ------------------------------------------------------------------
# install-macos-app.sh — Package and install IPControl Agent.app
#
# Usage:   ./artifacts/install-macos-app.sh
# Output:  /Applications/IPControl Agent.app
# ------------------------------------------------------------------
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
PACK_SCRIPT="$ROOT_DIR/artifacts/pack-macos.sh"
SOURCE_APP="$ROOT_DIR/artifacts/mac-agent/IPControl Agent.app"
TARGET_APP="/Applications/IPControl Agent.app"

"$PACK_SCRIPT"

echo "=== Installing to /Applications ==="
if [ -d "$TARGET_APP" ]; then
  rm -rf "$TARGET_APP"
fi

ditto "$SOURCE_APP" "$TARGET_APP"
xattr -dr com.apple.quarantine "$TARGET_APP" 2>/dev/null || true
touch "$TARGET_APP" "$TARGET_APP/Contents" "$TARGET_APP/Contents/Info.plist"

if command -v /System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister >/dev/null 2>&1; then
  /System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f "$TARGET_APP" >/dev/null 2>&1 || true
fi
qlmanage -r cache >/dev/null 2>&1 || true
qlmanage -r >/dev/null 2>&1 || true

echo "Installed: $TARGET_APP"
echo "Open it with:"
echo "  open \"$TARGET_APP\""
