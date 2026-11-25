#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MACOS_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
APP_NAME="Flowmingo"
EXECUTABLE_NAME="FlowmingoMac"
BUNDLE_ID="com.flowmingo.macos"
BUILD_APP="${MACOS_DIR}/build/${APP_NAME}.app"
INSTALL_DIR="${FLOWMINGO_INSTALL_DIR:-/Applications}"
INSTALLED_APP="${INSTALL_DIR}/${APP_NAME}.app"

RESET_PERMISSIONS="auto"
OPEN_AFTER_INSTALL="true"

usage() {
  cat <<'EOF'
Usage: ./macos/scripts/install-app.sh [options]

Builds Flowmingo.app in release mode, stops any running instance cleanly,
installs it into /Applications/Flowmingo.app (or $FLOWMINGO_INSTALL_DIR),
handles stale ad-hoc macOS TCC permissions, and relaunches the app.

Options:
  --reset-permissions     Force reset Accessibility & Input Monitoring TCC entries
  --no-reset-permissions  Skip resetting macOS TCC entries even with ad-hoc signing
  --no-open               Install without launching the app afterwards
  -h, --help              Show this help message

Environment:
  CODESIGN_IDENTITY       Code-signing identity (auto-uses "Flowmingo Dev" if present, else "-")
  FLOWMINGO_INSTALL_DIR   Destination folder (default: /Applications)
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --reset-permissions)
      RESET_PERMISSIONS="force"
      shift
      ;;
    --no-reset-permissions)
      RESET_PERMISSIONS="skip"
      shift
      ;;
    --no-open)
      OPEN_AFTER_INSTALL="false"
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Error: Unknown option: $1" >&2
      usage >&2
      exit 1
      ;;
  esac
done

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "Error: install-app.sh must be run on macOS (Darwin)." >&2
  exit 1
fi

# Resolve signing identity up front so build-app.sh and TCC logic stay in sync.
if [[ -z "${CODESIGN_IDENTITY:-}" ]]; then
  if command -v security >/dev/null 2>&1 \
    && security find-identity -v -p codesigning 2>/dev/null | grep -Fq '"Flowmingo Dev"'; then
    CODESIGN_IDENTITY="Flowmingo Dev"
  else
    CODESIGN_IDENTITY="-"
  fi
fi
export CODESIGN_IDENTITY

echo "==> Building ${APP_NAME}.app..."
"${SCRIPT_DIR}/build-app.sh"

echo "==> Stopping any running ${APP_NAME} instance..."
osascript -e "quit app \"${APP_NAME}\"" 2>/dev/null || true
for _ in 1 2 3 4 5 6; do
  if ! pgrep -x "${EXECUTABLE_NAME}" >/dev/null 2>&1; then
    break
  fi
  sleep 0.5
done
if pgrep -x "${EXECUTABLE_NAME}" >/dev/null 2>&1; then
  pkill -9 -x "${EXECUTABLE_NAME}" 2>/dev/null || true
  sleep 1
fi

echo "==> Installing to ${INSTALLED_APP}..."
mkdir -p "${INSTALL_DIR}"
rm -rf "${INSTALLED_APP}"
ditto "${BUILD_APP}" "${INSTALLED_APP}"
xattr -dr com.apple.quarantine "${INSTALLED_APP}" 2>/dev/null || true

SHOULD_RESET="false"
if [[ "${RESET_PERMISSIONS}" == "force" ]]; then
  SHOULD_RESET="true"
elif [[ "${RESET_PERMISSIONS}" == "auto" && "${CODESIGN_IDENTITY}" == "-" ]]; then
  SHOULD_RESET="true"
fi

if [[ "${SHOULD_RESET}" == "true" ]]; then
  echo "==> Resetting stale ad-hoc Accessibility & Input Monitoring permissions (${BUNDLE_ID})..."
  tccutil reset Accessibility "${BUNDLE_ID}" >/dev/null 2>&1 || true
  tccutil reset ListenEvent "${BUNDLE_ID}" >/dev/null 2>&1 || true
fi

if [[ "${OPEN_AFTER_INSTALL}" == "true" ]]; then
  echo "==> Launching ${INSTALLED_APP}..."
  open -n "${INSTALLED_APP}"
fi

echo "==> Install complete: ${INSTALLED_APP}"
if [[ "${SHOULD_RESET}" == "true" ]]; then
  cat <<'EOF'
==> Reminder (ad-hoc signing):
    Open Menu Bar -> 設定與個人字典 -> 權限與引導, re-enable 輔助使用 & 輸入監控, then quit & reopen Flowmingo.
    Tip: Create a self-signed "Flowmingo Dev" Code Signing cert in Keychain Access once so future updates keep permissions automatically.
EOF
fi
