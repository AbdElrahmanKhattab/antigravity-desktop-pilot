[CmdletBinding()]
param(
    [switch]$SkipVoice,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot

$NexusUrl       = 'https://github.com/pironjulien/NexusWindows/releases/download/v3.20.14/NexusWindows-win-x64.zip'
$NexusZipSha256 = '5421504148241cce791ec0c7bbc5ab7607dfd39d94ac7f23ede1642b87950aaf'
$NexusExeSha256 = '9bc04550af88017a14a8079b43567b55102fa4750f38e1804214d671e6ddb715'
$NexusDir       = Join-Path $RepoRoot 'vendor\nexus-windows'
$NexusExe       = Join-Path $NexusDir 'NexusWindows.exe'

$WhisperUrl    = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin'
$WhisperSha256 = 'AE85E4A935D7A567BD102FE55AFC16BB595BDB618E11B2FC7591BC08120411BB'
$WhisperDir    = Join-Path $RepoRoot 'vendor\whisper-models'
$WhisperFile   = Join-Path $WhisperDir 'ggml-small-q5_1.bin'

function Test-FileSha256 {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ExpectedHash
    )
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    return $actual.Equals($ExpectedHash, [System.StringComparison]::OrdinalIgnoreCase)
}

Write-Host '=== Antigravity Desktop Pilot Setup ===' -ForegroundColor Cyan

# 1. Check .NET SDK
$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnetCmd) {
    throw '.NET 9 SDK was not found in PATH. Install .NET 9 SDK from https://dotnet.microsoft.com/download/dotnet/9.0 and re-run.'
}
$dotnetVersion = (& dotnet --version).Trim()
Write-Host "[OK] .NET SDK: $dotnetVersion" -ForegroundColor Green

# 2. Check Antigravity CLI (agy.exe)
$agyCandidates = @()
if ($env:AGY_PATH) { $agyCandidates += $env:AGY_PATH }
$agyCandidates += (Join-Path $env:USERPROFILE '.gemini\bin\agy.exe')
$agyOnPath = Get-Command agy.exe -ErrorAction SilentlyContinue
if ($agyOnPath) { $agyCandidates += $agyOnPath.Source }
$agyFound = $agyCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
if ($agyFound) {
    Write-Host "[OK] Antigravity CLI: $agyFound" -ForegroundColor Green
} else {
    Write-Warning 'Antigravity CLI (agy.exe) not found at %USERPROFILE%\.gemini\bin\agy.exe or PATH. Install/sign in to Antigravity (or set AGY_PATH) before running the app.'
}

# 3. Fetch & verify NexusWindows v3.20.14
New-Item -ItemType Directory -Force -Path $NexusDir | Out-Null
if (Test-FileSha256 -Path $NexusExe -ExpectedHash $NexusExeSha256) {
    Write-Host '[OK] NexusWindows.exe v3.20.14 already present and SHA-256 verified.' -ForegroundColor Green
} else {
    $tempZip = Join-Path ([System.IO.Path]::GetTempPath()) ("NexusWindows-v3.20.14-" + [guid]::NewGuid().ToString('N') + '.zip')
    $tempExtract = Join-Path ([System.IO.Path]::GetTempPath()) ("NexusWindows-extract-" + [guid]::NewGuid().ToString('N'))
    try {
        Write-Host "Downloading NexusWindows v3.20.14 from $NexusUrl ..."
        Invoke-WebRequest -Uri $NexusUrl -OutFile $tempZip -UseBasicParsing
        if (-not (Test-FileSha256 -Path $tempZip -ExpectedHash $NexusZipSha256)) {
            $got = (Get-FileHash -LiteralPath $tempZip -Algorithm SHA256).Hash
            throw "SHA-256 mismatch for NexusWindows-win-x64.zip! Expected $NexusZipSha256, got $got."
        }
        Write-Host '[OK] NexusWindows ZIP SHA-256 verified. Extracting engine...' -ForegroundColor Green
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
            throw "SHA-256 mismatch for extracted NexusWindows.exe! Expected $NexusExeSha256."
        }
        Write-Host '[OK] NexusWindows.exe SHA-256 verified.' -ForegroundColor Green
    } finally {
        if (Test-Path -LiteralPath $tempZip) { Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue }
        if (Test-Path -LiteralPath $tempExtract) { Remove-Item -LiteralPath $tempExtract -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# 4. Fetch & verify Whisper model (optional)
if ($SkipVoice) {
    Write-Host '[SKIP] Local Whisper voice model download skipped (-SkipVoice).' -ForegroundColor Yellow
} else {
    New-Item -ItemType Directory -Force -Path $WhisperDir | Out-Null
    if (Test-FileSha256 -Path $WhisperFile -ExpectedHash $WhisperSha256) {
        Write-Host '[OK] Whisper ggml-small-q5_1.bin already present and SHA-256 verified.' -ForegroundColor Green
    } else {
        $tempModel = Join-Path $WhisperDir ('ggml-small-q5_1.bin.download.' + [guid]::NewGuid().ToString('N'))
        try {
            Write-Host "Downloading Whisper ggml-small-q5_1.bin (~181 MB) from $WhisperUrl ..."
            Invoke-WebRequest -Uri $WhisperUrl -OutFile $tempModel -UseBasicParsing
            if (-not (Test-FileSha256 -Path $tempModel -ExpectedHash $WhisperSha256)) {
                $got = (Get-FileHash -LiteralPath $tempModel -Algorithm SHA256).Hash
                throw "SHA-256 mismatch for ggml-small-q5_1.bin! Expected $WhisperSha256, got $got."
            }
            Move-Item -LiteralPath $tempModel -Destination $WhisperFile -Force
            Write-Host '[OK] Whisper ggml-small-q5_1.bin SHA-256 verified.' -ForegroundColor Green
        } finally {
            if (Test-Path -LiteralPath $tempModel) { Remove-Item -LiteralPath $tempModel -Force -ErrorAction SilentlyContinue }
        }
    }
}

# 5. Build & test solution
if (-not $SkipBuild) {
    Push-Location $RepoRoot
    try {
        Write-Host 'Building DesktopPilot.sln (Release)...' -ForegroundColor Cyan
        & dotnet build DesktopPilot.sln -c Release --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE." }

        Write-Host 'Running xUnit test suite...' -ForegroundColor Cyan
        & dotnet test DesktopPilot.sln -c Release --no-build --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet test failed with exit code $LASTEXITCODE." }
    } finally {
        Pop-Location
    }
}

$AppExe = Join-Path $RepoRoot 'src\DesktopPilot.App\bin\Release\net9.0-windows10.0.19041.0\DesktopPilot.App.exe'
Write-Host ''
Write-Host '=== Setup Complete ===' -ForegroundColor Green
Write-Host 'Next commands:'
Write-Host "  1. Verify environment : & `"$AppExe`" --doctor | Out-Host"
Write-Host "  2. Run smoke test     : & `"$AppExe`" --smoke-test | Out-Host"
Write-Host "  3. Launch Pilot       : & `"$AppExe`""
