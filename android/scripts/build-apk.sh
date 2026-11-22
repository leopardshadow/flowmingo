#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ANDROID_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"

if [[ -z "${ANDROID_HOME:-}" && -z "${ANDROID_SDK_ROOT:-}" && ! -f "${ANDROID_DIR}/local.properties" ]]; then
  cat >&2 <<'EOF'
Error: Android SDK not found.

Set ANDROID_HOME (or ANDROID_SDK_ROOT) or create android/local.properties with:
  sdk.dir=/path/to/Android/Sdk
EOF
  exit 1
fi

echo "==> Building Flowmingo Android Debug APK..."
(
  cd "${ANDROID_DIR}"
  ./gradlew :app:assembleDebug
)

APK_PATH="${ANDROID_DIR}/app/build/outputs/apk/debug/app-debug.apk"
if [[ ! -f "${APK_PATH}" ]]; then
  echo "Error: Expected APK not found at ${APK_PATH}" >&2
  exit 1
fi

echo "==> Debug APK ready: ${APK_PATH}"
echo "==> Install on a connected device/emulator with:"
echo "    adb install -r \"${APK_PATH}\""
