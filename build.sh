#!/bin/bash
# Builds PhoneLink.app into dist/. Pass --install to copy it to /Applications.
set -euo pipefail
cd "$(dirname "$0")"
swift build -c release
APP=dist/PhoneLink.app
rm -rf "$APP"; mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp assets/AppIcon.icns "$APP/Contents/Resources/"
cp .build/release/PhoneLink "$APP/Contents/MacOS/"
cat > "$APP/Contents/Info.plist" <<'P'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>local.phonelink</string>
<key>CFBundleName</key><string>PhoneLink</string>
<key>CFBundleExecutable</key><string>PhoneLink</string>
<key>CFBundleIconFile</key><string>AppIcon</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>1.4.1</string>
<key>LSApplicationCategoryType</key><string>public.app-category.utilities</string>
<key>LSMinimumSystemVersion</key><string>14.0</string>
<key>NSLocalNetworkUsageDescription</key><string>PhoneLink connects to your phone over Wi-Fi.</string>
<key>CFBundleDocumentTypes</key><array><dict>
<key>CFBundleTypeName</key><string>Any file</string>
<key>CFBundleTypeRole</key><string>Viewer</string>
<key>LSHandlerRank</key><string>None</string>
<key>LSItemContentTypes</key><array><string>public.data</string><string>public.folder</string></array>
</dict></array>
</dict></plist>
P
codesign --force --sign - "$APP"
if [ "${1:-}" = "--install" ]; then
  DEST=/Applications/PhoneLink.app
  ID=$(defaults read "$DEST/Contents/Info" CFBundleIdentifier 2>/dev/null || true)
  if [ -e "$DEST" ] && [ "$ID" != "local.phonelink" ]; then
    echo "$DEST is a different app; not replacing it" >&2; exit 1
  fi
  rm -rf "$DEST"; cp -R "$APP" /Applications/
  echo "Installed to $DEST"
fi
