[CmdletBinding()]
param(
    [switch]$PortableOnly,
    [switch]$InstallVoice,
    [switch]$SkipVoice,
    [switch]$NoLaunch,
    [switch]$Uninstall,
    [switch]$PurgeData
)

$ErrorActionPreference = 'Stop'

$InstallRoot = Join-Path $env:LOCALAPPDATA 'Programs\AntigravityDesktopPilot'
$DataRoot    = Join-Path $env:LOCALAPPDATA 'AntigravityDesktopPilot'
$DesktopLnk  = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Antigravity Desktop Pilot.lnk'
$StartLnk    = Join-Path ([Environment]::GetFolderPath('Programs')) 'Antigravity Desktop Pilot.lnk'
$StartupLnk  = Join-Path ([Environment]::GetFolderPath('Startup')) 'Antigravity Desktop Pilot.lnk'

$NexusUrl       = 'https://github.com/pironjulien/NexusWindows/releases/download/v3.20.14/NexusWindows-win-x64.zip'
$NexusZipSha256 = '5421504148241cce791ec0c7bbc5ab7607dfd39d94ac7f23ede1642b87950aaf'
$NexusExeSha256 = '9bc04550af88017a14a8079b43567b55102fa4750f38e1804214d671e6ddb715'

$WhisperUrl    = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin'
$WhisperSha256 = 'AE85E4A935D7A567BD102FE55AFC16BB595BDB618E11B2FC7591BC08120411BB'

function Test-FileSha256 {
    param([string]$Path, [string]$ExpectedHash)
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    return $actual.Equals($ExpectedHash, [System.StringComparison]::OrdinalIgnoreCase)
}

function New-AppShortcut {
    param([string]$ShortcutPath, [string]$TargetExe, [string]$WorkDir, [string]$IconPath)
    $wsh = New-Object -ComObject WScript.Shell
    $sc = $wsh.CreateShortcut($ShortcutPath)
    $sc.TargetPath = $TargetExe
    $sc.WorkingDirectory = $WorkDir
    $sc.Description = 'Antigravity Desktop Pilot — Windows UIA-First AI Companion'
    if (Test-Path -LiteralPath $IconPath) {
        $sc.IconLocation = "$IconPath,0"
    }
    $sc.Save()
}

if ($Uninstall) {
    Write-Host '=== Uninstalling Antigravity Desktop Pilot ===' -ForegroundColor Cyan
    Get-Process -ErrorAction SilentlyContinue |
        Where-Object { $_.ProcessName -in @('DesktopPilot.App', 'DesktopPilot.Bridge') } |
        Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400

    $startFolder = Join-Path ([Environment]::GetFolderPath('Programs')) 'Antigravity Desktop Pilot'
    foreach ($lnk in @($DesktopLnk, $StartLnk, $StartupLnk)) {
        if (Test-Path -LiteralPath $lnk) {
            Remove-Item -LiteralPath $lnk -Force -ErrorAction SilentlyContinue
            Write-Host "[OK] Removed shortcut: $lnk" -ForegroundColor Green
        }
    }
    if (Test-Path -LiteralPath $startFolder) {
        Remove-Item -LiteralPath $startFolder -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "[OK] Removed Start Menu folder: $startFolder" -ForegroundColor Green
    }

    if ($PurgeData -and (Test-Path -LiteralPath $DataRoot)) {
        Remove-Item -LiteralPath $DataRoot -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "[OK] Removed runtime data: $DataRoot" -ForegroundColor Green
    }

    if (Test-Path -LiteralPath $InstallRoot) {
        # Schedule removal cleanly if running from inside InstallRoot
        $currentDir = (Get-Item -LiteralPath $PSScriptRoot).FullName
        if ($currentDir.StartsWith($InstallRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
            Start-Process cmd.exe -ArgumentList "/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q `"$InstallRoot`"" -WindowStyle Hidden
            Write-Host "[OK] Scheduled removal of $InstallRoot" -ForegroundColor Green
        } else {
            Remove-Item -LiteralPath $InstallRoot -Recurse -Force -ErrorAction SilentlyContinue
            Write-Host "[OK] Removed install directory: $InstallRoot" -ForegroundColor Green
        }
    }
    Write-Host 'Uninstall complete. Zero registry, PATH, or Antigravity config changes were made.' -ForegroundColor Green
    return
}

Write-Host '=================================================' -ForegroundColor Cyan
Write-Host '   Antigravity Desktop Pilot — Windows Setup' -ForegroundColor Cyan
Write-Host '=================================================' -ForegroundColor Cyan

# Determine source directory (supports running from extracted zip root or scripts\ subfolder)
$SourceDir = $PSScriptRoot
if (-not (Test-Path -LiteralPath (Join-Path $SourceDir 'DesktopPilot.App.exe'))) {
    $parent = Split-Path -Parent $PSScriptRoot
    if (Test-Path -LiteralPath (Join-Path $parent 'DesktopPilot.App.exe')) {
        $SourceDir = $parent
    } else {
        throw "DesktopPilot.App.exe was not found next to this script ($PSScriptRoot)."
    }
}

$TargetDir = if ($PortableOnly) { $SourceDir } else { $InstallRoot }

if (-not $PortableOnly -and -not $SourceDir.Equals($TargetDir, [System.StringComparison]::OrdinalIgnoreCase)) {
    Write-Host "Installing files to $TargetDir ..." -ForegroundColor Cyan
    Get-Process -ErrorAction SilentlyContinue |
        Where-Object { $_.ProcessName -in @('DesktopPilot.App', 'DesktopPilot.Bridge') } |
        Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300
    New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
    & robocopy $SourceDir $TargetDir /E /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Failed to copy files to $TargetDir (robocopy exit $LASTEXITCODE)." }
    Write-Host "[OK] Installed to $TargetDir" -ForegroundColor Green
}

# 1. Fetch & SHA-256 verify NexusWindows v3.20.14
$NexusDir = Join-Path $TargetDir 'vendor\nexus-windows'
$NexusExe = Join-Path $NexusDir 'NexusWindows.exe'
New-Item -ItemType Directory -Force -Path $NexusDir | Out-Null

if (Test-FileSha256 -Path $NexusExe -ExpectedHash $NexusExeSha256) {
    Write-Host '[OK] NexusWindows v3.20.14 already present and SHA-256 verified.' -ForegroundColor Green
} else {
    $tempZip = Join-Path ([System.IO.Path]::GetTempPath()) ("NexusWindows-v3.20.14-" + [guid]::NewGuid().ToString('N') + '.zip')
    $tempExtract = Join-Path ([System.IO.Path]::GetTempPath()) ("NexusWindows-extract-" + [guid]::NewGuid().ToString('N'))
    try {
        Write-Host 'Downloading NexusWindows v3.20.14 (~13 MB, MIT)...' -ForegroundColor Cyan
        Invoke-WebRequest -Uri $NexusUrl -OutFile $tempZip -UseBasicParsing
        if (-not (Test-FileSha256 -Path $tempZip -ExpectedHash $NexusZipSha256)) {
            throw 'SHA-256 verification failed for NexusWindows-win-x64.zip. Aborting.'
        }
        Expand-Archive -LiteralPath $tempZip -DestinationPath $tempExtract -Force
        $engineExe = Join-Path $tempExtract 'engine\NexusWindows.exe'
        $engineGuards = Join-Path $tempExtract 'engine\garde-fous.json'
        if (-not (Test-Path -LiteralPath $engineExe)) {
            throw 'Expected engine\NexusWindows.exe inside NexusWindows-win-x64.zip.'
        }
        Copy-Item -LiteralPath $engineExe -Destination $NexusExe -Force
        if (Test-Path -LiteralPath $engineGuards) {
            Copy-Item -LiteralPath $engineGuards -Destination (Join-Path $NexusDir 'garde-fous.json') -Force
        }
        if (-not (Test-FileSha256 -Path $NexusExe -ExpectedHash $NexusExeSha256)) {
            throw 'SHA-256 verification failed for extracted NexusWindows.exe. Aborting.'
        }
        Write-Host '[OK] NexusWindows v3.20.14 downloaded and SHA-256 verified.' -ForegroundColor Green
    } finally {
        if (Test-Path -LiteralPath $tempZip) { Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue }
        if (Test-Path -LiteralPath $tempExtract) { Remove-Item -LiteralPath $tempExtract -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# 2. Optional local Whisper voice model (~181 MB)
$WhisperDir  = Join-Path $TargetDir 'vendor\whisper-models'
$WhisperFile = Join-Path $WhisperDir 'ggml-small-q5_1.bin'
$shouldDownloadVoice = $false
if ($InstallVoice) {
    $shouldDownloadVoice = $true
} elseif ($SkipVoice) {
    $shouldDownloadVoice = $false
} elseif (Test-FileSha256 -Path $WhisperFile -ExpectedHash $WhisperSha256) {
    Write-Host '[OK] Local Whisper voice model already present and SHA-256 verified.' -ForegroundColor Green
} else {
    $answer = Read-Host 'Download local offline Push-to-Talk Voice model (Arabic + English, ~181 MB)? [Y/n]'
    if ([string]::IsNullOrWhiteSpace($answer) -or $answer.Trim().ToLowerInvariant().StartsWith('y')) {
        $shouldDownloadVoice = $true
    } else {
        Write-Host '[SKIP] Voice model skipped (you can re-run Install-And-Run.cmd anytime to add voice).' -ForegroundColor Yellow
    }
}

if ($shouldDownloadVoice) {
    New-Item -ItemType Directory -Force -Path $WhisperDir | Out-Null
    if (Test-FileSha256 -Path $WhisperFile -ExpectedHash $WhisperSha256) {
        Write-Host '[OK] Local Whisper voice model already present and SHA-256 verified.' -ForegroundColor Green
    } else {
        $tempModel = Join-Path $WhisperDir ('ggml-small-q5_1.bin.download.' + [guid]::NewGuid().ToString('N'))
        try {
            Write-Host 'Downloading local Whisper ggml-small-q5_1.bin (~181 MB)...' -ForegroundColor Cyan
            Invoke-WebRequest -Uri $WhisperUrl -OutFile $tempModel -UseBasicParsing
            if (-not (Test-FileSha256 -Path $tempModel -ExpectedHash $WhisperSha256)) {
                throw 'SHA-256 verification failed for ggml-small-q5_1.bin. Aborting.'
            }
            Move-Item -LiteralPath $tempModel -Destination $WhisperFile -Force
            Write-Host '[OK] Whisper voice model downloaded and SHA-256 verified.' -ForegroundColor Green
        } finally {
            if (Test-Path -LiteralPath $tempModel) { Remove-Item -LiteralPath $tempModel -Force -ErrorAction SilentlyContinue }
        }
    }
}

# 3. Create Desktop & Start Menu shortcuts (unless -PortableOnly)
$AppExe  = Join-Path $TargetDir 'DesktopPilot.App.exe'
$AppIcon = Join-Path $TargetDir 'assets\antigravity-desktop-pilot.ico'
if (-not $PortableOnly) {
    New-AppShortcut -ShortcutPath $DesktopLnk -TargetExe $AppExe -WorkDir $TargetDir -IconPath $AppIcon
    New-AppShortcut -ShortcutPath $StartLnk   -TargetExe $AppExe -WorkDir $TargetDir -IconPath $AppIcon
    Write-Host '[OK] Created Desktop and Start Menu shortcuts.' -ForegroundColor Green
}

# 4. Check Antigravity CLI (agy.exe)
$agyFound = $null
foreach ($cand in @($env:AGY_PATH, (Join-Path $env:USERPROFILE '.gemini\bin\agy.exe'))) {
    if ($cand -and (Test-Path -LiteralPath $cand)) { $agyFound = $cand; break }
}
if (-not $agyFound) {
    $cmd = Get-Command agy.exe -ErrorAction SilentlyContinue
    if ($cmd) { $agyFound = $cmd.Source }
}

if ($agyFound) {
    Write-Host "[OK] Antigravity CLI found: $agyFound" -ForegroundColor Green
} else {
    Write-Host ''
    Write-Warning 'Google Antigravity CLI (agy.exe) was not found yet.'
    Write-Host 'Install and sign in to Google Antigravity first (https://antigravity.google), then launch Antigravity Desktop Pilot from your Desktop shortcut.' -ForegroundColor Yellow
}

Write-Host ''
Write-Host '=== Setup Complete ===' -ForegroundColor Green
Write-Host "Install location : $TargetDir"
Write-Host 'Hotkeys          : Ctrl+Shift+Space (Pill) | Alt+Shift+Space (Voice) | Ctrl+Alt+F12 (Emergency Stop)'
Write-Host 'Uninstall        : Double-click Uninstall-DesktopPilot.cmd anytime.'

if (-not $NoLaunch -and $agyFound) {
    Write-Host 'Launching Antigravity Desktop Pilot...' -ForegroundColor Cyan
    Start-Process -FilePath $AppExe -WorkingDirectory $TargetDir
}
