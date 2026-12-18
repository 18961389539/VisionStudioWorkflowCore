<#
.SYNOPSIS
    Run VisionStudio pre-upgrade node compatibility check and export the 5 pre-upgrade reports.
.DESCRIPTION
    Calls POST /api/upgrade/preflight on a running VisionStudio host (with optional service token or
    login credentials) to generate:
      1. Recipe Compatibility Report
      2. Node Migration Report (with before/after config snapshots & blocking reasons)
      3. Config Diff Report
      4. Rollback Point (via StorageBackupService + 6-category field data protection ledger)
      5. Site Verification Checklist
#>
param(
    [string]$BaseUrl = 'http://127.0.0.1:5080',
    [string]$ServiceToken = '',
    [string]$OutputDir = '',
    [switch]$DryRun,
    [switch]$IncludeArtifacts
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http

$handler = New-Object System.Net.Http.HttpClientHandler
$handler.UseProxy = $false
$client = New-Object System.Net.Http.HttpClient($handler)
$client.Timeout = [TimeSpan]::FromMinutes(10)

try {
    $payload = @{
        createRollbackPoint = (-not $DryRun.IsPresent)
        includeArtifactsInRollback = $IncludeArtifacts.IsPresent
        persistBundle = $true
    } | ConvertTo-Json -Compress

    $request = New-Object System.Net.Http.HttpRequestMessage(
        [System.Net.Http.HttpMethod]::Post,
        "$($BaseUrl.TrimEnd('/'))/api/upgrade/preflight")
    $request.Content = New-Object System.Net.Http.StringContent($payload, [System.Text.Encoding]::UTF8, 'application/json')
    if (-not [string]::IsNullOrWhiteSpace($ServiceToken)) {
        $request.Headers.Authorization = New-Object System.Net.Http.Headers.AuthenticationHeaderValue('Bearer', $ServiceToken)
    }

    $response = $client.SendAsync($request).GetAwaiter().GetResult()
    $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if (-not $response.IsSuccessStatusCode) {
        throw "Pre-upgrade check failed (HTTP $([int]$response.StatusCode)): $body"
    }

    $bundle = $body | ConvertFrom-Json
    Write-Host "Bundle ID       : $($bundle.bundleId)"
    Write-Host "Runtime Version : $($bundle.targetRuntimeVersion)"
    Write-Host "Catalog Hash    : $($bundle.catalogHash)"
    Write-Host "Scanned Recipes : $($bundle.recipeCompatibility.totalDocumentsScanned) (compatible=$($bundle.recipeCompatibility.compatibleCount), needsMigration=$($bundle.recipeCompatibility.needsMigrationCount), blocked=$($bundle.recipeCompatibility.blockedCount))"
    Write-Host "Config Diffs    : $($bundle.configDiff.totalDiffEntries)"
    Write-Host "Rollback Backup : $($bundle.rollbackPoint.backupId)"
    Write-Host "Host Bundle Dir : $($bundle.bundleDirectory)"

    if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
        New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
        $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
        [System.IO.File]::WriteAllText((Join-Path $OutputDir 'bundle.json'), $body, $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $OutputDir '1-recipe-compatibility-report.json'), ($bundle.recipeCompatibility | ConvertTo-Json -Depth 40), $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $OutputDir '2-node-migration-report.json'), ($bundle.nodeMigration | ConvertTo-Json -Depth 40), $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $OutputDir '3-config-diff-report.json'), ($bundle.configDiff | ConvertTo-Json -Depth 40), $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $OutputDir '4-rollback-point.json'), ($bundle.rollbackPoint | ConvertTo-Json -Depth 40), $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $OutputDir '5-site-verification-checklist.json'), ($bundle.verificationChecklist | ConvertTo-Json -Depth 40), $utf8NoBom)
        Write-Host "Exported 5 reports to: $OutputDir"
    }

    if ($bundle.recipeCompatibility.blockedCount -gt 0) {
        Write-Host "WARNING: $($bundle.recipeCompatibility.blockedCount) recipe(s) have blocking migration issues." -ForegroundColor Yellow
        exit 2
    }
}
finally {
    $client.Dispose()
    $handler.Dispose()
}
