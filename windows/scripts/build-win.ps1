param(
    [ValidateSet("win-x64", "win-arm64", "all")]
    [string]$Runtime = "win-x64",

    [switch]$All,

    [switch]$SkipTests,

    [string]$Configuration = "Release"
)

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$WindowsDir = Split-Path -Parent $ScriptDir
$SolutionPath = Join-Path $WindowsDir "Flowmingo.sln"
$WinProjectPath = Join-Path $WindowsDir "src\Flowmingo.Win\Flowmingo.Win.csproj"
$DistRoot = Join-Path $WindowsDir "dist"

$Runtimes = if ($All -or $Runtime -eq "all") {
    @("win-x64", "win-arm64")
} else {
    @($Runtime)
}

Write-Host "==> Restoring & building Flowmingo Windows solution ($Configuration)..."
dotnet build $SolutionPath --configuration $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

if (-not $SkipTests) {
    Write-Host "==> Running Flowmingo.Core.Tests & Flowmingo.Win.Tests..."
    dotnet test $SolutionPath --configuration $Configuration --no-build --nologo
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

foreach ($rid in $Runtimes) {
    $OutputDir = Join-Path $DistRoot $rid
    if (Test-Path $OutputDir) {
        Remove-Item -Recurse -Force $OutputDir
    }

    Write-Host "==> Publishing self-contained single-file Flowmingo.exe for $rid..."
    dotnet publish $WinProjectPath `
        --configuration $Configuration `
        --runtime $rid `
        --self-contained true `
        --output $OutputDir `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        --nologo

    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }

    $ExePath = Join-Path $OutputDir "Flowmingo.exe"
    if (-not (Test-Path $ExePath)) {
        Write-Error "Expected output executable not found at $ExePath"
        exit 1
    }

    $FileInfo = Get-Item $ExePath
    $SizeMb = [Math]::Round($FileInfo.Length / 1MB, 2)
    $Hash = (Get-FileHash -Algorithm SHA256 $ExePath).Hash
    Write-Host "    Published: $ExePath ($SizeMb MB)"
    Write-Host "    SHA256:    $Hash"
}

Write-Host "==> Build & publish complete!"
