<#
.SYNOPSIS
    Build an air-gapped NuGet + npm dependency cache for offline VisionStudio builds/publishes.
.DESCRIPTION
    Restores backend dependencies for the requested RuntimeIdentifiers (default: win-x64, linux-x64)
    and npm packages (frontend + tools/contract-gen), collecting all .nupkg archives into
    <OutputDir>/nuget-feed with a self-contained nuget.config, and npm tarballs into
    <OutputDir>/npm-cache. Writes SHA256SUMS for cache integrity verification.
#>
param(
    [string]$OutputDir = '',
    [string[]]$RuntimeIdentifiers = @('win-x64', 'linux-x64'),
    [switch]$SkipNpm
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputDir) { $OutputDir = Join-Path $root 'artifacts/offline-cache' }
$fullOut = [System.IO.Path]::GetFullPath($OutputDir)
$nugetFeedDir = Join-Path $fullOut 'nuget-feed'
$npmCacheDir = Join-Path $fullOut 'npm-cache'

New-Item -ItemType Directory -Force -Path $nugetFeedDir, $npmCacheDir | Out-Null

Write-Host "== Building VisionStudio Offline Dependency Cache =="
Write-Host "  Output : $fullOut"
Write-Host "  RIDs   : $($RuntimeIdentifiers -join ', ')"

# 1) Restore NuGet packages (reusing local global-packages cache) and collect resolved .nupkg files
$sln = Join-Path $root 'backend/VisionStudio.slnx'
& dotnet restore $sln
if ($LASTEXITCODE -ne 0) { throw "dotnet restore (portable) failed (exit $LASTEXITCODE)." }

foreach ($rid in $RuntimeIdentifiers) {
    if ([string]::IsNullOrWhiteSpace($rid)) { continue }
    & dotnet restore (Join-Path $root 'backend/src/VisionStudio.Api/VisionStudio.Api.csproj') -r $rid -p:SelfContained=true
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore (-r $rid) failed (exit $LASTEXITCODE)." }
    & dotnet restore (Join-Path $root 'backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj') -r $rid -p:SelfContained=true
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore OfflineTool (-r $rid) failed (exit $LASTEXITCODE)." }
    & dotnet restore (Join-Path $root 'backend/src/VisionStudio.SqliteSnapshot/VisionStudio.SqliteSnapshot.csproj') -r $rid -p:SelfContained=true
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore SqliteSnapshot (-r $rid) failed (exit $LASTEXITCODE)." }
}

$localsLine = (& dotnet nuget locals global-packages --list | Out-String).Trim()
$globalPackages = ($localsLine -replace '^[^:]+:\s*', '').Trim()
if (-not (Test-Path $globalPackages)) { throw "NuGet global-packages path not found: $globalPackages" }

$offlineToolProj = Join-Path $root 'backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj'
& dotnet build $offlineToolProj -c Release --no-restore --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Failed to build OfflineTool." }

& dotnet run --project $offlineToolProj -c Release --no-build -- collect-nuget-feed (Join-Path $root 'backend') $globalPackages $nugetFeedDir
if ($LASTEXITCODE -ne 0) { throw "collect-nuget-feed failed." }
$copiedCount = @(Get-ChildItem -Path $nugetFeedDir -Filter '*.nupkg' -File).Count

$nugetConfig = @'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="visionstudio-offline" value="./nuget-feed" />
  </packageSources>
</configuration>
'@
Set-Content -Path (Join-Path $fullOut 'nuget.config') -Value $nugetConfig -Encoding UTF8
Write-Host "Collected $copiedCount NuGet package(s) into $nugetFeedDir"

# 2) Populate offline npm cache from lockfiles
if (-not $SkipNpm) {
    Push-Location (Join-Path $root 'frontend')
    try {
        npm ci --cache $npmCacheDir --prefer-offline --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw "frontend npm ci failed (exit $LASTEXITCODE)." }
        if (Test-Path 'tools/contract-gen/package-lock.json') {
            npm ci --prefix tools/contract-gen --cache $npmCacheDir --prefer-offline --no-audit --no-fund
            if ($LASTEXITCODE -ne 0) { throw "contract-gen npm ci failed (exit $LASTEXITCODE)." }
        }
    }
    finally { Pop-Location }
    Write-Host "Populated npm offline cache at $npmCacheDir"
}

# 3) Write cache manifest + SHA256SUMS
$manifest = [ordered]@{
    schemaVersion      = 1
    createdAt          = (Get-Date).ToString('o')
    runtimeIdentifiers = $RuntimeIdentifiers
    nugetFeedPackages  = @(Get-ChildItem -Path $nugetFeedDir -Filter '*.nupkg' -File).Count
    includesNpmCache   = (-not $SkipNpm)
}
Set-Content -Path (Join-Path $fullOut 'cache-manifest.json') -Value ($manifest | ConvertTo-Json -Depth 4) -Encoding UTF8

& dotnet run --project (Join-Path $root 'backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj') -c Release --no-restore -- write-sha256 $fullOut
if ($LASTEXITCODE -ne 0) { throw "Failed to write cache SHA256SUMS." }

Write-Host "Offline dependency cache ready: $fullOut" -ForegroundColor Green
