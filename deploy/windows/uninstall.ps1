<#
.SYNOPSIS
    One-click VisionStudio Windows Uninstaller (preserves config and data by default).
#>
param(
    [string]$InstallDir = 'C:\Program Files\VisionStudio',
    [string]$DataRoot = 'C:\ProgramData\VisionStudio\data',
    [string]$ServiceName = 'VisionStudioApi',
    [switch]$NoService,
    [switch]$RemovePrevious,
    [switch]$RemoveCrashDumps,
    [switch]$PurgeData,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$fullInstall = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$fullData = [System.IO.Path]::GetFullPath($DataRoot).TrimEnd('\')

Write-Host "== VisionStudio Windows Uninstaller =="
Write-Host "  InstallDir : $fullInstall"
Write-Host "  DataRoot   : $fullData"

# 1) Gracefully stop and delete Windows service (skip elevation-required script when absent or -NoService)
if (-not $NoService) {
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($svc) {
        $uninstallSvc = Join-Path $fullInstall 'tools\uninstall-windows-service.ps1'
        if (Test-Path $uninstallSvc) {
            & $uninstallSvc -ServiceName $ServiceName
            if ($LASTEXITCODE -ne 0) { throw "Service uninstall failed (exit $LASTEXITCODE)." }
        } else {
            if ($svc.Status -ne 'Stopped') {
                Stop-Service -Name $ServiceName
                (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(120))
            }
            & sc.exe delete $ServiceName | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed (exit $LASTEXITCODE)." }
        }
    } else {
        Write-Host "Service '$ServiceName' is not installed; skipping service removal."
    }
}

# 2) Optionally remove WER crash dump key
if ($RemoveCrashDumps) {
    $dumpScript = Join-Path $fullInstall 'tools\configure-crash-dumps.ps1'
    if (Test-Path $dumpScript) {
        & $dumpScript -ProcessName 'VisionStudio.Api' -Remove
    } else {
        $regKey = 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\VisionStudio.Api'
        if (Test-Path $regKey) { Remove-Item -Path $regKey -Recurse -Force }
    }
}

# 3) Remove application binaries
if (Test-Path $fullInstall) {
    Remove-Item -LiteralPath $fullInstall -Recurse -Force
    Write-Host "Removed application directory: $fullInstall"
}
$prevDir = "$fullInstall.previous"
if ($RemovePrevious -and (Test-Path $prevDir)) {
    Remove-Item -LiteralPath $prevDir -Recurse -Force
    Write-Host "Removed previous rollback directory: $prevDir"
}

# 4) Preserve or purge data root
if ($PurgeData) {
    if (-not $Force) {
        $reply = Read-Host "Type 'DELETE' to permanently delete DataRoot '$fullData'"
        if ($reply -ne 'DELETE') {
            Write-Host "DataRoot purge cancelled; data preserved at '$fullData'." -ForegroundColor Yellow
            exit 0
        }
    }
    if (Test-Path $fullData) {
        Remove-Item -LiteralPath $fullData -Recurse -Force
        Write-Host "Purged DataRoot: $fullData" -ForegroundColor Yellow
    }
} else {
    Write-Host "Preserved DataRoot (config, database, recipes, backups): $fullData" -ForegroundColor Green
}

Write-Host "VisionStudio uninstall completed." -ForegroundColor Green
