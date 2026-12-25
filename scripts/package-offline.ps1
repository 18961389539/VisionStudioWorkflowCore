<#
.SYNOPSIS
    Build a signed, SBOM-backed offline installer & upgrade package for VisionStudio.
.DESCRIPTION
    Supports air-gapped builds via -OfflineCache, generates CycloneDX 1.5 SBOM, SHA256SUMS,
    X.509 RSA/ECDSA release signature, Windows offline installer (.zip) or Linux (.tar.gz + .deb).
#>
param(
    [ValidateSet('win-x64', 'linux-x64')]
    [string]$Runtime = 'win-x64',
    [string]$OutputDir = '',
    [string]$OfflineCache = '',
    [string]$SigningPfx = '',
    [string]$SigningPassword = '',
    [ValidateSet('RSA-SHA256', 'ECDSA-SHA256')]
    [string]$SignatureAlgorithm = 'RSA-SHA256',
    [switch]$GenerateTestCert,
    [switch]$FrameworkDependent,
    [switch]$SkipInstall,
    [switch]$SkipFrontendBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$selfContained = -not $FrameworkDependent.IsPresent

if (-not $OutputDir) { $OutputDir = Join-Path $root 'artifacts/offline-packages' }
$fullOutRoot = [System.IO.Path]::GetFullPath($OutputDir)
New-Item -ItemType Directory -Force -Path $fullOutRoot | Out-Null

# Read canonical version from root version.json
$versionJsonPath = Join-Path $root 'version.json'
if (-not (Test-Path -LiteralPath $versionJsonPath)) { throw "Missing root version.json at '$versionJsonPath'." }
$version = [string](Get-Content -LiteralPath $versionJsonPath -Raw | ConvertFrom-Json).version
if ([string]::IsNullOrWhiteSpace($version)) { throw "Missing 'version' in '$versionJsonPath'." }
$version = $version.Trim()

$bundleName = "VisionStudio-$version-$Runtime-offline"
$bundleDir = Join-Path $fullOutRoot $bundleName
if (Test-Path $bundleDir) { Remove-Item -LiteralPath $bundleDir -Recurse -Force }
$appDir = Join-Path $bundleDir 'app'
$toolsDir = Join-Path $bundleDir 'tools'
New-Item -ItemType Directory -Force -Path $appDir, $toolsDir | Out-Null

Write-Host "== Packaging VisionStudio Offline Bundle ($bundleName) =="

# 1) Restore backend (offline if -OfflineCache supplied) + catalog check
$restoreArgs = @('restore', (Join-Path $root 'backend/VisionStudio.slnx'))
$apiRestoreArgs = @('restore', (Join-Path $root 'backend/src/VisionStudio.Api/VisionStudio.Api.csproj'), '-r', $Runtime)
$toolRestoreArgs = @('restore', (Join-Path $root 'backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj'), '-r', $Runtime)
$snapRestoreArgs = @('restore', (Join-Path $root 'backend/src/VisionStudio.SqliteSnapshot/VisionStudio.SqliteSnapshot.csproj'), '-r', $Runtime)
if (-not [string]::IsNullOrWhiteSpace($OfflineCache)) {
    $cacheFull = [System.IO.Path]::GetFullPath($OfflineCache)
    $nugetCfg = Join-Path $cacheFull 'nuget.config'
    $nugetFeed = Join-Path $cacheFull 'nuget-feed'
    $nugetPkgs = Join-Path $cacheFull 'nuget-packages'
    $restoreArgs += @('--source', $nugetFeed, '--configfile', $nugetCfg, '--packages', $nugetPkgs)
    $apiRestoreArgs += @('--source', $nugetFeed, '--configfile', $nugetCfg, '--packages', $nugetPkgs)
    $toolRestoreArgs += @('--source', $nugetFeed, '--configfile', $nugetCfg, '--packages', $nugetPkgs)
    $snapRestoreArgs += @('--source', $nugetFeed, '--configfile', $nugetCfg, '--packages', $nugetPkgs)
}

Push-Location (Join-Path $root 'backend')
try {
    & dotnet @restoreArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore (solution) failed." }
    & dotnet @apiRestoreArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore (Api/$Runtime) failed." }
    & dotnet @toolRestoreArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore (OfflineTool/$Runtime) failed." }
    & dotnet @snapRestoreArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore (SqliteSnapshot/$Runtime) failed." }

    & dotnet run --project 'src/VisionStudio.CatalogExporter/VisionStudio.CatalogExporter.csproj' --no-restore -- --check (Join-Path $root 'frontend/src/generated/catalog.generated.json')
    if ($LASTEXITCODE -ne 0) { throw "Catalog staleness check failed." }
}
finally { Pop-Location }

# 2) Build frontend and copy to Api/wwwroot
if (-not $SkipFrontendBuild) {
    Push-Location (Join-Path $root 'frontend')
    try {
        if (-not $SkipInstall) {
            if (-not [string]::IsNullOrWhiteSpace($OfflineCache)) {
                $npmCache = Join-Path ([System.IO.Path]::GetFullPath($OfflineCache)) 'npm-cache'
                npm ci --offline --cache $npmCache --no-audit --no-fund
            } else {
                npm ci --no-audit --no-fund
            }
            if ($LASTEXITCODE -ne 0) { throw "npm ci failed." }
        }
        npm run build
        if ($LASTEXITCODE -ne 0) { throw "npm run build failed." }
    }
    finally { Pop-Location }
} elseif (-not (Test-Path (Join-Path $root 'frontend/dist/index.html'))) {
    throw "-SkipFrontendBuild requires prebuilt frontend/dist/index.html."
}

$wwwroot = Join-Path $root 'backend/src/VisionStudio.Api/wwwroot'
if (Test-Path $wwwroot) { Remove-Item -LiteralPath $wwwroot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $wwwroot | Out-Null
Copy-Item -Path (Join-Path $root 'frontend/dist/*') -Destination $wwwroot -Recurse -Force

# 3) Publish API + OfflineTool + SqliteSnapshot
$scFlag = if ($selfContained) { 'true' } else { 'false' }
& dotnet publish (Join-Path $root 'backend/src/VisionStudio.Api/VisionStudio.Api.csproj') `
    -c Release -r $Runtime --self-contained $scFlag --no-restore -o $appDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish Api failed." }

& dotnet publish (Join-Path $root 'backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj') `
    -c Release -r $Runtime --self-contained $scFlag --no-restore -o $toolsDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish OfflineTool failed." }

$snapOut = Join-Path $toolsDir 'sqlite-snapshot'
New-Item -ItemType Directory -Force -Path $snapOut | Out-Null
& dotnet publish (Join-Path $root 'backend/src/VisionStudio.SqliteSnapshot/VisionStudio.SqliteSnapshot.csproj') `
    -c Release -r $Runtime --self-contained $scFlag --no-restore -o $snapOut
if ($LASTEXITCODE -ne 0) { throw "dotnet publish SqliteSnapshot failed." }

# 4) Write build-info.json & release manifest.json
$apiDll = Join-Path $appDir 'VisionStudio.Api.dll'
$apiHash = (Get-FileHash -LiteralPath $apiDll -Algorithm SHA256).Hash.ToLowerInvariant()
$commit = ''
$branch = ''
try {
    $commit = (& git -C $root rev-parse HEAD 2>$null | Out-String).Trim()
    $branch = (& git -C $root rev-parse --abbrev-ref HEAD 2>$null | Out-String).Trim()
} catch { }

$buildInfo = [ordered]@{
    version      = $version
    targetRid    = $Runtime
    selfContained = $selfContained
    commit       = $commit
    branch       = $branch
    builtAt      = (Get-Date).ToString('o')
    apiDllSha256 = $apiHash
}
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText((Join-Path $appDir 'build-info.json'), ($buildInfo | ConvertTo-Json -Depth 4), $utf8NoBom)

$requiredAssets = @('VisionStudio.Api.dll', 'appsettings.json', 'wwwroot/index.html', 'VisionStudio.Plugin.Worker.dll', 'VisionStudio.Script.Worker.dll', 'build-info.json')
$releaseManifest = [ordered]@{
    schemaVersion  = 1
    product        = 'VisionStudio.WorkflowCore'
    version        = $version
    targetRid      = $Runtime
    selfContained  = $selfContained
    builtAt        = (Get-Date).ToString('o')
    commit         = $commit
    branch         = $branch
    apiDllSha256   = $apiHash
    sbomFile       = 'sbom.cdx.json'
    checksumFile   = 'SHA256SUMS'
    signatureFile  = 'signature.json'
    requiredAssets = $requiredAssets
}
[System.IO.File]::WriteAllText((Join-Path $bundleDir 'manifest.json'), ($releaseManifest | ConvertTo-Json -Depth 4), $utf8NoBom)

# 5) Copy OS deploy scripts & templates
if ($Runtime -eq 'win-x64') {
    Copy-Item -Path (Join-Path $root 'deploy/windows/*') -Destination $bundleDir -Force
    foreach ($helper in @('install-windows-service.ps1', 'uninstall-windows-service.ps1', 'configure-crash-dumps.ps1', 'pre-upgrade-check.ps1')) {
        Copy-Item -Path (Join-Path $root "scripts/$helper") -Destination (Join-Path $toolsDir $helper) -Force
    }
} else {
    Copy-Item -Path (Join-Path $root 'deploy/linux/*.sh') -Destination $bundleDir -Force
    $systemdOut = Join-Path $bundleDir 'systemd'
    New-Item -ItemType Directory -Force -Path $systemdOut | Out-Null
    Copy-Item -Path (Join-Path $root 'deploy/systemd/*') -Destination $systemdOut -Force
}

# 6) Invoke OfflineTool (native if host matches, else local build) for SBOM, SHA256SUMS, and signing
$hostToolDll = Join-Path $root 'backend/src/VisionStudio.OfflineTool/bin/Release/net10.0/VisionStudio.OfflineTool.dll'
if (-not (Test-Path $hostToolDll)) {
    & dotnet build (Join-Path $root 'backend/src/VisionStudio.OfflineTool/VisionStudio.OfflineTool.csproj') -c Release --no-restore --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Host OfflineTool build failed." }
}

& dotnet $hostToolDll generate-sbom $appDir (Join-Path $bundleDir 'sbom.cdx.json') --npm-lock (Join-Path $root 'frontend/package-lock.json') --version $version
if ($LASTEXITCODE -ne 0) { throw "SBOM generation failed." }

& dotnet $hostToolDll write-sha256 $bundleDir
if ($LASTEXITCODE -ne 0) { throw "SHA256SUMS generation failed." }

if ($GenerateTestCert -and [string]::IsNullOrWhiteSpace($SigningPfx)) {
    $SigningPfx = Join-Path $fullOutRoot 'test-release-signing.pfx'
    if ([string]::IsNullOrWhiteSpace($SigningPassword)) { $SigningPassword = 'VisionStudioTestSigning!' }
    $algShort = if ($SignatureAlgorithm -like 'ECDSA*') { 'ECDSA' } else { 'RSA' }
    $thumb = (& dotnet $hostToolDll create-test-cert $SigningPfx $SigningPassword --alg $algShort | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw "Test certificate generation failed." }
    Write-Host "Generated test signing certificate (thumbprint=$thumb): $SigningPfx" -ForegroundColor Yellow
}

if (-not [string]::IsNullOrWhiteSpace($SigningPfx)) {
    & dotnet $hostToolDll sign $bundleDir $SigningPfx $SigningPassword --alg $SignatureAlgorithm
    if ($LASTEXITCODE -ne 0) { throw "Package signing failed." }
    & dotnet $hostToolDll verify-signature $bundleDir
    if ($LASTEXITCODE -ne 0) { throw "Post-sign verification failed." }
} else {
    & dotnet $hostToolDll verify-sha256 $bundleDir
    if ($LASTEXITCODE -ne 0) { throw "SHA256SUMS verification failed." }
    Write-Host "WARNING: Package was NOT cryptographically signed (pass -SigningPfx or -GenerateTestCert)." -ForegroundColor Yellow
}

# 7) Produce archive (.zip for win-x64, .tar.gz + .deb for linux-x64)
if ($Runtime -eq 'win-x64') {
    $zipPath = Join-Path $fullOutRoot "$bundleName.zip"
    if (Test-Path $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $bundleDir '*') -DestinationPath $zipPath -CompressionLevel Optimal
    $zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText("$zipPath.sha256", "$zipHash  $bundleName.zip`n", $utf8NoBom)
    Write-Host "Windows offline installer archive: $zipPath" -ForegroundColor Green
} else {
    $tarPath = Join-Path $fullOutRoot "$bundleName.tar.gz"
    if (Test-Path $tarPath) { Remove-Item -LiteralPath $tarPath -Force }
    & tar -czf $tarPath -C $fullOutRoot $bundleName
    if ($LASTEXITCODE -ne 0) { throw "tar failed." }
    $tarHash = (Get-FileHash -LiteralPath $tarPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText("$tarPath.sha256", "$tarHash  $bundleName.tar.gz`n", $utf8NoBom)

    # Also build .deb via scripts/build-deb.py
    $debStage = Join-Path $fullOutRoot "$bundleName.deb-stage"
    if (Test-Path $debStage) { Remove-Item -LiteralPath $debStage -Recurse -Force }
    $optTarget = Join-Path $debStage 'opt/visionstudio'
    $sysTarget = Join-Path $debStage 'lib/systemd/system'
    $etcTarget = Join-Path $debStage 'etc/visionstudio'
    $debMeta = Join-Path $debStage 'DEBIAN'
    New-Item -ItemType Directory -Force -Path $optTarget, $sysTarget, $etcTarget, $debMeta | Out-Null
    Copy-Item -Path (Join-Path $bundleDir '*') -Destination $optTarget -Recurse -Force
    Copy-Item -Path (Join-Path $root 'deploy/systemd/visionstudio-api.service') -Destination $sysTarget -Force
    Copy-Item -Path (Join-Path $root 'deploy/systemd/visionstudio-api.env.example') -Destination (Join-Path $etcTarget 'visionstudio.env') -Force
    $ctl = (Get-Content (Join-Path $root 'deploy/linux/debian/control.in') -Raw).Replace('__VERSION__', $version).Replace('__ARCH__', 'amd64')
    [System.IO.File]::WriteAllText((Join-Path $debMeta 'control'), $ctl, $utf8NoBom)
    [System.IO.File]::WriteAllText((Join-Path $debMeta 'conffiles'), "/etc/visionstudio/visionstudio.env`n", $utf8NoBom)
    foreach ($hook in @('postinst', 'prerm', 'postrm')) {
        Copy-Item -Path (Join-Path $root "deploy/linux/debian/$hook") -Destination (Join-Path $debMeta $hook) -Force
    }
    $debPath = Join-Path $fullOutRoot "visionstudio-workflowcore_${version}_amd64.deb"
    . (Join-Path $PSScriptRoot 'lib/QualityGateHelpers.ps1')
    $py = Resolve-PythonCommand
    if ($py) {
        & $py (Join-Path $root 'scripts/build-deb.py') $debStage $debPath
        if ($LASTEXITCODE -ne 0) { throw "build-deb.py failed." }
        $debHash = (Get-FileHash -LiteralPath $debPath -Algorithm SHA256).Hash.ToLowerInvariant()
        [System.IO.File]::WriteAllText("$debPath.sha256", "$debHash  $(Split-Path -Leaf $debPath)`n", $utf8NoBom)
        Write-Host "Linux .deb package: $debPath" -ForegroundColor Green
    }
    Remove-Item -LiteralPath $debStage -Recurse -Force -ErrorAction SilentlyContinue
}
