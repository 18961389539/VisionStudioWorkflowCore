<#
.SYNOPSIS
    VisionStudio Windows Offline Upgrader with Pre-check, Independent Backup, Healthcheck, and Auto-Rollback.
#>
param(
    [string]$InstallDir = 'C:\Program Files\VisionStudio',
    [string]$DataRoot = 'C:\ProgramData\VisionStudio\data',
    [string]$ServiceName = 'VisionStudioApi',
    [string]$Url = 'http://127.0.0.1:5080',
    [string]$ServiceToken = '',
    [string]$TrustedThumbprint = '',
    [switch]$AllowUnsigned,
    [switch]$RequireAssemblyAllowlist,
    [switch]$IncludeMedia,
    [switch]$IncludeArtifacts,
    [switch]$NoService,
    [string]$StopCommand = '',
    [string]$StartCommand = '',
    [int]$MinFreeMb = 512,
    [int]$HealthTimeoutSec = 90
)

$ErrorActionPreference = 'Stop'
$bundleRoot = $PSScriptRoot
$toolsSource = Join-Path $bundleRoot 'tools'
$fullInstall = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$fullData = [System.IO.Path]::GetFullPath($DataRoot).TrimEnd('\')

$effectiveStop = $StopCommand
$effectiveStart = $StartCommand
if (-not $NoService) {
    if ([string]::IsNullOrWhiteSpace($effectiveStop)) {
        $stopScript = "`$s = Get-Service -Name '$ServiceName' -ErrorAction SilentlyContinue; if (`$s -and `$s.Status -ne 'Stopped') { Stop-Service -Name '$ServiceName'; `$s.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(120)) }"
        $stopEncoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($stopScript))
        $effectiveStop = "powershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand $stopEncoded"
    }
    if ([string]::IsNullOrWhiteSpace($effectiveStart)) {
        $startScript = "Start-Service -Name '$ServiceName'; (Get-Service -Name '$ServiceName').WaitForStatus('Running', [TimeSpan]::FromSeconds(60))"
        $startEncoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($startScript))
        $effectiveStart = "powershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand $startEncoded"
    }
}

$toolArgs = @(
    'upgrade',
    '--bundle-dir', $bundleRoot,
    '--install-dir', $fullInstall,
    '--data-root', $fullData,
    '--min-free-mb', "$MinFreeMb",
    '--timeout', "$HealthTimeoutSec"
)
if (-not [string]::IsNullOrWhiteSpace($Url)) { $toolArgs += @('--base-url', $Url) }
if (-not [string]::IsNullOrWhiteSpace($ServiceToken)) { $toolArgs += @('--service-token', $ServiceToken) }
if (-not [string]::IsNullOrWhiteSpace($TrustedThumbprint)) { $toolArgs += @('--trusted-thumbprint', $TrustedThumbprint) }
if ($AllowUnsigned) { $toolArgs += '--allow-unsigned' }
if ($RequireAssemblyAllowlist) { $toolArgs += '--require-allowlist' }
if ($IncludeMedia) { $toolArgs += '--include-media' }
if ($IncludeArtifacts) { $toolArgs += '--include-artifacts' }
if (-not [string]::IsNullOrWhiteSpace($effectiveStop)) { $toolArgs += @('--stop-cmd', $effectiveStop) }
if (-not [string]::IsNullOrWhiteSpace($effectiveStart)) { $toolArgs += @('--start-cmd', $effectiveStart) }

$exe = Join-Path $toolsSource 'VisionStudio.OfflineTool.exe'
$dll = Join-Path $toolsSource 'VisionStudio.OfflineTool.dll'
if (Test-Path $exe) {
    & $exe @toolArgs
} elseif (Test-Path $dll) {
    & dotnet $dll @toolArgs
} else {
    throw "VisionStudio.OfflineTool not found under '$toolsSource'."
}

if ($LASTEXITCODE -ne 0) {
    Write-Host "Upgrade did not succeed (exit $LASTEXITCODE). Check '$fullData\upgrade-reports' for automatic rollback details." -ForegroundColor Red
    exit $LASTEXITCODE
}

Write-Host "VisionStudio offline upgrade completed and verified healthy." -ForegroundColor Green
