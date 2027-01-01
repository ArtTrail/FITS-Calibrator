#!/bin/bash
# FITS Calibrator - macOS build script (adapted from VariLab's / TransitLab's).
# Usage: bash publish_mac.sh [osx-arm64|osx-x64]     (default osx-arm64)
# Runs entirely over SSH: DMG creation uses dmgbuild, not create-dmg.

set -e
RID="${1:-osx-arm64}"

STAGING=""
cleanup() { [ -n "$STAGING" ] && rm -rf "$STAGING"; }
trap cleanup EXIT

# This Mac's .NET SDK lives at ~/.dotnet; dmgbuild is a user pip install.
export PATH="$PATH:/usr/local/share/dotnet:$HOME/.dotnet:/opt/homebrew/bin:$HOME/Library/Python/3.9/bin"

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
PROJECT="$SCRIPT_DIR/FITSCalibrator/FITSCalibrator.csproj"
PUBLISH_OUT="$SCRIPT_DIR/FITSCalibrator/bin/Release/net8.0/$RID/publish"
DIST="$SCRIPT_DIR/$RID"
# The project's version. FITS Calibrator's updater compares it with the release's, so it is not typed again here.
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$PROJECT")"
[ -n "$VERSION" ] || { echo "ERROR: no <Version> in $PROJECT"; exit 1; }
APP_NAME="FITS Calibrator"
EXE_NAME="FITSCalibrator"
APP_BUNDLE="$DIST/$APP_NAME.app"
if [ "$RID" = "osx-x64" ]; then README="README_x64.txt"; else README="README.txt"; fi

echo ""
echo "FITS Calibrator v$VERSION -- macOS build ($RID)"
echo "-------------------------------------------"

command -v dotnet &> /dev/null || { echo "ERROR: .NET SDK not found on PATH."; exit 1; }
echo "dotnet: $(command -v dotnet)  ($(dotnet --version))"
command -v dmgbuild &> /dev/null || { echo "Installing dmgbuild via pip..."; pip3 install --user dmgbuild; }

echo "Building..."
dotnet publish "$PROJECT" -c Release -r "$RID" --self-contained true --verbosity minimal

echo "Assembling .app bundle..."
rm -rf "$APP_BUNDLE"
mkdir -p "$APP_BUNDLE/Contents/MacOS" "$APP_BUNDLE/Contents/Resources"
cp -R "$PUBLISH_OUT/"* "$APP_BUNDLE/Contents/MacOS/"

cat > "$APP_BUNDLE/Contents/Info.plist" << PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>FITS Calibrator</string>
    <key>CFBundleDisplayName</key>
    <string>FITS Calibrator</string>
    <key>CFBundleIdentifier</key>
    <string>com.fitscalibrator.app</string>
    <key>CFBundleVersion</key>
    <string>$VERSION</string>
    <key>CFBundleShortVersionString</key>
    <string>$VERSION</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleExecutable</key>
    <string>$EXE_NAME</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>LSMinimumSystemVersion</key>
    <string>11.0</string>
    <key>NSPrincipalClass</key>
    <string>NSApplication</string>
</dict>
</plist>
PLIST

echo "Converting icon..."
ICONSET="$DIST/AppIcon.iconset"
ICON_SRC="$SCRIPT_DIR/FITSCalibrator/Assets/FITSCalibrator_logo.png"
rm -rf "$ICONSET"; mkdir -p "$ICONSET"
for size in 16 32 64 128 256 512; do
    sips -s format png -z $size $size "$ICON_SRC" --out "$ICONSET/icon_${size}x${size}.png" &> /dev/null
    double=$((size * 2))
    sips -s format png -z $double $double "$ICON_SRC" --out "$ICONSET/icon_${size}x${size}@2x.png" &> /dev/null
done
iconutil -c icns "$ICONSET" -o "$APP_BUNDLE/Contents/Resources/AppIcon.icns"
rm -rf "$ICONSET"

echo "Signing (ad-hoc)..."
find "$APP_BUNDLE" -name "*.dylib" -exec codesign --force --sign - {} \;
codesign --force --deep --sign - "$APP_BUNDLE"

echo "Creating DMG..."
DMG_OUT="$DIST/FITSCalibrator-v$VERSION-$RID.dmg"
STAGING="$(mktemp -d)"
rm -f "$DMG_OUT"
cp -R "$APP_BUNDLE" "$STAGING/"
cp "$SCRIPT_DIR/$README" "$STAGING/README.txt"
cp "$SCRIPT_DIR/FITSCalibrator/LICENSE" "$STAGING/LICENSE"

dmgbuild -s "$SCRIPT_DIR/dmg_settings.py" \
    -D app="$STAGING/$APP_NAME.app" \
    -D readme="$STAGING/README.txt" \
    -D license="$STAGING/LICENSE" \
    "FITS Calibrator v$VERSION" \
    "$DMG_OUT"

echo ""
echo "Done! Output: $DMG_OUT"
echo "Sign it for the release (SignRelease): Update Now refuses a DMG without its .sig."
