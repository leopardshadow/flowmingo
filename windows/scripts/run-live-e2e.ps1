$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$WindowsDir = Split-Path -Parent $ScriptDir

if ([string]::IsNullOrWhiteSpace($env:GEMINI_API_KEY)) {
    Write-Error @"
Error: GEMINI_API_KEY is not set.

Usage:
  `$env:GEMINI_API_KEY = "your-gemini-api-key"
  .\windows\scripts\run-live-e2e.ps1

Optional environment variables:
  `$env:GEMINI_MODEL = "gemini-3.5-flash-lite"           # Override Gemini model (default: gemini-3.5-flash-lite)
  `$env:FLOWMINGO_E2E_AUDIO = "C:\path\to\recording.wav" # Use a custom .wav/.m4a/.caf file instead of synthesized audio
"@
    exit 1
}

Write-Host "==> Running Flowmingo Windows Flowmingo.LiveE2E (.NET 8 -> Gemini -> SQLite WAL)..."
$ProjectPath = Join-Path $WindowsDir "src\Flowmingo.LiveE2E\Flowmingo.LiveE2E.csproj"
dotnet run --project $ProjectPath --configuration Release
exit $LASTEXITCODE
