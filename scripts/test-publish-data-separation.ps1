# R08 regression guard: production data separated from the version package.
# Runs the same migrate + transactional-swap logic as publish-runtime.ps1 against fake package
# layouts (no dotnet/npm build), asserting two consecutive publishes never lose data.
# ASCII-only (PS 5.1 crashes on BOM-less UTF-8 with non-ASCII).
$ErrorActionPreference = 'Stop'
# F07: use the REAL migration logic shipped by publish-runtime.ps1 (staged + verified + atomic
# swap) instead of a duplicated simplified copy.
. (Join-Path $PSScriptRoot 'lib/DataMigration.ps1')
$failures = 0
function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) {
        Write-Host "FAIL: $Message" -ForegroundColor Red
        $script:failures++
    }
    else {
        Write-Host "ok: $Message" -ForegroundColor Green
    }
}

$work = Join-Path ([System.IO.Path]::GetTempPath()) "vs-publish-test-$(Get-Date -Format yyyyMMddHHmmssfff)"
New-Item $work -ItemType Directory -Force | Out-Null
$fullOutput = Join-Path $work 'runtime-publish'
$fullDataRoot = Join-Path $work 'runtime-data'
$previous = "$fullOutput.previous"
New-Item $fullDataRoot -ItemType Directory -Force | Out-Null

function New-FakePackage([string]$path, [string]$marker) {
    New-Item $path -ItemType Directory -Force | Out-Null
    Set-Content -Path (Join-Path $path 'VisionStudio.Api.dll') -Value "fake-dll-$marker"
}

function Invoke-PublishSwap([bool]$forceSwapFailure = $false) {
    $staging = "$fullOutput.staging-$([System.Guid]::NewGuid().ToString('N'))"
    New-FakePackage $staging 'new'
    # F07: real migration logic (staging + verification + completion marker + atomic move).
    $migrated = Invoke-LegacyDataMigration -SourceDataRoot (Join-Path $fullOutput 'data') -TargetDataRoot $fullDataRoot
    $swapped = $false
    if (Test-Path $previous) { Remove-Item $previous -Recurse -Force }
    try {
        if (Test-Path $fullOutput) { Rename-Item $fullOutput $previous; $swapped = $true }
        if ($forceSwapFailure) { throw 'simulated swap failure' }
        Move-Item $staging $fullOutput
    }
    catch {
        if ($swapped -and (Test-Path $previous) -and -not (Test-Path $fullOutput)) { Rename-Item $previous $fullOutput }
        if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
        throw
    }
    return $migrated
}

try {
    # 1) First publish of an old-style package that kept data inside the package.
    New-FakePackage $fullOutput 'v1'
    $legacyData = Join-Path $fullOutput 'data'
    New-Item $legacyData -ItemType Directory -Force | Out-Null
    Set-Content -Path (Join-Path $legacyData 'recipes.json') -Value '["recipe-A"]'
    New-Item (Join-Path $legacyData 'media') -ItemType Directory -Force | Out-Null
    Set-Content -Path (Join-Path $legacyData 'media/part1.jpg') -Value 'img'

    $migrated1 = Invoke-PublishSwap
    Assert-True ($migrated1 -eq 'Migrated') "first publish migrates in-package data to the external root"
    Assert-True (Test-Path (Join-Path $fullDataRoot 'recipes.json')) "recipe data survives outside the package"
    Assert-True (Test-Path (Join-Path $fullDataRoot 'media/part1.jpg')) "media data survives outside the package"
    Assert-True (Test-Path (Join-Path $fullDataRoot '.legacy-migration.json')) "migration completion marker written"

    # 2) Second publish (the upgrade): data root already has data, must NOT be overwritten,
    #    and the new package must not reset it.
    $migrated2 = Invoke-PublishSwap
    Assert-True ($migrated2 -ne 'Migrated') "second publish does not re-migrate over existing data"
    $recipe = Get-Content (Join-Path $fullDataRoot 'recipes.json') -Raw
    Assert-True ($recipe -match 'recipe-A') "data persists across a second publish (upgrade) - R08 core"

    # 3) Failed swap must roll back to the previous package instead of losing it.
    $before = Get-Content (Join-Path $fullOutput 'VisionStudio.Api.dll') -Raw
    $threw = $false
    try { Invoke-PublishSwap -forceSwapFailure $true } catch { $threw = $true }
    Assert-True $threw "swap failure surfaces an error"
    Assert-True (Test-Path (Join-Path $fullOutput 'VisionStudio.Api.dll')) "package directory exists after failed swap (rolled back)"
    $after = Get-Content (Join-Path $fullOutput 'VisionStudio.Api.dll') -Raw
    Assert-True ($before -eq $after) "failed swap restored the previous package (no data loss window)"
    Assert-True (Test-Path (Join-Path $fullDataRoot 'recipes.json')) "data root untouched by a failed swap"

    # 4) Q03 (2026-10-13 review): the data root must never overlap a package lifecycle path.
    #    The swap ends with Remove-Item previous -Recurse -Force, so -DataRoot pointing at
    #    <output>.previous would delete the production database and its upgrade checkpoints.
    . (Join-Path $PSScriptRoot 'lib/PublishPaths.ps1')
    $q03Output = Join-Path $work 'q03-runtime-publish'
    $q03Staging = "$q03Output.staging-test"
    $q03Previous = "$q03Output.previous"
    $q03SafeData = Join-Path $work 'safe-data'
    Assert-True (Test-PublishPathsSeparated -Output $q03Output -Staging $q03Staging -Previous $q03Previous -DataRoot $q03SafeData) "sibling data root passes the Q03 pre-flight"
    Assert-True (-not (Test-PublishPathsSeparated -Output $q03Output -Staging $q03Staging -Previous $q03Previous -DataRoot $q03Previous)) "data root equal to the previous package path is rejected"
    Assert-True (-not (Test-PublishPathsSeparated -Output $q03Output -Staging $q03Staging -Previous $q03Previous -DataRoot (Join-Path $q03Previous 'upgrade-checkpoints'))) "data root inside the previous package path is rejected"
    Assert-True (-not (Test-PublishPathsSeparated -Output $q03Output -Staging $q03Staging -Previous $q03Previous -DataRoot $work)) "data root containing the package is rejected"
    Assert-True (-not (Test-PublishPathsSeparated -Output $q03Output -Staging $q03Staging -Previous $q03Previous -DataRoot (Join-Path $q03Output 'data'))) "data root inside the package is still rejected"
    # Reparse points (Windows junctions, POSIX symlinks) must resolve before overlap checks.
    $runningOnWindows = [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(
        [System.Runtime.InteropServices.OSPlatform]::Windows)
    function New-PathAlias([string]$alias, [string]$target) {
        if ($runningOnWindows) {
            New-Item $alias -ItemType Junction -Target $target | Out-Null
        }
        else {
            New-Item $alias -ItemType SymbolicLink -Target $target | Out-Null
        }
    }

    New-Item $q03Output -ItemType Directory -Force | Out-Null
    New-Item $q03Previous -ItemType Directory -Force | Out-Null
    New-Item $q03SafeData -ItemType Directory -Force | Out-Null
    $previousAlias = Join-Path $work 'data-alias-previous'
    $currentAlias = Join-Path $work 'data-alias-current'
    $safeAlias = Join-Path $work 'data-alias-safe'
    New-PathAlias $previousAlias $q03Previous
    New-PathAlias $currentAlias $q03Output
    New-PathAlias $safeAlias $q03SafeData
    Assert-True (-not (Test-PublishPathsSeparated -Output $q03Output -Staging $q03Staging -Previous $q03Previous -DataRoot $previousAlias)) "alias to the previous package path is rejected"
    Assert-True (-not (Test-PublishPathsSeparated -Output $q03Output -Staging $q03Staging -Previous $q03Previous -DataRoot $currentAlias)) "alias to the current package path is rejected"
    Assert-True (Test-PublishPathsSeparated -Output $q03Output -Staging $q03Staging -Previous $q03Previous -DataRoot $safeAlias) "alias to a separate external data root passes"
    if (-not $runningOnWindows) {
        Assert-True (-not (Test-PathOverlaps (Join-Path $work 'CaseRoot') (Join-Path $work 'caseroot'))) "Linux path comparison remains case-sensitive"
    }

    $guardOutput = Join-Path $work 'q03-guard-output'
    $guardStaging = "$guardOutput.staging-test"
    $guardPrevious = "$guardOutput.previous"
    $guardData = Join-Path $work 'q03-guard-data'
    Assert-True (Test-PublishPathsSeparated -Output $guardOutput -Staging $guardStaging -Previous $guardPrevious -DataRoot $guardData) "guard passes a new non-overlapping layout"
    Assert-True (-not (Test-Path $guardOutput) -and -not (Test-Path $guardStaging) -and -not (Test-Path $guardPrevious) -and -not (Test-Path $guardData)) "the Q03 guard itself creates nothing"
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures -gt 0) {
    Write-Host "PUBLISH DATA SEPARATION: $failures failure(s)" -ForegroundColor Red
    exit 1
}
Write-Host "PUBLISH DATA SEPARATION PASSED" -ForegroundColor Green
