# Applies a portable Skyreach profile (config, AGENTS.md, hotwords, voice sample, custom pets)
# to the current PC without overwriting machine-specific state (chats, window position, GPU/mic, secrets).
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File tools\apply-profile.ps1
#   powershell -ExecutionPolicy Bypass -File tools\apply-profile.ps1 -ConfigDir "D:\Skyreach\data" -Force
param(
    [string]$Profile = "shorekeeper",
    [string]$ConfigDir = "",
    [switch]$Force,
    [bool]$SyncPets = $true,
    [string]$DefaultPet = "shorekeeper-solaris"
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$profileDir = Join-Path (Join-Path $repo "profiles") $Profile
if (-not (Test-Path $profileDir)) {
    throw "Profile '$Profile' not found at $profileDir"
}

if ([string]::IsNullOrWhiteSpace($ConfigDir)) {
    $ConfigDir = Join-Path $env:APPDATA "Skyreach"
}
$ConfigDir = [System.IO.Path]::GetFullPath($ConfigDir)
New-Item -ItemType Directory -Force -Path $ConfigDir | Out-Null

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$utf8NoBom = New-Object System.Text.UTF8Encoding $false

function Copy-WithBackup([string]$Source, [string]$Destination, [bool]$OverwriteExisting) {
    if (-not (Test-Path $Source)) { return }
    $destParent = Split-Path -Parent $Destination
    if ($destParent) { New-Item -ItemType Directory -Force -Path $destParent | Out-Null }
    if (Test-Path $Destination) {
        if (-not $OverwriteExisting) {
            Write-Host "[skip] Existing file kept (use -Force to replace): $Destination" -ForegroundColor Yellow
            return
        }
        $backup = "$Destination.bak-$stamp"
        Copy-Item -LiteralPath $Destination -Destination $backup -Force
        Write-Host "[backup] $backup" -ForegroundColor DarkGray
    }
    Copy-Item -LiteralPath $Source -Destination $Destination -Force
    Write-Host "[copy] $Destination" -ForegroundColor Green
}

# 1. Sync custom pets into <ConfigDir>\pets so even an older build immediately gets the latest actions.
$activePetPath = ""
if ($SyncPets) {
    $petsSrcRoot = Join-Path $repo "assets\pets"
    $petsDstRoot = Join-Path $ConfigDir "pets"
    $customPets = @("shorekeeper-solaris", "agy-christmas")
    foreach ($petId in $customPets) {
        $srcPet = Join-Path $petsSrcRoot $petId
        if (-not (Test-Path $srcPet)) { continue }
        $dstPet = Join-Path $petsDstRoot $petId
        New-Item -ItemType Directory -Force -Path $dstPet | Out-Null
        Get-ChildItem -LiteralPath $srcPet -Force | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $dstPet -Recurse -Force
        }
        Write-Host "[pet] Synced $petId -> $dstPet" -ForegroundColor Cyan
    }
    $preferredPetDir = Join-Path $petsDstRoot $DefaultPet
    if (Test-Path $preferredPetDir) {
        $activePetPath = $preferredPetDir
    }
}

# 2. Copy reference voice samples into <ConfigDir>\voice-samples
$voiceSamplePath = ""
$voiceSrcDir = Join-Path $profileDir "voice-samples"
if (Test-Path $voiceSrcDir) {
    $voiceDstDir = Join-Path $ConfigDir "voice-samples"
    New-Item -ItemType Directory -Force -Path $voiceDstDir | Out-Null
    Get-ChildItem -LiteralPath $voiceSrcDir -File | ForEach-Object {
        $dstFile = Join-Path $voiceDstDir $_.Name
        Copy-Item -LiteralPath $_.FullName -Destination $dstFile -Force
        Write-Host "[voice] $dstFile" -ForegroundColor Cyan
        if ($_.Name -eq "shorekeeper-ref-14s.wav" -or [string]::IsNullOrEmpty($voiceSamplePath)) {
            $voiceSamplePath = $dstFile
        }
    }
}

# 3. Copy AGENTS.md and stt-hotwords.txt
Copy-WithBackup (Join-Path $profileDir "AGENTS.md") (Join-Path $ConfigDir "AGENTS.md") $Force.IsPresent
Copy-WithBackup (Join-Path $profileDir "stt-hotwords.txt") (Join-Path $ConfigDir "stt-hotwords.txt") $Force.IsPresent

# 4. Merge config.template.json into <ConfigDir>\config.json while preserving local-only state
$templatePath = Join-Path $profileDir "config.template.json"
$configPath = Join-Path $ConfigDir "config.json"

$templateObj = [System.IO.File]::ReadAllText($templatePath, $utf8NoBom) | ConvertFrom-Json
$merged = [ordered]@{}

if (Test-Path $configPath) {
    $backupConfig = "$configPath.bak-$stamp"
    Copy-Item -LiteralPath $configPath -Destination $backupConfig -Force
    Write-Host "[backup] $backupConfig" -ForegroundColor DarkGray
    $existingObj = [System.IO.File]::ReadAllText($configPath, $utf8NoBom) | ConvertFrom-Json
    foreach ($prop in $existingObj.PSObject.Properties) {
        $merged[$prop.Name] = $prop.Value
    }
}

# Keys that belong strictly to the target PC and should not be overwritten if already present
$preserveIfSet = @(
    "codex_chat", "claude_chat", "antigravity_chat",
    "codex_account", "codex_account_chats", "codex_account_models",
    "window_geometry", "stt_input_device", "gsv_gpu", "audiocpp_gpu",
    "mirror_cdk", "remote_tts_url", "remote_tts_key",
    "remote_tts_model", "remote_tts_voice", "remote_tts_align_model"
)

foreach ($prop in $templateObj.PSObject.Properties) {
    if ($preserveIfSet -contains $prop.Name -and $merged.Contains($prop.Name)) {
        continue
    }
    $merged[$prop.Name] = $prop.Value
}

$merged["pet_path"] = $activePetPath
if (-not [string]::IsNullOrEmpty($voiceSamplePath)) {
    $merged["voice_sample_path"] = $voiceSamplePath
}

$jsonText = ($merged | ConvertTo-Json -Depth 10) + "`n"
[System.IO.File]::WriteAllText($configPath, $jsonText, $utf8NoBom)
Write-Host "[config] Updated $configPath" -ForegroundColor Green

Write-Host ""
Write-Host "Profile '$Profile' applied to $ConfigDir." -ForegroundColor Cyan
Write-Host "If Skyreach is currently running, restart it from the system tray so the updated config and pet animations take effect." -ForegroundColor Yellow
