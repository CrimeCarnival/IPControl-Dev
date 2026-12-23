#!/bin/bash
# ------------------------------------------------------------------
# pack-macos.sh — Build an IPControl Agent .app bundle for macOS
#
# Usage:   ./pack-macos.sh
# Requires: dotnet SDK 8.0, Xcode command-line tools
# Outputs: artifacts/mac-agent/IPControl Agent.app
# ------------------------------------------------------------------
set -euo pipefail

PROJ_DIR="$(cd "$(dirname "$0")/../src/IPControl.Agent" && pwd)"
ARTIFACTS_DIR="$(cd "$(dirname "$0")" && pwd)/mac-agent"
DOTNET_PROJ="$PROJ_DIR/IPControl.Agent.csproj"
APP_ICON="$PROJ_DIR/Assets/AppIcon.png"
ARCH="$(uname -m)"
case "$ARCH" in
  x86_64) RID=osx-x64 ;;
  arm64) RID=osx-arm64 ;;
  *) echo "Unsupported architecture: $ARCH" >&2; exit 1 ;;
esac
MIN_OS=12.0
SIGN_IDENTITY="${IPCONTROL_SIGN_IDENTITY:-}"
if [ -z "$SIGN_IDENTITY" ]; then
  if ! SIGN_IDENTITY="$(security find-identity -v -p codesigning | awk '/"Apple Development:/ {count++; identity=$2} END {if (count != 1) exit 1; print identity}')"; then
    echo "Set IPCONTROL_SIGN_IDENTITY to a local signing identity. For a temporary build only, use '-'." >&2
    exit 1
  fi
fi
if [ "$SIGN_IDENTITY" = "-" ]; then
  echo "WARNING: temporary signing can invalidate Accessibility and Input Monitoring grants on rebuild." >&2
fi
# Prefer the selected toolchain, but allow standalone tools when Xcode is unavailable.
if ! xcrun --sdk macosx --find swiftc >/dev/null 2>&1 && [ -x /Library/Developer/CommandLineTools/usr/bin/swiftc ]; then
  export DEVELOPER_DIR=/Library/Developer/CommandLineTools
fi
xcrun --sdk macosx --find swiftc >/dev/null
WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/ipcontrol-pack.XXXXXX")"
trap 'rm -rf "$WORK_DIR"' EXIT

echo "=== Publishing IPControl.Agent for $RID ==="
dotnet publish "$DOTNET_PROJ" \
  -c Release \
  -r "$RID" \
  --self-contained true \
  -o "$ARTIFACTS_DIR" \
  /p:UseSharedCompilation=false \
  /p:PublishSingleFile=true \
  /p:IncludeNativeLibrariesForSelfExtract=true \
  /p:DebugType=none

echo "=== Building .app bundle ==="
APP_DIR="$WORK_DIR/IPControl Agent.app"
MACOS_DIR="$APP_DIR/Contents/MacOS"
RESOURCES_DIR="$APP_DIR/Contents/Resources"
mkdir -p "$MACOS_DIR" "$RESOURCES_DIR"

cp "$ARTIFACTS_DIR/IPControl.Agent" "$MACOS_DIR/IPControl.Agent.bin"
chmod +x "$MACOS_DIR/IPControl.Agent.bin"

for helper in IPControlDragOverlayHelper IPControlEdgeDropHelper IPControlHostWindow \
              IPControlHostInputHelper IPControlStatusBarHelper IPControlClipboardTool; do
  xcrun --sdk macosx swiftc -target "$ARCH-apple-macosx$MIN_OS" -module-cache-path "$WORK_DIR/cache" \
    "$PROJ_DIR/Assets/$helper.swift" -o "$MACOS_DIR/$helper"
  codesign --force --timestamp=none --sign "$SIGN_IDENTITY" --identifier "com.ipcontrol.agent.$helper" "$MACOS_DIR/$helper"
done

ICONSET_DIR="$WORK_DIR/IPControlAgent.iconset"
mkdir -p "$ICONSET_DIR"

sips -z 16 16 "$APP_ICON" --out "$ICONSET_DIR/icon_16x16.png" >/dev/null
sips -z 32 32 "$APP_ICON" --out "$ICONSET_DIR/icon_16x16@2x.png" >/dev/null
sips -z 32 32 "$APP_ICON" --out "$ICONSET_DIR/icon_32x32.png" >/dev/null
sips -z 64 64 "$APP_ICON" --out "$ICONSET_DIR/icon_32x32@2x.png" >/dev/null
sips -z 128 128 "$APP_ICON" --out "$ICONSET_DIR/icon_128x128.png" >/dev/null
sips -z 256 256 "$APP_ICON" --out "$ICONSET_DIR/icon_128x128@2x.png" >/dev/null
sips -z 256 256 "$APP_ICON" --out "$ICONSET_DIR/icon_256x256.png" >/dev/null
sips -z 512 512 "$APP_ICON" --out "$ICONSET_DIR/icon_256x256@2x.png" >/dev/null
sips -z 512 512 "$APP_ICON" --out "$ICONSET_DIR/icon_512x512.png" >/dev/null
sips -z 1024 1024 "$APP_ICON" --out "$ICONSET_DIR/icon_512x512@2x.png" >/dev/null

if ! iconutil -c icns "$ICONSET_DIR" -o "$RESOURCES_DIR/IPControlAgent.icns"; then
  EXISTING_ICON="/Applications/IPControl Agent.app/Contents/Resources/IPControlAgent.icns"
  if [ -f "$EXISTING_ICON" ]; then
    echo "WARNING: iconutil failed; reusing installed app icon."
    cp "$EXISTING_ICON" "$RESOURCES_DIR/IPControlAgent.icns"
  else
    echo "WARNING: iconutil failed; embedding the original PNG in an icns container."
    /usr/bin/perl -e 'local $/; $png = <>; print pack("a4Na4N", "icns", 16+length($png), "ic10", 8+length($png)), $png' \
      "$APP_ICON" > "$RESOURCES_DIR/IPControlAgent.icns"
  fi
fi


# Info.plist
cat > "$APP_DIR/Contents/Info.plist" << PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN"
  "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleExecutable</key>
    <string>IPControl.Agent.bin</string>
    <key>CFBundleIdentifier</key>
    <string>com.ipcontrol.agent</string>
    <key>CFBundleName</key>
    <string>IPControl Agent</string>
    <key>CFBundleIconFile</key>
    <string>IPControlAgent</string>
    <key>CFBundleVersion</key>
    <string>1.0.11</string>
    <key>CFBundleShortVersionString</key>
    <string>1.0.11</string>
    <key>LSMinimumSystemVersion</key>
    <string>$MIN_OS</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>LSMultipleInstancesProhibited</key>
    <true/>
    <key>LSUIElement</key>
    <true/>
</dict>
</plist>
PLIST

codesign --force --timestamp=none --sign "$SIGN_IDENTITY" "$APP_DIR"
codesign --verify --strict --deep "$APP_DIR"

rm -rf "$ARTIFACTS_DIR/IPControl Agent.app"
mv "$APP_DIR" "$ARTIFACTS_DIR/"
echo "Done! App bundle at: $ARTIFACTS_DIR/IPControl Agent.app"
echo "On first launch:"
echo "  1. Open System Settings > Privacy & Security > Accessibility"
echo "  2. Add 'IPControl Agent.app' and enable the toggle"
