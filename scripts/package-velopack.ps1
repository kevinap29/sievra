<#
.SYNOPSIS
    Packages Sievra (.NET 10 MAUI Blazor Hybrid) into a Velopack Windows installer
    and portable bundle, bundling offline Tailwind CSS, verified rclone.exe, and
    THIRD-PARTY-NOTICES.txt.

.PARAMETER Version
    SemVer release version (e.g. 1.0.0 or 1.2.0-beta.1). Default: 1.0.0.

.PARAMETER UpdateFeedUrl
    Optional HTTPS update feed URL (e.g. https://github.com/owner/repo).

.PARAMETER OutputDir
    Output directory for Velopack installer artifacts. Default: artifacts\releases.

.PARAMETER RcloneVersion
    Optional pinned rclone release tag passthrough to scripts/fetch-rclone.ps1.

.PARAMETER SkipTests
    Skip running dotnet test before publishing.

.PARAMETER ForceFetchRclone
    Force re-downloading and verifying rclone.exe via scripts/fetch-rclone.ps1.

.PARAMETER ReadyToRun
    Enable ReadyToRun (Crossgen2) ahead-of-time compilation during dotnet publish.
    Default: false (faster packaging and smaller installer).
#>
[CmdletBinding()]
param(
    [Parameter()]
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')]
    [string]$Version = '1.0.0',

    [Parameter()]
    [string]$UpdateFeedUrl = '',

    [Parameter()]
    [string]$OutputDir = 'artifacts\releases',

    [Parameter()]
    [string]$RcloneVersion = '',

    [Parameter()]
    [switch]$SkipTests,

    [Parameter()]
    [switch]$ForceFetchRclone,

    [Parameter()]
    [switch]$ReadyToRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$repoRoot = Split-Path -Parent $PSScriptRoot
$fetchRcloneScript = Join-Path $PSScriptRoot 'fetch-rclone.ps1'
$rcloneExePath = Join-Path $repoRoot 'src\Sievra.App\tools\rclone\rclone.exe'
$uiProjectDir = Join-Path $repoRoot 'src\Sievra.UI'
$testsProject = Join-Path $repoRoot 'tests\Sievra.Tests\Sievra.Tests.csproj'
$appProject = Join-Path $repoRoot 'src\Sievra.App\Sievra.App.csproj'
$appIconPath = Join-Path $repoRoot 'src\Sievra.App\Platforms\Windows\appicon.ico'
$noticesSource = Join-Path $repoRoot 'THIRD-PARTY-NOTICES.txt'
$publishDir = Join-Path $repoRoot 'artifacts\publish'

if ([System.IO.Path]::IsPathRooted($OutputDir)) {
    $resolvedOutputDir = $OutputDir
}
else {
    $resolvedOutputDir = Join-Path $repoRoot $OutputDir
}

function Assert-LastExitCode {
    param(
        [Parameter(Mandatory = $true)]
        [string]$StepName
    )

    if ($null -ne $LASTEXITCODE -and $LASTEXITCODE -ne 0) {
        throw "$StepName failed with exit code $LASTEXITCODE."
    }
}

Write-Host "=== Sievra Velopack Packaging Pipeline (v$Version) ===" -ForegroundColor Cyan

# 1. Fetch & verify pinned rclone.exe sidecar
Write-Host "[1/6] Checking bundled rclone.exe..." -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $fetchRcloneScript)) {
    throw "Missing rclone fetch script: $fetchRcloneScript"
}

if ($ForceFetchRclone -or (-not (Test-Path -LiteralPath $rcloneExePath))) {
    $fetchParams = @{}
    if ($ForceFetchRclone) {
        $fetchParams['Force'] = $true
    }
    if (-not [string]::IsNullOrWhiteSpace($RcloneVersion)) {
        $fetchParams['Version'] = $RcloneVersion
    }

    $global:LASTEXITCODE = 0
    & $fetchRcloneScript @fetchParams
    Assert-LastExitCode -StepName 'scripts/fetch-rclone.ps1'
}
else {
    Write-Host "Using existing rclone.exe at: $rcloneExePath" -ForegroundColor Green
}

# 2. Build offline Tailwind CSS in src/Sievra.UI
Write-Host "[2/6] Building offline Tailwind CSS..." -ForegroundColor Cyan
if (-not (Get-Command npm -ErrorAction SilentlyContinue)) {
    throw "Node.js / npm is required to build offline Tailwind CSS in src/Sievra.UI."
}

Push-Location -LiteralPath $uiProjectDir
try {
    if (-not (Test-Path -LiteralPath (Join-Path $uiProjectDir 'node_modules'))) {
        if (Test-Path -LiteralPath (Join-Path $uiProjectDir 'package-lock.json')) {
            Write-Host "Installing npm dependencies (npm ci)..." -ForegroundColor DarkCyan
            $global:LASTEXITCODE = 0
            & npm ci
            Assert-LastExitCode -StepName 'npm ci'
        }
        else {
            Write-Host "Installing npm dependencies (npm install)..." -ForegroundColor DarkCyan
            $global:LASTEXITCODE = 0
            & npm install
            Assert-LastExitCode -StepName 'npm install'
        }
    }

    $global:LASTEXITCODE = 0
    & npm run build
    Assert-LastExitCode -StepName 'npm run build'
}
finally {
    Pop-Location
}

# 3. Run unit tests unless -SkipTests
if (-not $SkipTests) {
    Write-Host "[3/6] Running unit tests (Release)..." -ForegroundColor Cyan
    $global:LASTEXITCODE = 0
    & dotnet test $testsProject -c Release
    Assert-LastExitCode -StepName 'dotnet test'
}
else {
    Write-Host "[3/6] Skipping unit tests (-SkipTests)." -ForegroundColor Yellow
}

# 4. Clean artifacts/publish and publish self-contained win-x64 app
Write-Host "[4/6] Publishing Sievra.App (net10.0-windows10.0.19041.0, win-x64, self-contained)..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

$readyToRunValue = if ($ReadyToRun) { 'true' } else { 'false' }

$publishArgs = @(
    'publish',
    $appProject,
    '-c', 'Release',
    '-f', 'net10.0-windows10.0.19041.0',
    '-r', 'win-x64',
    '--self-contained', 'true',
    "-p:PublishReadyToRun=$readyToRunValue",
    "-p:Version=$Version",
    "-p:ApplicationDisplayVersion=$Version",
    "-p:SievraUpdateFeedUrl=$UpdateFeedUrl",
    '-p:AutoFetchRclone=true',
    '-o', $publishDir
)

$global:LASTEXITCODE = 0
& dotnet @publishArgs
Assert-LastExitCode -StepName 'dotnet publish'

# 5. Verify required publish outputs and bundle THIRD-PARTY-NOTICES.txt
Write-Host "[5/6] Verifying publish payload and third-party notices..." -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $noticesSource)) {
    throw "Required license notices file not found: $noticesSource"
}

$noticesDest = Join-Path $publishDir 'THIRD-PARTY-NOTICES.txt'
Copy-Item -LiteralPath $noticesSource -Destination $noticesDest -Force

$publishedExe = Join-Path $publishDir 'Sievra.App.exe'
$publishedRclone = Join-Path $publishDir 'tools\rclone\rclone.exe'

foreach ($requiredFile in @($publishedExe, $publishedRclone, $noticesDest)) {
    if (-not (Test-Path -LiteralPath $requiredFile)) {
        throw "Publish verification failed. Missing required file: $requiredFile"
    }
}
Write-Host "Verified Sievra.App.exe, tools\rclone\rclone.exe, and THIRD-PARTY-NOTICES.txt." -ForegroundColor Green

# 6. Locate or install Velopack CLI (vpk) and pack release artifacts
Write-Host "[6/6] Packaging Velopack installer..." -ForegroundColor Cyan
$vpkCmd = Get-Command vpk -ErrorAction SilentlyContinue
$dotnetToolsDir = Join-Path $env:USERPROFILE '.dotnet\tools'
$vpkFallbackPath = Join-Path $dotnetToolsDir 'vpk.exe'

if ($null -eq $vpkCmd -and (-not (Test-Path -LiteralPath $vpkFallbackPath))) {
    Write-Host "Velopack CLI (vpk) not found. Installing global dotnet tool 'vpk' (v0.0.1298)..." -ForegroundColor Yellow
    $global:LASTEXITCODE = 0
    & dotnet tool install -g vpk --version 0.0.1298
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to install Velopack CLI ('vpk'). Install manually with: dotnet tool install -g vpk --version 0.0.1298"
    }
}

$vpkExecutable = if ($null -ne $vpkCmd) {
    $vpkCmd.Source
}
elseif (Test-Path -LiteralPath $vpkFallbackPath) {
    $vpkFallbackPath
}
else {
    throw "Velopack CLI ('vpk') could not be located even after installation. Ensure '$dotnetToolsDir' is on PATH or run: dotnet tool install -g vpk"
}

if (-not (Test-Path -LiteralPath $appIconPath)) {
    throw "Required Windows application icon not found: $appIconPath"
}

if (-not (Test-Path -LiteralPath $resolvedOutputDir)) {
    New-Item -ItemType Directory -Path $resolvedOutputDir -Force | Out-Null
}

$vpkArgs = @(
    'pack',
    '--packId', 'Sievra',
    '--packTitle', 'Sievra',
    '--packAuthors', 'Sievra',
    '--packVersion', $Version,
    '--packDir', $publishDir,
    '--mainExe', 'Sievra.App.exe',
    '--icon', $appIconPath,
    '--outputDir', $resolvedOutputDir,
    '--runtime', 'win-x64',
    '--channel', 'win'
)

$global:LASTEXITCODE = 0
& $vpkExecutable @vpkArgs
Assert-LastExitCode -StepName 'vpk pack'

# 7. Print summary of generated installer files
Write-Host ""
Write-Host "=== Velopack Release Artifacts ($resolvedOutputDir) ===" -ForegroundColor Green
$expectedPatterns = @(
    'Sievra-win-Setup.exe',
    'Sievra-win-Portable.zip',
    'RELEASES',
    'releases.win.json',
    '*.nupkg'
)

$generatedFiles = Get-ChildItem -LiteralPath $resolvedOutputDir -File | Sort-Object Name
if ($generatedFiles.Count -eq 0) {
    throw "No release artifacts were generated in: $resolvedOutputDir"
}

foreach ($file in $generatedFiles) {
    $sizeMb = [Math]::Round($file.Length / 1MB, 2)
    Write-Host ("  - {0} ({1} MB)" -f $file.Name, $sizeMb) -ForegroundColor White
}

foreach ($pattern in $expectedPatterns) {
    $matched = Get-ChildItem -LiteralPath $resolvedOutputDir -Filter $pattern -File -ErrorAction SilentlyContinue
    if ($null -eq $matched) {
        Write-Warning "Expected artifact pattern not found: $pattern"
    }
}

Write-Host "Packaging completed successfully for Sievra v$Version." -ForegroundColor Green
