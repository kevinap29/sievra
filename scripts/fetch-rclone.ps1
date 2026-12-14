<#
.SYNOPSIS
    Downloads the official pinned rclone Windows binary (amd64), verifies its SHA-256
    checksum against official SHA256SUMS, and installs it as an isolated sidecar under
    src/Sievra.App/tools/rclone/rclone.exe.

.PARAMETER Version
    Pinned rclone release tag (minimum v1.71.0). Default: v1.71.0.

.PARAMETER Force
    Overwrite existing rclone.exe if already present.

.PARAMETER OutputPath
    Optional destination path for rclone.exe. Defaults to src/Sievra.App/tools/rclone/rclone.exe.
#>
[CmdletBinding()]
param(
    [Parameter()]
    [ValidatePattern('^v\d+\.\d+\.\d+$')]
    [string]$Version = 'v1.71.0',

    [Parameter()]
    [switch]$Force,

    [Parameter()]
    [string]$OutputPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Enforce TLS 1.2+ for Windows PowerShell 5.1 compatibility
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 -bor [Net.SecurityProtocolType]::Tls13

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot 'src\Sievra.App\tools\rclone\rclone.exe'
}

$outputDir = Split-Path -Parent $OutputPath

# Validate minimum version (>= v1.71.0)
$parsedVersion = [Version]($Version.TrimStart('v'))
$minVersion = [Version]'1.71.0'
if ($parsedVersion -lt $minVersion) {
    throw "Requested rclone version '$Version' is below minimum supported version 'v1.71.0'."
}

if ((Test-Path -LiteralPath $OutputPath) -and (-not $Force)) {
    Write-Host "Bundled rclone.exe already exists at: $OutputPath" -ForegroundColor Green
    Write-Host "Pass -Force to re-download and overwrite." -ForegroundColor DarkGray
    exit 0
}

$archiveName = "rclone-$Version-windows-amd64.zip"
$baseUrl = "https://downloads.rclone.org/$Version"
$archiveUrl = "$baseUrl/$archiveName"
$checksumsUrl = "$baseUrl/SHA256SUMS"

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("sievra-rclone-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

try {
    $checksumsFile = Join-Path $tempRoot 'SHA256SUMS'
    $archiveFile = Join-Path $tempRoot $archiveName
    $extractDir = Join-Path $tempRoot 'extract'

    Write-Host "Fetching official SHA256SUMS from $checksumsUrl ..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $checksumsUrl -OutFile $checksumsFile -UseBasicParsing

    $checksumLines = Get-Content -LiteralPath $checksumsFile
    $expectedHash = $null
    foreach ($line in $checksumLines) {
        if ($line -match '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') {
            $hashCandidate = $Matches[1].ToLowerInvariant()
            $fileCandidate = $Matches[2].Trim()
            if ($fileCandidate -eq $archiveName) {
                $expectedHash = $hashCandidate
                break
            }
        }
    }

    if ([string]::IsNullOrWhiteSpace($expectedHash)) {
        throw "Could not find SHA-256 checksum entry for '$archiveName' in official SHA256SUMS."
    }

    Write-Host "Downloading $archiveUrl ..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $archiveUrl -OutFile $archiveFile -UseBasicParsing

    Write-Host "Verifying SHA-256 checksum ..." -ForegroundColor Cyan
    $actualHash = (Get-FileHash -LiteralPath $archiveFile -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHash) {
        throw "SHA-256 verification FAILED for '$archiveName'! Expected: $expectedHash, Actual: $actualHash"
    }
    Write-Host "SHA-256 verified: $actualHash" -ForegroundColor Green

    Write-Host "Extracting rclone.exe ..." -ForegroundColor Cyan
    Expand-Archive -LiteralPath $archiveFile -DestinationPath $extractDir -Force

    $extractedExe = Get-ChildItem -Path $extractDir -Filter 'rclone.exe' -Recurse | Select-Object -First 1
    if ($null -eq $extractedExe) {
        throw "rclone.exe was not found inside '$archiveName'."
    }

    if (-not (Test-Path -LiteralPath $outputDir)) {
        New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
    }

    Copy-Item -LiteralPath $extractedExe.FullName -Destination $OutputPath -Force
    Write-Host "Installed isolated rclone sidecar to: $OutputPath" -ForegroundColor Green

    $versionOutput = & $OutputPath version | Select-Object -First 1
    Write-Host "Verified binary: $versionOutput" -ForegroundColor Green
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
