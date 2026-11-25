#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MACOS_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
APP_NAME="Flowmingo"
EXECUTABLE_NAME="FlowmingoMac"
BUNDLE_ID="com.flowmingo.macos"
APP_VERSION="${FLOWMINGO_VERSION:-0.1.0}"
BUILD_DIR="${MACOS_DIR}/build"
APP_BUNDLE="${BUILD_DIR}/${APP_NAME}.app"
CONTENTS_DIR="${APP_BUNDLE}/Contents"
MACOS_BIN_DIR="${CONTENTS_DIR}/MacOS"
RESOURCES_DIR="${CONTENTS_DIR}/Resources"

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "Error: build-app.sh must be run on macOS (Darwin)." >&2
  exit 1
fi

echo "==> Building ${EXECUTABLE_NAME} (release)..."
swift build --package-path "${MACOS_DIR}" -c release --product "${EXECUTABLE_NAME}"

BIN_DIR="$(swift build --package-path "${MACOS_DIR}" -c release --show-bin-path)"
BUILT_BINARY="${BIN_DIR}/${EXECUTABLE_NAME}"

if [[ ! -f "${BUILT_BINARY}" ]]; then
  echo "Error: Built executable not found at ${BUILT_BINARY}" >&2
  exit 1
fi

echo "==> Assembling ${APP_BUNDLE}..."
rm -rf "${APP_BUNDLE}"
mkdir -p "${MACOS_BIN_DIR}" "${RESOURCES_DIR}"

cp "${BUILT_BINARY}" "${MACOS_BIN_DIR}/${EXECUTABLE_NAME}"
chmod +x "${MACOS_BIN_DIR}/${EXECUTABLE_NAME}"

APP_ICON_PNG="${MACOS_DIR}/Resources/AppIcon.png"
ICON_PLIST_ENTRY=""
if [[ -f "${APP_ICON_PNG}" ]]; then
  echo "==> Generating AppIcon.icns from ${APP_ICON_PNG}..."
  ICONSET_DIR="${BUILD_DIR}/AppIcon.iconset"
  rm -rf "${ICONSET_DIR}"
  mkdir -p "${ICONSET_DIR}"

  sips -z 16 16     "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_16x16.png" >/dev/null
  sips -z 32 32     "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_16x16@2x.png" >/dev/null
  sips -z 32 32     "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_32x32.png" >/dev/null
  sips -z 64 64     "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_32x32@2x.png" >/dev/null
  sips -z 128 128   "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_128x128.png" >/dev/null
  sips -z 256 256   "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_128x128@2x.png" >/dev/null
  sips -z 256 256   "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_256x256.png" >/dev/null
  sips -z 512 512   "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_256x256@2x.png" >/dev/null
  sips -z 512 512   "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_512x512.png" >/dev/null
  sips -z 1024 1024 "${APP_ICON_PNG}" --out "${ICONSET_DIR}/icon_512x512@2x.png" >/dev/null

  iconutil -c icns "${ICONSET_DIR}" -o "${RESOURCES_DIR}/AppIcon.icns"
  rm -rf "${ICONSET_DIR}"
  ICON_PLIST_ENTRY=$'    <key>CFBundleIconFile</key>\n    <string>AppIcon</string>\n'
else
  echo "==> No macos/Resources/AppIcon.png found; skipping AppIcon.icns generation."
fi

cat > "${CONTENTS_DIR}/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>zh-Hant</string>
    <key>CFBundleDisplayName</key>
    <string>${APP_NAME}</string>
    <key>CFBundleExecutable</key>
    <string>${EXECUTABLE_NAME}</string>
${ICON_PLIST_ENTRY}    <key>CFBundleIdentifier</key>
    <string>${BUNDLE_ID}</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>${APP_NAME}</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>${APP_VERSION}</string>
    <key>CFBundleVersion</key>
    <string>1</string>
    <key>LSMinimumSystemVersion</key>
    <string>15.0</string>
    <key>LSUIElement</key>
    <true/>
    <key>NSMicrophoneUsageDescription</key>
    <string>Flowmingo 需要使用麥克風錄製語音，以進行中英夾雜語音轉錄與書面整理。</string>
    <key>NSPrincipalClass</key>
    <string>NSApplication</string>
    <key>NSHighResolutionCapable</key>
    <true/>
</dict>
</plist>
EOF

if [[ -z "${CODESIGN_IDENTITY:-}" ]]; then
  if command -v security >/dev/null 2>&1 \
    && security find-identity -v -p codesigning 2>/dev/null | grep -Fq '"Flowmingo Dev"'; then
    CODESIGN_IDENTITY="Flowmingo Dev"
  else
    CODESIGN_IDENTITY="-"
  fi
fi
echo "==> Code signing ${APP_BUNDLE} (identity: ${CODESIGN_IDENTITY})..."
codesign --force --deep --sign "${CODESIGN_IDENTITY}" "${APP_BUNDLE}"

echo "==> Done! App bundle created at: ${APP_BUNDLE}"
echo "Run with: open \"${APP_BUNDLE}\""
