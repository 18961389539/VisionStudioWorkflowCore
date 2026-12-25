<#
.SYNOPSIS
    VisionStudio 质量门禁。

.DESCRIPTION
    按 -Scope 分段运行，本地与 CI 使用相同入口：

      Backend  静态审计 + 度量下限 + 发布/迁移回归 + dotnet test + 告警基线 + 覆盖率
      Frontend npm ci + lint + 单测与覆盖率 + 生产构建 + 产物体积预算
      E2E      Playwright 真浏览器回归
      All（默认，本地用）以上全部

    -SkipInstall：仅用于本地反复跑门禁时复用已有 node_modules。CI 必须保持默认（不加此开关）。
#>
param(
    [ValidateSet('All', 'Backend', 'Frontend', 'E2E')]
    [string]$Scope = 'All',

    [ValidateSet('Local', 'Release')]
    [string]$Mode = $(if ($env:QUALITY_GATE_MODE -in @('Local', 'Release')) { $env:QUALITY_GATE_MODE } elseif ($env:CI -eq 'true' -or $env:GITHUB_ACTIONS -eq 'true') { 'Release' } else { 'Local' }),

    # 跳过 npm ci，复用现有 node_modules（本地迭代用；CI 不要加）。
    [switch]$SkipInstall
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$results = Join-Path $root 'artifacts/test-results'
$backendCoverage = Join-Path $results 'backend-coverage'
$runBackend = $Scope -in @('All', 'Backend')
$runFrontend = $Scope -in @('All', 'Frontend')
$runE2E = $Scope -in @('All', 'E2E')

. (Join-Path $PSScriptRoot 'lib/QualityGateHelpers.ps1')

$minCoverage = if ($env:MIN_LINE_COVERAGE) { $env:MIN_LINE_COVERAGE } else { '84' }
$minBranchCoverage = if ($env:MIN_BRANCH_COVERAGE) { $env:MIN_BRANCH_COVERAGE } else { '62' }

function Assert-LastExitCode([string]$step) {
    Assert-StepExitCode $step
}

function Clear-ChildDirectories([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }

    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        foreach ($child in @(Get-ChildItem -LiteralPath $Path -Directory -ErrorAction SilentlyContinue)) {
            Remove-Item -LiteralPath $child.FullName -Recurse -Force -ErrorAction Continue
        }
    } finally {
        $ErrorActionPreference = $previousPreference
    }

    $remaining = @(Get-ChildItem -LiteralPath $Path -Directory -ErrorAction SilentlyContinue)
    if ($remaining.Count -gt 0) {
        Write-Host "Failed to clear stale coverage directories under: $Path ($($remaining.Count) left)" -ForegroundColor Red
        exit 1
    }
}

$python = $null
if ($runBackend -or $runFrontend) {
    $python = Resolve-PythonCommand
    if ($null -eq $python) {
        Write-Host 'Python interpreter not found (py / python / python3). Backend and Frontend scopes require it for audits and budgets.' -ForegroundColor Red
        exit 1
    }
}

if ($runBackend) {
    New-Item $results -ItemType Directory -Force | Out-Null
    New-Item $backendCoverage -ItemType Directory -Force | Out-Null
    Clear-ChildDirectories $backendCoverage
}

$skippedChecks = New-Object System.Collections.Generic.List[string]

if ($Mode -eq 'Release' -and $SkipInstall) {
    Write-Host '-SkipInstall is not allowed in Release mode.' -ForegroundColor Red
    exit 2
}

Write-Host "== VisionStudio V0.63 Quality Gate (scope=$Scope, mode=$Mode) =="
if (-not $runBackend) {
    Write-Host 'Skipping repository-wide checks (static audit / metric floor / publish regressions): scope is not Backend.'
    $skippedChecks.Add("Repository-wide backend checks: scope is $Scope")
}
if ($runBackend) {
    & node "$root/scripts/sync-version.mjs" --check
    Assert-LastExitCode 'version sync check'

    & $python "$root/scripts/static-audit.py"
    Assert-LastExitCode 'static audit'

    & $python "$root/scripts/sync-route-inventory.py" --check
    Assert-LastExitCode 'route inventory sync check'

    & $python "$root/scripts/sync-node-metadata.py" --check
    Assert-LastExitCode 'node metadata sync check'

    Push-Location $root
    try {
        & $python -m unittest discover -s scripts/tests
        Assert-LastExitCode 'static audit regression tests'
    }
    finally { Pop-Location }

    & $python "$root/scripts/check-metric-floor.py"
    Assert-LastExitCode 'metric floor'

    & $python "$root/scripts/check-size-budget.py"
    Assert-LastExitCode 'size budget'

    & "$root/scripts/test-publish-data-separation.ps1"
    Assert-LastExitCode 'publish data separation'

    & "$root/scripts/test-data-migration.ps1"
    Assert-LastExitCode 'data migration staging'

    # 2026-12-01：回滚路径此前零覆盖。Windows 服务模式下升级不可逆（新版本迁移过的库会被
    # 旧版本拒绝），这条断言把"回滚要用 SqliteSnapshot 检查点恢复"从口头约定变成
    # 机器可验证的动作链（快照 → 新增数据 → 停机 → 恢复 → 重启）。
    & "$root/scripts/test-upgrade-rollback.ps1"
    Assert-LastExitCode 'upgrade rollback drill'

    $bash = Get-Command bash -ErrorAction SilentlyContinue
    if ($bash) {
        & bash "$root/scripts/test-publish-runtime.sh"
        Assert-LastExitCode 'bash publish regression'
    } elseif ($Mode -eq 'Release') {
        Write-Host 'bash is required in Release mode for bash publish regression.' -ForegroundColor Red
        exit 1
    } else {
        Write-Host 'Skipping bash publish regression: bash is unavailable on this host.' -ForegroundColor Yellow
        $skippedChecks.Add('bash publish regression: bash is unavailable')
    }

    Push-Location "$root/backend"
    try {
        dotnet restore VisionStudio.slnx
        Assert-LastExitCode 'dotnet restore'

        dotnet run --project src/VisionStudio.CatalogExporter/VisionStudio.CatalogExporter.csproj --no-restore -- --check (Join-Path $root 'frontend/src/generated/catalog.generated.json')
        Assert-LastExitCode 'generated frontend catalog staleness check'

        dotnet run --project src/VisionStudio.RouteExporter/VisionStudio.RouteExporter.csproj --no-restore -- --check $root
        Assert-LastExitCode 'route inventory and contract artifacts check'

        # TRX（2026-12-18）：跨平台结果差异报告（scripts/compare-test-results.py）按用例对账
        # Windows 与 Linux 的测试结果。不指定 LogFileName，每个测试程序集自动生成唯一文件名，
        # 落在 backend-coverage 目录里随 artifacts/test-results 上传；check-coverage 只认
        # coverage.cobertura.xml，不受影响。
        dotnet test VisionStudio.slnx `
            --configuration Release `
            --no-restore `
            --filter "Category!=Soak" `
            --settings coverage.runsettings `
            --collect:"XPlat Code Coverage" `
            --logger "trx" `
            --results-directory $backendCoverage
        Assert-LastExitCode 'dotnet test'
    }
    finally { Pop-Location }

    & "$root/scripts/check-warning-baseline.ps1"
    Assert-LastExitCode 'warning baseline'

    & $python "$root/scripts/check-coverage.py" $backendCoverage --min-line $minCoverage --min-branch $minBranchCoverage
    Assert-LastExitCode 'coverage gate'

    Invoke-NuGetVulnerabilityGate -SolutionPath "$root/backend/VisionStudio.slnx" -Mode $Mode -SkippedChecks $skippedChecks
}

if ($runFrontend) {
    Push-Location "$root/frontend"
    try {
        if ($SkipInstall) {
            if (-not (Test-Path "$root/frontend/node_modules")) {
                Write-Host '-SkipInstall 需要现有 node_modules，但它不存在。去掉该参数重跑以安装依赖。' -ForegroundColor Red
                exit 1
            }
            Write-Host '[skip] npm ci（复用现有 node_modules；CI 不要加 -SkipInstall）' -ForegroundColor Yellow
            $skippedChecks.Add('npm ci: -SkipInstall specified')
        }
        else {
            npm ci --no-audit --no-fund
            Assert-LastExitCode 'npm ci'
        }

        npm audit --audit-level=high
        Assert-LastExitCode 'npm audit'

        npm run lint
        Assert-LastExitCode 'frontend lint'

        npm run check:theme
        Assert-LastExitCode 'frontend theme tokens'

        npm run check:i18n
        Assert-LastExitCode 'frontend i18n coverage'

        npm run test:coverage
        Assert-LastExitCode 'frontend tests + coverage'

        $coverageArchive = Join-Path $results 'frontend-coverage'
        New-Item $coverageArchive -ItemType Directory -Force | Out-Null
        $coverageTemp = Join-Path ([System.IO.Path]::GetTempPath()) 'visionstudio-frontend-coverage'
        foreach ($reportName in @('coverage-summary.json', 'lcov.info')) {
            $reportPath = Join-Path $coverageTemp $reportName
            if (Test-Path -LiteralPath $reportPath) {
                Copy-Item -LiteralPath $reportPath -Destination (Join-Path $coverageArchive $reportName) -Force
            }
            else {
                Write-Host "Coverage report missing: $reportPath" -ForegroundColor Yellow
            }
        }

        npm run build
        Assert-LastExitCode 'npm run build'

        & $python "$root/scripts/check-bundle-budget.py"
        Assert-LastExitCode 'bundle size budget'
    }
    finally { Pop-Location }
}

if ($runE2E) {
    Normalize-EnvironmentForStartProcess -Context 'E2E'
    Invoke-E2ESmokeGate -Root $root -ResultsDir $results
}

if ($skippedChecks.Count -gt 0) {
    Write-Host ''
    Write-Host "== Skipped Checks ($Mode mode) ==" -ForegroundColor Yellow
    foreach ($item in $skippedChecks) {
        Write-Host "  - $item" -ForegroundColor Yellow
        if ($env:GITHUB_ACTIONS -eq 'true') {
            Write-Host "::warning::Skipped check: $item"
        }
    }
}
if ($env:GITHUB_STEP_SUMMARY) {
    $summaryLines = New-Object System.Collections.Generic.List[string]
    $summaryLines.Add("### Quality Gate Summary (``scope=$Scope``, ``mode=$Mode``)")
    if ($skippedChecks.Count -eq 0) {
        $summaryLines.Add('- Skipped checks: none')
    } else {
        $summaryLines.Add('- Skipped checks:')
        foreach ($item in $skippedChecks) {
            $summaryLines.Add("  - $item")
        }
    }
    Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ($summaryLines -join "`n") -Encoding UTF8
}

Write-Host "Quality Gate PASSED (scope=$Scope, mode=$Mode)"
