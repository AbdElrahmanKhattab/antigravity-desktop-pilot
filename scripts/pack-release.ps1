[CmdletBinding()]
param(
    [string]$Version = '1.0.0'
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot
$DistRoot = Join-Path $RepoRoot 'dist'
$StageName = "AntigravityDesktopPilot-v$Version-win-x64"
$StageDir = Join-Path $DistRoot $StageName
$BridgeTemp = Join-Path $DistRoot '_bridge-publish'
$ZipPath = Join-Path $DistRoot "$StageName.zip"
$SumsPath = Join-Path $DistRoot 'SHA256SUMS.txt'

if (Test-Path -LiteralPath $StageDir) { Remove-Item -LiteralPath $StageDir -Recurse -Force }
if (Test-Path -LiteralPath $BridgeTemp) { Remove-Item -LiteralPath $BridgeTemp -Recurse -Force }
if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }
New-Item -ItemType Directory -Force -Path $StageDir | Out-Null

Push-Location $RepoRoot
try {
    Write-Host "=== Publishing DesktopPilot.App (self-contained win-x64, v$Version) ===" -ForegroundColor Cyan
    & dotnet publish src\DesktopPilot.App\DesktopPilot.App.csproj -c Release -r win-x64 --self-contained true -p:Version=$Version -p:DebugType=None -p:DebugSymbols=false -o $StageDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish DesktopPilot.App failed ($LASTEXITCODE)." }

    Write-Host "=== Publishing DesktopPilot.Bridge (self-contained win-x64, v$Version) ===" -ForegroundColor Cyan
    & dotnet publish src\DesktopPilot.Bridge\DesktopPilot.Bridge.csproj -c Release -r win-x64 --self-contained true -p:Version=$Version -p:DebugType=None -p:DebugSymbols=false -o $BridgeTemp --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish DesktopPilot.Bridge failed ($LASTEXITCODE)." }

    # Overlay Bridge's self-contained apphost + runtimeconfig/deps so Bridge works without system .NET 9 installed
    foreach ($f in @('DesktopPilot.Bridge.exe', 'DesktopPilot.Bridge.dll', 'DesktopPilot.Bridge.deps.json', 'DesktopPilot.Bridge.runtimeconfig.json')) {
        $srcFile = Join-Path $BridgeTemp $f
        if (Test-Path -LiteralPath $srcFile) {
            Copy-Item -LiteralPath $srcFile -Destination (Join-Path $StageDir $f) -Force
        }
    }

    # Ensure assets\antigravity-desktop-pilot.ico and bundled offline voice previews are present
    $assetsDir = Join-Path $StageDir 'assets'
    New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null
    Copy-Item -LiteralPath (Join-Path $RepoRoot 'assets\antigravity-desktop-pilot.ico') -Destination (Join-Path $assetsDir 'antigravity-desktop-pilot.ico') -Force
    $previewSrcDir = Join-Path $RepoRoot 'assets\voice-previews'
    if (Test-Path -LiteralPath $previewSrcDir) {
        $previewOutDir = Join-Path $assetsDir 'voice-previews'
        New-Item -ItemType Directory -Force -Path $previewOutDir | Out-Null
        Copy-Item -Path (Join-Path $previewSrcDir '*.mp3') -Destination $previewOutDir -Force
    }

    # Copy user-friendly docs & installer scripts
    $scriptsOut = Join-Path $StageDir 'scripts'
    New-Item -ItemType Directory -Force -Path $scriptsOut | Out-Null
    Copy-Item -LiteralPath (Join-Path $RepoRoot 'scripts\Install-DesktopPilot.ps1') -Destination (Join-Path $scriptsOut 'Install-DesktopPilot.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $RepoRoot 'README.md') -Destination (Join-Path $StageDir 'README.md') -Force
    Copy-Item -LiteralPath (Join-Path $RepoRoot 'LICENSE') -Destination (Join-Path $StageDir 'LICENSE') -Force

    $vendorOut = Join-Path $StageDir 'vendor'
    New-Item -ItemType Directory -Force -Path $vendorOut | Out-Null
    Copy-Item -LiteralPath (Join-Path $RepoRoot 'vendor\README.md') -Destination (Join-Path $vendorOut 'README.md') -Force

    # Write double-click friendly CMD launchers
    $installCmd = @'
@echo off
title Antigravity Desktop Pilot - Setup
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Install-DesktopPilot.ps1" %*
if errorlevel 1 (
    echo.
    echo Setup encountered an error. Review the message above.
    pause
)
'@
    Set-Content -LiteralPath (Join-Path $StageDir 'Install-And-Run.cmd') -Value $installCmd -Encoding Ascii

    $uninstallCmd = @'
@echo off
title Antigravity Desktop Pilot - Uninstall
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Install-DesktopPilot.ps1" -Uninstall %*
pause
'@
    Set-Content -LiteralPath (Join-Path $StageDir 'Uninstall-DesktopPilot.cmd') -Value $uninstallCmd -Encoding Ascii

    # Clean up temporary bridge publish dir and any stray PDBs
    Remove-Item -LiteralPath $BridgeTemp -Recurse -Force -ErrorAction SilentlyContinue
    Get-ChildItem -Path $StageDir -Recurse -Filter '*.pdb' | Remove-Item -Force -ErrorAction SilentlyContinue

    Write-Host "=== Creating Release ZIP: $ZipPath ===" -ForegroundColor Cyan
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($StageDir, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

    $zipHash = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipSizeMb = [Math]::Round((Get-Item -LiteralPath $ZipPath).Length / 1MB, 2)
    Write-Host "[OK] Portable ZIP ready: $ZipPath ($zipSizeMb MB)" -ForegroundColor Green

    # Publish branded single-file Setup .exe embedding the portable ZIP payload
    $InstallerTemp = Join-Path $DistRoot '_installer-publish'
    $SetupExeName  = "AntigravityDesktopPilot-Setup-v$Version-win-x64.exe"
    $SetupExePath  = Join-Path $DistRoot $SetupExeName
    if (Test-Path -LiteralPath $InstallerTemp) { Remove-Item -LiteralPath $InstallerTemp -Recurse -Force }
    if (Test-Path -LiteralPath $SetupExePath) { Remove-Item -LiteralPath $SetupExePath -Force }

    Write-Host "=== Building Branded Single-File Installer: $SetupExeName ===" -ForegroundColor Cyan
    & dotnet publish src\DesktopPilot.Installer\DesktopPilot.Installer.csproj `
        -c Release -r win-x64 --self-contained true `
        -p:Version=$Version `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None -p:DebugSymbols=false `
        "-p:PayloadZipPath=$ZipPath" `
        -o $InstallerTemp --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish DesktopPilot.Installer failed ($LASTEXITCODE)." }

    $builtSetup = Join-Path $InstallerTemp 'AntigravityDesktopPilot-Setup.exe'
    if (-not (Test-Path -LiteralPath $builtSetup)) {
        throw "Expected installer executable at $builtSetup."
    }
    Copy-Item -LiteralPath $builtSetup -Destination $SetupExePath -Force
    Remove-Item -LiteralPath $InstallerTemp -Recurse -Force -ErrorAction SilentlyContinue

    $setupHash = (Get-FileHash -LiteralPath $SetupExePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $setupSizeMb = [Math]::Round((Get-Item -LiteralPath $SetupExePath).Length / 1MB, 2)

    $sumsLines = @(
        "$setupHash  $SetupExeName",
        "$zipHash  $StageName.zip"
    )
    [System.IO.File]::WriteAllText($SumsPath, ($sumsLines -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

    Write-Host "[OK] Branded Setup EXE ready: $SetupExePath ($setupSizeMb MB)" -ForegroundColor Green
    Write-Host "[OK] Setup SHA-256 : $setupHash" -ForegroundColor Green
    Write-Host "[OK] ZIP SHA-256   : $zipHash" -ForegroundColor Green
} finally {
    Pop-Location
}
