#!/bin/sh
# Builds UpscaleForge.app (Apple Silicon) from the repository and zips it for a GitHub release.
#   build/macos/make-app.sh <version> <output-dir>
# The app is ad-hoc signed (no Apple Developer ID): the first launch needs
# System Settings > Privacy & Security > "Open Anyway".
set -eu
VERSION="$1"
OUT="$2"
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
PUB="$OUT/publish"
APP="$OUT/UpscaleForge.app"

rm -rf "$PUB" "$APP"
dotnet publish "$ROOT/src/UpscaleForge.App" -c Release -r osx-arm64 --self-contained true \
  -p:Version="$VERSION" -p:UseAppHost=true -o "$PUB"

mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$PUB/." "$APP/Contents/MacOS/"
rm -f "$APP/Contents/MacOS/"*.pdb

# App icon: every size Finder and the Dock ask for, from the 1024 px master.
ICONSET="$OUT/UpscaleForge.iconset"
rm -rf "$ICONSET"; mkdir -p "$ICONSET"
for s in 16 32 128 256 512; do
  sips -z $s $s "$ROOT/src/UpscaleForge.App/Assets/icon.png" --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
  d=$((s * 2))
  sips -z $d $d "$ROOT/src/UpscaleForge.App/Assets/icon.png" --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/UpscaleForge.icns"
rm -rf "$ICONSET"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>UpscaleForge</string>
  <key>CFBundleDisplayName</key><string>UpscaleForge</string>
  <key>CFBundleIdentifier</key><string>app.upscaleforge.UpscaleForge</string>
  <key>CFBundleExecutable</key><string>UpscaleForge</string>
  <key>CFBundleIconFile</key><string>UpscaleForge</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>LSArchitecturePriority</key><array><string>arm64</string></array>
  <key>LSApplicationCategoryType</key><string>public.app-category.video</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSHumanReadableCopyright</key><string>UpscaleForge</string>
</dict>
</plist>
PLIST

# Ad-hoc signature over the whole bundle (arm64 code must be signed to run at all).
codesign --force --deep --sign - --timestamp=none "$APP"
codesign --verify --deep --strict "$APP"

ZIP="$OUT/UpscaleForge-$VERSION-macos-arm64.zip"
rm -f "$ZIP"
ditto -c -k --sequesterRsrc --keepParent "$APP" "$ZIP"
echo "Built $ZIP"
