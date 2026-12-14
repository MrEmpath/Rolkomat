<#
.SYNOPSIS
    Installs and verifies local companion tools required by Rollkomat:
    FFmpeg/FFprobe (via winget) and a local Python virtual environment with pyaaf2.
#>

$ErrorActionPreference = "Stop"

$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$VenvDir = Join-Path $RepoRoot ".venv"
$VenvPython = Join-Path $VenvDir "Scripts\python.exe"
$RequirementsFile = Join-Path $RepoRoot "tools\requirements.txt"
$AafBridgeScript = Join-Path $RepoRoot "tools\aaf_bridge.py"

Write-Host "=== 1. Checking FFmpeg / FFprobe ==="
if (-not (Get-Command ffmpeg -ErrorAction SilentlyContinue)) {
    Write-Host "FFmpeg not found in PATH. Installing Gyan.FFmpeg via winget..."
    winget install --id Gyan.FFmpeg -e --source winget --accept-source-agreements --accept-package-agreements
    if ($LASTEXITCODE -ne 0) {
        throw "winget failed to install Gyan.FFmpeg (exit code $LASTEXITCODE)."
    }
    Write-Host "FFmpeg installed. Note: restart your terminal or Visual Studio if PATH was just updated."
} else {
    Write-Host "FFmpeg is already available: $((Get-Command ffmpeg).Source)"
}

Write-Host "`n=== 2. Setting up local Python .venv with pyaaf2 ==="
if (-not (Get-Command python -ErrorAction SilentlyContinue)) {
    throw "Python 3.10+ was not found in PATH. Install Python before running this script."
}

if (-not (Test-Path $VenvPython)) {
    Write-Host "Creating virtual environment at $VenvDir..."
    python -m venv $VenvDir
}

Write-Host "Installing Python dependencies from $RequirementsFile..."
# Use the host pip targeting the virtual environment so modern Windows trust-store TLS verification applies.
python -m pip --python $VenvPython install -r $RequirementsFile
if ($LASTEXITCODE -ne 0) {
    throw "pip failed to install dependencies from $RequirementsFile (exit code $LASTEXITCODE)."
}

Write-Host "`n=== 3. Verifying pyaaf2 bridge ==="
& $VenvPython $AafBridgeScript --check
if ($LASTEXITCODE -ne 0) {
    throw "pyaaf2 verification failed (exit code $LASTEXITCODE)."
}

Write-Host "`nLocal companion tools setup completed."
