<#
.SYNOPSIS
    Build GitHubProxy.exe and Watchdog.exe from the C# sources.
.DESCRIPTION
    Uses the C# compiler (csc.exe) that ships with .NET Framework 4.x on Windows 10/11,
    so no Visual Studio or .NET SDK is required. Output goes to dist\.
.PARAMETER Package
    Also downloads the official warp-plus release and packages everything
    (GitHubProxy.exe, Watchdog.exe, warp-plus.exe, README.md) into
    dist\GitHub-Control-win-x64.zip
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build.ps1
    powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -Package
#>
[CmdletBinding()]
param(
    [switch]$Package
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$srcDir = Join-Path $root 'src'
$distDir = Join-Path $root 'dist'

# ---- 1. Locate csc.exe (.NET Framework 4.x) ----
$cscCandidates = @(
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) {
    throw 'csc.exe not found (.NET Framework 4.x is required). Please run this on Windows 10/11.'
}
Write-Host "Compiler: $csc"

# ---- 2. Prepare output directory ----
if (Test-Path $distDir) { Remove-Item -Recurse -Force $distDir }
New-Item -ItemType Directory -Path $distDir | Out-Null

# ---- 3. Build GitHubProxy.exe ----
$proxyExe = Join-Path $distDir 'GitHubProxy.exe'
$proxyArgs = @(
    '/nologo', '/optimize+', '/target:exe',
    "/out:$proxyExe",
    '/reference:System.IO.Compression.dll',
    '/reference:System.IO.Compression.FileSystem.dll',
    (Join-Path $srcDir 'GitHubProxy.cs')
)
Write-Host 'Building GitHubProxy.exe ...'
& $csc @proxyArgs
if ($LASTEXITCODE -ne 0) { throw "Building GitHubProxy.exe failed (exit code $LASTEXITCODE)" }

# ---- 4. Build Watchdog.exe ----
$watchdogExe = Join-Path $distDir 'Watchdog.exe'
$watchdogArgs = @(
    '/nologo', '/optimize+', '/target:winexe',
    "/out:$watchdogExe",
    (Join-Path $srcDir 'Watchdog.cs')
)
Write-Host 'Building Watchdog.exe ...'
& $csc @watchdogArgs
if ($LASTEXITCODE -ne 0) { throw "Building Watchdog.exe failed (exit code $LASTEXITCODE)" }

Write-Host "Build finished: $proxyExe, $watchdogExe"

# ---- 5. Optional: download warp-plus and package ----
if ($Package) {
    $warpUrl = 'https://github.com/bepass-org/warp-plus/releases/latest/download/warp-plus_windows-amd64.zip'
    $warpZip = Join-Path $distDir 'warp-plus_windows-amd64.zip'
    Write-Host "Downloading warp-plus: $warpUrl"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $warpUrl -OutFile $warpZip -UseBasicParsing
    $warpStage = Join-Path $distDir 'warp-stage'
    Expand-Archive -Path $warpZip -DestinationPath $warpStage -Force
    $warpExe = Get-ChildItem -Path $warpStage -Recurse -Filter 'warp-plus*.exe' | Select-Object -First 1
    if (-not $warpExe) { throw 'warp-plus.exe not found in the downloaded archive' }
    Copy-Item $warpExe.FullName (Join-Path $distDir 'warp-plus.exe') -Force
    Remove-Item -Recurse -Force $warpStage, $warpZip

    $packageZip = Join-Path $distDir 'GitHub-Control-win-x64.zip'
    $files = @(
        (Join-Path $distDir 'GitHubProxy.exe'),
        (Join-Path $distDir 'Watchdog.exe'),
        (Join-Path $distDir 'warp-plus.exe'),
        (Join-Path $root 'README.md')
    )
    Compress-Archive -Path $files -DestinationPath $packageZip -Force
    Write-Host "Package created: $packageZip"
}

Write-Host 'Done.'
