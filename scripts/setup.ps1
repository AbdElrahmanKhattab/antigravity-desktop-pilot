[CmdletBinding()]
param(
    [ValidateSet('lite', 'medium', 'turbo', 'large', 'none')]
    [string]$VoiceTier = 'turbo',
    [switch]$SkipVoice,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$RepoRoot = Split-Path -Parent $PSScriptRoot

$NexusUrl       = 'https://github.com/pironjulien/NexusWindows/releases/download/v3.20.14/NexusWindows-win-x64.zip'
$NexusZipSha256 = '5421504148241cce791ec0c7bbc5ab7607dfd39d94ac7f23ede1642b87950aaf'
$NexusExeSha256 = '9bc04550af88017a14a8079b43567b55102fa4750f38e1804214d671e6ddb715'
$NexusDir       = Join-Path $RepoRoot 'vendor\nexus-windows'
$NexusExe       = Join-Path $NexusDir 'NexusWindows.exe'

$WhisperCatalog = @{
    'lite'   = @{
        File   = 'ggml-small-q5_1.bin'
        Url    = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin'
        Sha256 = 'ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb'
        Size   = '~181 MB'
    }
    'medium' = @{
        File   = 'ggml-medium-q5_0.bin'
        Url    = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-medium-q5_0.bin'
        Sha256 = '19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f'
        Size   = '~514 MB'
    }
    'turbo'  = @{
        File   = 'ggml-large-v3-turbo-q5_0.bin'
        Url    = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q5_0.bin'
        Sha256 = '394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2'
        Size   = '~547 MB'
    }
    'large'  = @{
        File   = 'ggml-large-v3-q5_0.bin'
        Url    = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-q5_0.bin'
        Sha256 = 'd75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1'
        Size   = '~1.01 GB'
    }
}

$SttModelsDir = Join-Path $env:LOCALAPPDATA 'AntigravityDesktopPilot\models\stt'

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

# 4. Fetch & verify Whisper STT model (optional, stored persistently in %LOCALAPPDATA%\AntigravityDesktopPilot\models\stt\)
if ($SkipVoice -or $VoiceTier -eq 'none') {
    Write-Host '[SKIP] Local Whisper voice model download skipped (-SkipVoice / -VoiceTier none).' -ForegroundColor Yellow
} else {
    $spec = $WhisperCatalog[$VoiceTier]
    $WhisperFile = Join-Path $SttModelsDir $spec.File
    New-Item -ItemType Directory -Force -Path $SttModelsDir | Out-Null
    if (Test-FileSha256 -Path $WhisperFile -ExpectedHash $spec.Sha256) {
        Write-Host "[OK] Whisper $($spec.File) ($VoiceTier) already present and SHA-256 verified." -ForegroundColor Green
    } else {
        $tempModel = Join-Path $SttModelsDir ($spec.File + '.' + [guid]::NewGuid().ToString('N') + '.download')
        try {
            Write-Host "Downloading Whisper $($spec.File) ($VoiceTier, $($spec.Size)) from $($spec.Url) ..."
            Invoke-WebRequest -Uri $spec.Url -OutFile $tempModel -UseBasicParsing
            if (-not (Test-FileSha256 -Path $tempModel -ExpectedHash $spec.Sha256)) {
                $got = (Get-FileHash -LiteralPath $tempModel -Algorithm SHA256).Hash
                throw "SHA-256 mismatch for $($spec.File)! Expected $($spec.Sha256), got $got."
            }
            Move-Item -LiteralPath $tempModel -Destination $WhisperFile -Force
            Write-Host "[OK] Whisper $($spec.File) SHA-256 verified at $WhisperFile." -ForegroundColor Green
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
        & dotnet build DesktopPilot.sln -c Release --nologo /warnaserror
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
