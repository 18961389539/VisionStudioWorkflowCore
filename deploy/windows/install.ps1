<#
.SYNOPSIS
    VisionStudio Windows Offline Installer.
.DESCRIPTION
    Verifies package SHA-256 checksums, release signature, and SBOM, installs the runtime
    to -InstallDir, provisions external -DataRoot, registers the Windows service, and runs
    post-install health verification.
#>
param(
    [string]$InstallDir = 'C:\Program Files\VisionStudio',
    [string]$DataRoot = 'C:\ProgramData\VisionStudio\data',
    [string]$ServiceName = 'VisionStudioApi',
    [string]$Url = 'http://127.0.0.1:5080',
    [string]$TrustedThumbprint = '',
    [switch]$AllowUnsigned,
    [switch]$AllowInsecureUrl,
    [switch]$NoService,
    [switch]$NoStart,
    [int]$HealthTimeoutSec = 90
)

$ErrorActionPreference = 'Stop'
$bundleRoot = $PSScriptRoot
$appSource = Join-Path $bundleRoot 'app'
$toolsSource = Join-Path $bundleRoot 'tools'

function Invoke-OfflineTool([string[]]$ToolArgs) {
    $exe = Join-Path $toolsSource 'VisionStudio.OfflineTool.exe'
    $dll = Join-Path $toolsSource 'VisionStudio.OfflineTool.dll'
    if (Test-Path $exe) {
        & $exe @ToolArgs
    } elseif (Test-Path $dll) {
        & dotnet $dll @ToolArgs
    } else {
        throw "VisionStudio.OfflineTool not found under '$toolsSource'."
    }
    if ($LASTEXITCODE -ne 0) {
        throw "VisionStudio.OfflineTool failed (exit $LASTEXITCODE) for: $($ToolArgs -join ' ')"
    }
}

$fullInstall = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$fullData = [System.IO.Path]::GetFullPath($DataRoot).TrimEnd('\')

Write-Host "== VisionStudio Offline Installer =="
Write-Host "  Bundle     : $bundleRoot"
Write-Host "  InstallDir : $fullInstall"
Write-Host "  DataRoot   : $fullData"

# 1) Verify bundle SHA-256 checksums, signature, and SBOM
$sigArgs = @('verify-signature', $bundleRoot)
if (-not [string]::IsNullOrWhiteSpace($TrustedThumbprint)) { $sigArgs += @('--trusted-thumbprint', $TrustedThumbprint) }
if ($AllowUnsigned) { $sigArgs += '--allow-unsigned' }
Invoke-OfflineTool $sigArgs
Invoke-OfflineTool @('verify-sbom', (Join-Path $bundleRoot 'sbom.cdx.json'))

# 2) Guard against overwriting an existing installation (must use upgrade.ps1) and path overlap
if (Test-Path (Join-Path $fullInstall 'VisionStudio.Api.dll')) {
    throw "Existing installation detected at '$fullInstall'. Run upgrade.ps1 instead of install.ps1."
}
if ($fullData -eq $fullInstall -or $fullData.StartsWith($fullInstall + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "DataRoot '$fullData' must live outside InstallDir '$fullInstall'."
}

# 3) Copy application and tools
New-Item -ItemType Directory -Force -Path $fullInstall | Out-Null
New-Item -ItemType Directory -Force -Path $fullData | Out-Null
Copy-Item -Path (Join-Path $appSource '*') -Destination $fullInstall -Recurse -Force
$installTools = Join-Path $fullInstall 'tools'
New-Item -ItemType Directory -Force -Path $installTools | Out-Null
Copy-Item -Path (Join-Path $toolsSource '*') -Destination $installTools -Recurse -Force
foreach ($meta in @('manifest.json', 'sbom.cdx.json', 'SHA256SUMS', 'signature.json', 'publisher.cer')) {
    $srcMeta = Join-Path $bundleRoot $meta
    if (Test-Path $srcMeta) { Copy-Item -Path $srcMeta -Destination (Join-Path $fullInstall $meta) -Force }
}

# 4) Register Windows service & crash dumps
if (-not $NoService) {
    $svcScript = Join-Path $installTools 'install-windows-service.ps1'
    if (-not (Test-Path $svcScript)) { throw "Missing service installer script: $svcScript" }
    $svcParams = @{
        ServiceName = $ServiceName
        PublishDir  = $fullInstall
        DataRoot    = $fullData
        Url         = $Url
    }
    if ($AllowInsecureUrl) { $svcParams['AllowInsecureUrl'] = $true }
    if ($NoStart) { $svcParams['NoStart'] = $true }
    & $svcScript @svcParams
    if ($LASTEXITCODE -ne 0) { throw "install-windows-service.ps1 failed (exit $LASTEXITCODE)." }

    $dumpScript = Join-Path $installTools 'configure-crash-dumps.ps1'
    if (Test-Path $dumpScript) {
        & $dumpScript -ProcessName 'VisionStudio.Api' -DumpFolder (Join-Path $fullData 'crash-dumps')
    }

    if (-not $NoStart) {
        Invoke-OfflineTool @('healthcheck', '--base-url', $Url, '--timeout', "$HealthTimeoutSec", '--log-dir', (Join-Path $fullData 'logs'))
    }
}

Write-Host "VisionStudio offline installation completed successfully." -ForegroundColor Green
