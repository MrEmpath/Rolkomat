<#
.SYNOPSIS
    Installs and verifies local companion tools required by Rollkomat:
    1. FFmpeg / FFprobe CLI (via winget)
    2. ABI-matched FFmpeg 8.1 Shared DLLs (for Module 3 Stage 3B real-time engine — pure PowerShell Expand-Archive, no 7-Zip)
    3. Local Python virtual environment (.venv) with pyaaf2 for binary AAF export
.PARAMETER PortableOutputDir
    Optional destination folder (for example, your published Rollkomat app folder) where ffmpeg.exe, ffprobe.exe,
    and all FFmpeg 8.1 Shared DLLs will be staged into <PortableOutputDir>\ffmpeg\ for zero-setup portability.
.PARAMETER SkipSharedDlls
    Skip downloading and staging FFmpeg 8.1 Shared DLLs.
.PARAMETER SkipPython
    Skip Python .venv / pyaaf2 setup.
#>
param(
    [string]$PortableOutputDir = "",
    [switch]$SkipSharedDlls,
    [switch]$SkipPython
)

$ErrorActionPreference = "Stop"

$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$VenvDir = Join-Path $RepoRoot ".venv"
$VenvPython = Join-Path $VenvDir "Scripts\python.exe"
$RequirementsFile = Join-Path $RepoRoot "tools\requirements.txt"
$AafBridgeScript = Join-Path $RepoRoot "tools\aaf_bridge.py"

$FfmpegSharedVersion = "8.1"
$FfmpegSharedZipName = "ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip"
$FfmpegSharedUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/$FfmpegSharedZipName"
$DefaultSharedTarget = Join-Path $env:LOCALAPPDATA "Rollkomat\ffmpeg-shared"
# Exact ABI-matched shared libraries required by FFmpeg.AutoGen 8.1.0
$RequiredDllFiles = @("avcodec-62.dll", "avformat-62.dll", "avutil-60.dll", "swscale-9.dll", "swresample-6.dll")

Write-Host "=== 1. Checking FFmpeg / FFprobe CLI ==="
if (-not (Get-Command ffmpeg -ErrorAction SilentlyContinue)) {
    Write-Host "FFmpeg not found in PATH. Installing Gyan.FFmpeg via winget..."
    winget install --id Gyan.FFmpeg -e --source winget --accept-source-agreements --accept-package-agreements
    if ($LASTEXITCODE -ne 0) {
        throw "winget failed to install Gyan.FFmpeg (exit code $LASTEXITCODE)."
    }
    Write-Host "FFmpeg installed. Note: restart your terminal or Visual Studio if PATH was just updated."
} else {
    Write-Host "FFmpeg CLI is already available: $((Get-Command ffmpeg).Source)"
}

if (-not $SkipSharedDlls) {
    Write-Host "`n=== 2. Staging FFmpeg $FfmpegSharedVersion Shared DLLs (Module 3 Stage 3B Real-Time Engine) ==="
    $TargetDirs = @($DefaultSharedTarget)
    if (-not [string]::IsNullOrWhiteSpace($PortableOutputDir)) {
        $PortableFfmpegDir = Join-Path ([System.IO.Path]::GetFullPath($PortableOutputDir)) "ffmpeg"
        $TargetDirs += $PortableFfmpegDir
    }

    function Test-HasSharedDlls([string]$Directory) {
        if (-not (Test-Path $Directory)) { return $false }
        foreach ($dllName in $RequiredDllFiles) {
            if (-not (Test-Path (Join-Path $Directory $dllName))) { return $false }
        }
        return $true
    }

    $NeedsDownload = $false
    foreach ($dir in $TargetDirs) {
        if (-not (Test-HasSharedDlls $dir)) {
            $NeedsDownload = $true
        }
    }

    if (-not $NeedsDownload) {
        Write-Host "FFmpeg $FfmpegSharedVersion Shared DLLs are already staged in: $($TargetDirs -join ', ')"
    } else {
        $TempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("Rollkomat-ffmpeg-shared-" + [Guid]::NewGuid().ToString("N"))
        $ZipPath = Join-Path $TempRoot $FfmpegSharedZipName
        $ExtractRoot = Join-Path $TempRoot "extracted"
        try {
            New-Item -ItemType Directory -Path $TempRoot -Force | Out-Null
            Write-Host "Downloading $FfmpegSharedUrl ..."
            Invoke-WebRequest -Uri $FfmpegSharedUrl -OutFile $ZipPath -UseBasicParsing

            Write-Host "Extracting archive with built-in Expand-Archive..."
            Expand-Archive -Path $ZipPath -DestinationPath $ExtractRoot -Force

            $BinDir = Get-ChildItem -Path $ExtractRoot -Directory -Recurse | Where-Object { $_.Name -ieq "bin" } | Select-Object -First 1
            if (-not $BinDir) {
                throw "Downloaded archive did not contain a bin/ directory."
            }

            $SourceFiles = Get-ChildItem -Path $BinDir.FullName -File | Where-Object {
                $_.Extension -ieq ".dll" -or $_.Name -ieq "ffmpeg.exe" -or $_.Name -ieq "ffprobe.exe"
            }

            if ($SourceFiles.Count -eq 0) {
                throw "No FFmpeg DLLs or executables were found in $($BinDir.FullName)."
            }

            foreach ($targetDir in $TargetDirs) {
                New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
                foreach ($file in $SourceFiles) {
                    Copy-Item -Path $file.FullName -Destination (Join-Path $targetDir $file.Name) -Force
                }
                Write-Host "Staged $($SourceFiles.Count) file(s) into: $targetDir"
            }
        }
        finally {
            if (Test-Path $TempRoot) {
                Remove-Item -Path $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

if (-not $SkipPython) {
    Write-Host "`n=== 3. Setting up local Python .venv with pyaaf2 ==="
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

    Write-Host "`n=== 4. Verifying pyaaf2 bridge ==="
    & $VenvPython $AafBridgeScript --check
    if ($LASTEXITCODE -ne 0) {
        throw "pyaaf2 verification failed (exit code $LASTEXITCODE)."
    }
}

Write-Host "`nLocal companion tools setup completed."
