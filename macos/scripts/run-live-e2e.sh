#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MACOS_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "Error: run-live-e2e.sh must be run on macOS (Darwin) so CoreAudio/AVFoundation and /usr/bin/say are available." >&2
  exit 1
fi

if [[ -z "${GEMINI_API_KEY:-}" || -z "${GEMINI_API_KEY//[[:space:]]/}" ]]; then
  cat >&2 <<'EOF'
Error: GEMINI_API_KEY is not set.

Usage:
  GEMINI_API_KEY="your-gemini-api-key" ./macos/scripts/run-live-e2e.sh

Optional environment variables:
  GEMINI_MODEL="gemini-2.5-flash"                 Override Gemini model (default: gemini-2.5-flash)
  FLOWMINGO_E2E_AUDIO="/path/to/recording.caf"    Use a custom audio file instead of /usr/bin/say
EOF
  exit 1
fi

echo "==> Running Flowmingo Live Gemini E2E test (real audio -> MacAudioCompressor -> Gemini Flash -> SQLiteVault)..."
swift test --package-path "${MACOS_DIR}" --filter LiveGeminiE2ETests
