# HCSWhisper One-Click Verified Installer for VoiceAttack 2
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$RepoOwner = "lordryn"
$RepoName  = "HCSWhisper"
$AssetName = "HCSWhisper-win-x64.zip"
$ReleaseApiUrl = "https://api.github.com/repos/$RepoOwner/$RepoName/releases/latest"
$ModelUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en.bin"

function Test-AllowedHcsReleaseUrl([string]$RawUrl) {
    $uri = $null
    if (-not [System.Uri]::TryCreate($RawUrl, [System.UriKind]::Absolute, [ref]$uri)) {
        return $false
    }
    if ($uri.Scheme -ne "https") {
        return $false
    }
    if ($uri.Host -ieq "github.com") {
        return $uri.AbsolutePath.StartsWith("/$RepoOwner/$RepoName/", [System.StringComparison]::OrdinalIgnoreCase)
    }
    if ($uri.Host -ieq "objects.githubusercontent.com" -or $uri.Host -ieq "release-assets.githubusercontent.com") {
        return $true
    }
    return $false
}

function Parse-Sha256Hex([string]$RawText) {
    if ([string]::IsNullOrWhiteSpace($RawText)) { return $null }
    $t = $RawText.Trim()
    if ($t.StartsWith("sha256:", [System.StringComparison]::OrdinalIgnoreCase)) {
        $t = $t.Substring(7).Trim()
    }
    $parts = $t -split '\s+'
    $cand = $parts[0].Trim().ToLowerInvariant()
    if ($cand -match '^[0-9a-f]{64}$') {
        return $cand
    }
    return $null
}

Write-Host ""
Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "   HCSWhisper — Verified Installer for VoiceAttack 2      " -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host ""

function Find-VoiceAttack2 {
    $candidates = @(
        "C:\Program Files (x86)\Steam\steamapps\common\VoiceAttack 2",
        "C:\Program Files\Steam\steamapps\common\VoiceAttack 2",
        "C:\Program Files\VoiceAttack 2",
        "C:\Program Files (x86)\VoiceAttack 2"
    )

    # Check all Steam library folders
    $steamVdfs = @(
        "C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf",
        "C:\Program Files\Steam\steamapps\libraryfolders.vdf"
    )
    foreach ($vdf in $steamVdfs) {
        if (Test-Path $vdf) {
            Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' | ForEach-Object {
                $lib = $_.Matches[0].Groups[1].Value -replace '\\\\', '\'
                $candidates += (Join-Path $lib "steamapps\common\VoiceAttack 2")
            }
        }
    }

    # Check Windows Uninstall Registry
    $regPaths = @(
        "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*",
        "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*"
    )
    foreach ($rp in $regPaths) {
        Get-ItemProperty $rp -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like "VoiceAttack 2*" -and $_.InstallLocation } |
            ForEach-Object { $candidates += $_.InstallLocation }
    }

    foreach ($dir in ($candidates | Select-Object -Unique)) {
        if ($dir -and (Test-Path (Join-Path $dir "VoiceAttack.exe")) -and (Test-Path (Join-Path $dir "VoiceAttack.dll"))) {
            return $dir
        }
    }
    return $null
}

$va2Dir = Find-VoiceAttack2
if (-not $va2Dir) {
    Write-Host "Could not auto-detect VoiceAttack 2 in default Steam/Program Files folders." -ForegroundColor Yellow
    Add-Type -AssemblyName System.Windows.Forms
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = "Select your 'VoiceAttack 2' installation folder (containing VoiceAttack.exe)"
    if ($dlg.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
        $va2Dir = $dlg.SelectedPath
    }
}

if (-not $va2Dir -or -not (Test-Path (Join-Path $va2Dir "VoiceAttack.exe"))) {
    throw "VoiceAttack 2 installation was not found. Please install VoiceAttack 2 first."
}

Write-Host "[1/4] Found VoiceAttack 2 at: $va2Dir" -ForegroundColor Green

# Request graceful close of VoiceAttack (never force-kill mid-save!)
$vaProc = Get-Process -Name "VoiceAttack" -ErrorAction SilentlyContinue
if ($vaProc) {
    Write-Host "      Requesting graceful close of running VoiceAttack 2..." -ForegroundColor Yellow
    foreach ($p in $vaProc) {
        [void]$p.CloseMainWindow()
    }
    for ($i = 0; $i -lt 30; $i++) {
        if (-not (Get-Process -Name "VoiceAttack" -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 500
    }
    if (Get-Process -Name "VoiceAttack" -ErrorAction SilentlyContinue) {
        throw "VoiceAttack 2 is still open (possibly waiting to save profile edits). Please close VoiceAttack 2 and re-run the installer."
    }
}

$appsDir = [System.IO.Path]::GetFullPath((Join-Path $va2Dir "Apps")).TrimEnd('\', '/') + '\'
$targetDir = Join-Path $appsDir "HCSWhisper"
New-Item -ItemType Directory -Force -Path $appsDir | Out-Null

# Stage download inside private user-owned directory (%LOCALAPPDATA%\HCSWhisper\updates\<guid>\)
$stageRoot = Join-Path $env:LOCALAPPDATA "HCSWhisper\updates\$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force -Path $stageRoot | Out-Null

try {
    Write-Host "[2/4] Querying signed GitHub Release metadata & downloading package (~18 MB)..." -ForegroundColor Cyan
    $headers = @{
        "Accept" = "application/vnd.github+json"
        "X-GitHub-Api-Version" = "2022-11-28"
        "User-Agent" = "HCSWhisper-Installer/1.3.2"
    }
    $rel = Invoke-RestMethod -Uri $ReleaseApiUrl -Headers $headers -Method Get

    $zipAsset = $rel.assets | Where-Object { $_.name -ieq $AssetName } | Select-Object -First 1
    if (-not $zipAsset) {
        $zipAsset = $rel.assets | Where-Object { $_.name -like "*.zip" } | Select-Object -First 1
    }
    if (-not $zipAsset -or -not (Test-AllowedHcsReleaseUrl $zipAsset.browser_download_url)) {
        throw "Release package asset missing or failed strict GitHub origin check."
    }

    $expectedSha256 = Parse-Sha256Hex ([string]$zipAsset.digest)
    if (-not $expectedSha256) {
        $shaAsset = $rel.assets | Where-Object { $_.name -like "*.sha256" } | Select-Object -First 1
        if ($shaAsset -and (Test-AllowedHcsReleaseUrl $shaAsset.browser_download_url)) {
            $shaBody = (Invoke-WebRequest -Uri $shaAsset.browser_download_url -UseBasicParsing).Content
            if ($shaBody -is [byte[]]) {
                $shaBody = [System.Text.Encoding]::UTF8.GetString($shaBody)
            }
            $expectedSha256 = Parse-Sha256Hex ([string]$shaBody)
        }
    }
    if (-not $expectedSha256) {
        throw "Refusing installation: release asset lacks a verified SHA-256 digest."
    }

    $tmpZip = Join-Path $stageRoot $AssetName
    Invoke-WebRequest -Uri $zipAsset.browser_download_url -OutFile $tmpZip -UseBasicParsing

    $actualSha256 = (Get-FileHash -Path $tmpZip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualSha256 -ne $expectedSha256) {
        throw "SHA-256 digest mismatch! Expected $expectedSha256, got $actualSha256."
    }
    Write-Host "      Verified SHA-256: $actualSha256" -ForegroundColor DarkGreen

    Write-Host "[3/4] Extracting plugin safely into $targetDir..." -ForegroundColor Cyan
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($tmpZip)
    try {
        # Pass 1: Pre-validate all entries against Zip-Slip outside $appsDir
        foreach ($entry in $archive.Entries) {
            $destPath = [System.IO.Path]::GetFullPath((Join-Path $appsDir $entry.FullName))
            if (-not $destPath.StartsWith($appsDir, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Aborted installation: blocked Zip-Slip entry '$($entry.FullName)' outside '$appsDir'."
            }
        }

        if (Test-Path $targetDir) {
            Remove-Item -Recurse -Force $targetDir
        }

        # Pass 2: Entry-by-entry extraction
        foreach ($entry in $archive.Entries) {
            $destPath = [System.IO.Path]::GetFullPath((Join-Path $appsDir $entry.FullName))
            if ([string]::IsNullOrEmpty($entry.Name)) {
                New-Item -ItemType Directory -Force -Path $destPath | Out-Null
                continue
            }
            $parent = [System.IO.Path]::GetDirectoryName($destPath)
            if ($parent) {
                New-Item -ItemType Directory -Force -Path $parent | Out-Null
            }
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destPath, $true)
        }
    } finally {
        $archive.Dispose()
    }
} finally {
    Remove-Item -Recurse -Force $stageRoot -ErrorAction SilentlyContinue
}

# Pre-cache Whisper base.en GGML model so first startup in VoiceAttack is instant
$modelDir = Join-Path $env:LOCALAPPDATA "HCSWhisper\models"
$modelFile = Join-Path $modelDir "ggml-base.en.bin"
New-Item -ItemType Directory -Force -Path $modelDir | Out-Null

if (-not (Test-Path $modelFile) -or (Get-Item $modelFile).Length -lt 100000000) {
    Write-Host "[4/4] Pre-downloading Whisper AI model 'base.en' (141 MB, one-time cache)..." -ForegroundColor Cyan
    $tmpModel = "$modelFile.downloading"
    Invoke-WebRequest -Uri $ModelUrl -OutFile $tmpModel -UseBasicParsing
    Move-Item -Force $tmpModel $modelFile
} else {
    Write-Host "[4/4] Whisper AI model 'base.en' already cached." -ForegroundColor Green
}

Write-Host ""
Write-Host "==========================================================" -ForegroundColor Green
Write-Host "   HCSWhisper Installed Successfully!                     " -ForegroundColor Green
Write-Host "==========================================================" -ForegroundColor Green
Write-Host ""
Write-Host "Next steps:" -ForegroundColor White
Write-Host "  1. Open VoiceAttack 2 -> Options (wrench) -> General -> check 'Enable Plugin Support'"
Write-Host "     (If enabling plugins for the first time, restart VoiceAttack 2 once.)"
Write-Host "  2. Select your HCS Voice Pack profile (Event Horizon, Singularity, etc.)."
Write-Host "     No VoiceAttack profile edits or keybind workarounds are needed!"
Write-Host "  3. Hold RIGHT ALT to speak, or double-click the cyan HCSWhisper tray icon"
Write-Host "     to bind any HOTAS button, Mouse 4/5, Keyboard key, or switch to Open-Mic."
Write-Host ""
