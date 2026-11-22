#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ANDROID_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"

if [[ -z "${GEMINI_API_KEY:-}" || -z "${GEMINI_API_KEY//[[:space:]]/}" ]]; then
  cat >&2 <<'EOF'
Error: GEMINI_API_KEY is not set.

Usage:
  GEMINI_API_KEY="your-gemini-api-key" ./android/scripts/run-live-e2e.sh

Optional environment variables:
  GEMINI_MODEL="gemini-3.5-flash-lite"           Override Gemini model (default: gemini-3.5-flash-lite)
  FLOWMINGO_E2E_AUDIO="/path/to/recording.wav"   Use a custom .wav/.m4a/.caf file instead of synthesized audio
EOF
  exit 1
fi

echo "==> Running Flowmingo Android :core Live Gemini E2E (zero Android device required)..."
(
  cd "${ANDROID_DIR}"
  ./gradlew :core:runLiveE2E --console=plain
)
