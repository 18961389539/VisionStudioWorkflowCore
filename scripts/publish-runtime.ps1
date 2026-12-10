param([string]$Output = "", [string]$DataRoot = "")
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# F07: staged + verified + atomically-swapped legacy data migration, shared with the migration
# regression tests (scripts/test-data-migration.ps1 dot-sources the same file).
. (Join-Path $PSScriptRoot 'lib/DataMigration.ps1')

# Q03 (2026-10-13 review): shared publish-path safety helpers - the data root must never
# overlap any package lifecycle path (the swap deletes <output>.previous).
. (Join-Path $PSScriptRoot 'lib/PublishPaths.ps1')

# R08 smoke test spawns the staged host via Start-Process: normalize case-duplicate
# environment entries first (a Git Bash/msys parent would otherwise break the spawn).
. (Join-Path $PSScriptRoot 'lib/ProcessEnvironment.ps1')
Remove-DuplicateProcessEnvironment

# Native commands (dotnet / npm) do not fail the script through ErrorActionPreference:
# every step must check its exit code explicitly and abort with a non-zero code.
function Assert-LastExitCode([string]$step) {
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Runtime publish step failed: $step (exit code $LASTEXITCODE)." -ForegroundColor Red
        exit 1
    }
}

# Safe output boundary: publishing creates and replaces directories, so only allow targets inside
# <repo>/artifacts/. This prevents a mistyped -Output from deleting an unrelated directory.
if (-not $Output) { $Output = Join-Path $root 'artifacts/runtime-publish' }
$fullOutput = [System.IO.Path]::GetFullPath($Output)
$allowedRoot = [System.IO.Path]::GetFullPath((Join-Path $root 'artifacts'))
if (-not $fullOutput.StartsWith($allowedRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
    Write-Host "Output must be a directory inside '$allowedRoot' (got '$fullOutput')." -ForegroundColor Red
    exit 1
}

# R08: 生产数据必须与版本包分离。默认数据根位于发布目录之外；不得依赖"新包内新建 data/"，
# 否则升级切换后新包会创建另一套空库，配方/设备/用户/追溯看起来全部消失。
if (-not $DataRoot) { $DataRoot = Join-Path $root 'artifacts/runtime-data' }
$fullDataRoot = [System.IO.Path]::GetFullPath($DataRoot)
if ($fullDataRoot.StartsWith($fullOutput + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase) -or $fullDataRoot -eq $fullOutput) {
    Write-Host "DataRoot must live outside the version package '$fullOutput' (got '$fullDataRoot')." -ForegroundColor Red
    exit 1
}

$catalogPath = Join-Path $root 'frontend/src/generated/catalog.generated.json'
$distPath = Join-Path $root 'frontend/dist'
$wwwroot = Join-Path $root 'backend/src/VisionStudio.Api/wwwroot'
$staging = "$fullOutput.staging-$(Get-Date -Format yyyyMMddHHmmss)"
$previous = "$fullOutput.previous"

# Q03 (2026-10-13 review): the previous check only rejected a data root INSIDE the output.
# `-DataRoot artifacts/runtime-publish.previous` passed it - and the transactional swap ends
# with `Remove-Item previous -Recurse -Force`, deleting the operator's production data root
# (database, upgrade checkpoints) with it. Reject every overlap (both directions, reparse
# points resolved) BEFORE anything is created, copied or deleted.
if (-not (Test-PublishPathsSeparated -Output $fullOutput -Staging $staging -Previous $previous -DataRoot $fullDataRoot)) {
    exit 1
}
New-Item $fullDataRoot -ItemType Directory -Force | Out-Null


# 1) Preflight: restore + generated-catalog staleness. Nothing is deleted before this passes.
Push-Location "$root/backend"
try {
    dotnet restore VisionStudio.slnx
    Assert-LastExitCode 'dotnet restore'

    dotnet run --project src/VisionStudio.CatalogExporter/VisionStudio.CatalogExporter.csproj --no-restore -- --check $catalogPath
    Assert-LastExitCode 'generated frontend catalog staleness check'
}
finally { Pop-Location }

# 2) Frontend build, then stage dist into wwwroot (the publish input cache).
Push-Location "$root/frontend"
try {
    # 统一使用 npm ci 按 lockfile 精确安装（与 CI 一致）——npm install 会按 semver 浮动解析依赖，
    # 两条构建链可能漂移出不同的运行时组合。
    npm ci --no-audit --no-fund
    Assert-LastExitCode 'npm ci'

    npm run build
    Assert-LastExitCode 'npm run build'
}
finally { Pop-Location }
if (-not (Test-Path (Join-Path $distPath 'index.html'))) {
    Write-Host "Frontend build output '$distPath' is missing index.html." -ForegroundColor Red
    exit 1
}
if (Test-Path $wwwroot) { Remove-Item $wwwroot -Recurse -Force }
New-Item $wwwroot -ItemType Directory -Force | Out-Null
Copy-Item "$distPath/*" $wwwroot -Recurse -Force

# 3) Publish into a staging directory, verify it, then swap. A failed publish never touches the
#    current package; the previous version is kept at '<output>.previous' for rollback.
Push-Location "$root/backend"
try {
    dotnet publish src/VisionStudio.Api/VisionStudio.Api.csproj -c Release --no-restore -o $staging
    Assert-LastExitCode 'dotnet publish'
}
finally { Pop-Location }
if (-not (Test-Path (Join-Path $staging 'VisionStudio.Api.dll'))) {
    Write-Host "Staging publish '$staging' is missing VisionStudio.Api.dll; keeping the current package." -ForegroundColor Red
    exit 1
}

# 交付可追溯（2026-11-12）：包内写 build-info.json。
#
# 版本号来自 csproj，是**手工维护**的；同一个 0.63.0 可能对应几十次构建。现场报"0.63 有问题"时，
# 没有 commit 就无法回答"到底是哪一次、什么时候构建的"。这里在 swap 之前写进 staging，
# 保证随包走、且与包里实际产出的 DLL 哈希对应（不是构建后再补的推测值）。
function Write-BuildInfo([string]$packageDir) {
    $dll = Join-Path $packageDir 'VisionStudio.Api.dll'
    $version = 'unknown'
    if (Test-Path $dll) {
        $productVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dll).ProductVersion
        if ($productVersion) { $version = $productVersion }
    }

    $commit = ''
    $branch = ''
    $dirty = $null
    try {
        # 无 git 的构建机（离线打包）不应因此失败：三个值留空，其余字段仍然有效。
        $commit = (& git -C $root rev-parse HEAD 2>$null | Out-String).Trim()
        $branch = (& git -C $root rev-parse --abbrev-ref HEAD 2>$null | Out-String).Trim()
        $dirty = ((& git -C $root status --porcelain 2>$null | Out-String).Trim().Length -gt 0)
    }
    catch {
        # 明确吞掉：可追溯信息是附加证据，不能让发布流程因 git 缺失而中断。
    }

    $info = [ordered]@{
        version          = $version
        commit           = $commit
        branch           = $branch
        workingTreeDirty = $dirty
        builtAt          = (Get-Date).ToString('o')
        builtBy          = "$env:USERNAME@$env:COMPUTERNAME"
        apiDllSha256     = if (Test-Path $dll) { (Get-FileHash $dll -Algorithm SHA256).Hash.ToLowerInvariant() } else { '' }
        dataRoot         = $fullDataRoot
    }
    Set-Content -Path (Join-Path $packageDir 'build-info.json') -Value ($info | ConvertTo-Json -Depth 4) -Encoding utf8
}
Write-BuildInfo $staging

# R08/F07 (2026-10-12 review): smoke-start the staged candidate before swapping. A package that
# cannot start must never replace the current version. The candidate runs with ITS OWN content
# root (WorkingDirectory=$staging) under the Production environment with an isolated data root and
# the approved test configuration (security and simulators off), and the check verifies more than
# an HTTP 200: required assets, health endpoint, the packaged frontend (wwwroot index) and a clean
# plugin/dependency load in the host log.
$smokeRequiredAssets = @('VisionStudio.Api.dll', 'appsettings.json', 'wwwroot/index.html', 'wwwroot/manifest.webmanifest', 'VisionStudio.Plugin.Worker.dll', 'VisionStudio.Script.Worker.dll', 'build-info.json')
$missingAssets = @($smokeRequiredAssets | Where-Object { -not (Test-Path (Join-Path $staging $_)) })
if ($missingAssets.Count -gt 0) {
    Write-Host "Candidate package is missing required assets: $($missingAssets -join ', '). Keeping the current package." -ForegroundColor Red
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    exit 1
}
$smokeData = Join-Path ([System.IO.Path]::GetTempPath()) ("visionstudio-smoke-" + [Guid]::NewGuid().ToString("N"))
New-Item $smokeData -ItemType Directory -Force | Out-Null
$smokePort = Get-Random -Minimum 20000 -Maximum 40000
$smokeOutLog = Join-Path $smokeData 'host.out.log'
$smokeErrLog = Join-Path $smokeData 'host.err.log'
$smokeProcess = $null
$smokeHealthy = $false
$smokeIndexOk = $false
try {
    $previousDataRoot = $env:VISIONSTUDIO_DATA_ROOT
    $previousAspNetEnv = $env:ASPNETCORE_ENVIRONMENT
    $previousSecurity = $env:Security__Enabled
    $previousAllowDisabled = $env:Security__AllowDisabledInProduction
    $previousRobotSim = $env:RobotTcpSimulator__Enabled
    try {
        $env:VISIONSTUDIO_DATA_ROOT = $smokeData
        # Production environment exercises the same configuration chain as the deploy target;
        # the startup guards are satisfied through the approved test configuration (security off,
        # simulators off; AutoStart stays off because the isolated data root has no config file).
        $env:ASPNETCORE_ENVIRONMENT = 'Production'
        $env:Security__Enabled = 'false'
        # 2026-12-01：Production 下 Security:Enabled=false 现在默认拒绝启动（免密不得进入现场）。
        # 冒烟是工程验证而不是现场部署，用显式逃生舱声明"这个实例是有意免密的"。
        # 漏掉这一行会让发布链在冒烟步直接失败——static-audit 的免密启动配置断言会先拦下。
        $env:Security__AllowDisabledInProduction = 'true'
        $env:RobotTcpSimulator__Enabled = 'false'
        $smokeProcess = Start-Process -FilePath 'dotnet' `
            -ArgumentList @("`"$(Join-Path $staging 'VisionStudio.Api.dll')`"", '--urls', "http://127.0.0.1:$smokePort") `
            -WorkingDirectory $staging `
            -PassThru -NoNewWindow -RedirectStandardOutput $smokeOutLog -RedirectStandardError $smokeErrLog
    }
    finally {
        $env:VISIONSTUDIO_DATA_ROOT = $previousDataRoot
        $env:ASPNETCORE_ENVIRONMENT = $previousAspNetEnv
        $env:Security__Enabled = $previousSecurity
        $env:Security__AllowDisabledInProduction = $previousAllowDisabled
        $env:RobotTcpSimulator__Enabled = $previousRobotSim
    }

    $smokeDeadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $smokeDeadline) {
        if ($smokeProcess.HasExited) { break }
        try {
            $smokeResponse = Invoke-WebRequest -Uri "http://127.0.0.1:$smokePort/api/health" -UseBasicParsing -TimeoutSec 3
            if ($smokeResponse.StatusCode -eq 200) {
                # A06 (2026-10-12 review): HTTP 200 is not health - parse the body. The release must
                # not treat "degraded" or "not ready" as a passing candidate; blockers are recorded
                # and reported so the operator sees WHY the candidate was rejected.
                $health = [string]$smokeResponse.Content | ConvertFrom-Json
                if ($health.status -eq 'ok' -and $health.ready -eq $true) { $smokeHealthy = $true; break }
                $smokeBlockers = (@($health.degradedReasons) + @($health.productionBlockers)) -join '; '
            }
        }
        catch { Start-Sleep -Milliseconds 500 }
    }
    if ($smokeHealthy) {
        # The packaged frontend must be served by the candidate's own content root.
        try {
            $indexResponse = Invoke-WebRequest -Uri "http://127.0.0.1:$smokePort/" -UseBasicParsing -TimeoutSec 5
            $smokeIndexOk = $indexResponse.StatusCode -eq 200 -and ([string]$indexResponse.Content) -match 'id="root"'
        }
        catch { $smokeIndexOk = $false }
    }
}
finally {
    if ($smokeProcess -and -not $smokeProcess.HasExited) {
        Stop-Process -Id $smokeProcess.Id -Force
        $smokeProcess.WaitForExit(10000) | Out-Null
    }
}
# Plugin/dependency load failures (including a missing worker DLL) fail the publish too - the
# candidate package assets must be complete.
$smokePluginFailure = if (Test-Path $smokeOutLog) { [bool](Select-String -Path $smokeOutLog -Pattern 'Failed to load VisionStudio plugin package' -Quiet) } else { $false }
if (-not $smokeHealthy -or -not $smokeIndexOk -or $smokePluginFailure) {
    Write-Host "Candidate package smoke test FAILED (health=$smokeHealthy, frontend=$smokeIndexOk, pluginLoadFailure=$smokePluginFailure). Keeping the current package." -ForegroundColor Red
    if ($smokeBlockers) { Write-Host "health blockers: $smokeBlockers" -ForegroundColor Red }
    foreach ($logPath in @($smokeOutLog, $smokeErrLog)) {
        if (Test-Path $logPath) {
            Write-Host "--- staged host log (tail): $logPath ---"
            Get-Content $logPath -Tail 20
        }
    }
    Remove-Item $smokeData -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    exit 1
}
Write-Host "Candidate package smoke test passed: health (status=ok, ready=true) + packaged frontend + clean plugin load on the staged binaries."
Write-Host ("candidate VisionStudio.Api.dll sha256: {0}" -f (Get-FileHash (Join-Path $staging 'VisionStudio.Api.dll') -Algorithm SHA256).Hash.Substring(0, 16).ToLowerInvariant())
Write-Host "approved test-configuration blockers for this smoke run: isolated data root, Security disabled, simulators disabled, AutoStart off. Target-config validation (security enabled, site config, real dependencies) stays on the field acceptance checklist."
Remove-Item $smokeData -Recurse -Force -ErrorAction SilentlyContinue

# A06 stage 2 (2026-10-12 review): the candidate must also boot under the TARGET security
# posture - Security enabled, AutoLoginAdmin off, loopback bind (the Production guards reject
# anything else), fresh isolated data root. The check proves more than "the process started":
# health must be ok/ready, the packaged frontend must still be served, and a protected endpoint
# must reject anonymous access (401) - i.e. the security pipeline is actually engaged.
$secureData = Join-Path ([System.IO.Path]::GetTempPath()) ("visionstudio-secsmoke-" + [Guid]::NewGuid().ToString("N"))
New-Item $secureData -ItemType Directory -Force | Out-Null
$securePort = Get-Random -Minimum 20000 -Maximum 40000
$secureOutLog = Join-Path $secureData 'host.out.log'
$secureErrLog = Join-Path $secureData 'host.err.log'
$secureProcess = $null
$secureHealthy = $false
$secureAuthOk = $false
$secureFrontendOk = $false
try {
    $previousDataRoot = $env:VISIONSTUDIO_DATA_ROOT
    $previousAspNetEnv = $env:ASPNETCORE_ENVIRONMENT
    $previousSecurity = $env:Security__Enabled
    $previousAutoLogin = $env:Security__AutoLoginAdmin
    $previousRobotSim = $env:RobotTcpSimulator__Enabled
    try {
        $env:VISIONSTUDIO_DATA_ROOT = $secureData
        $env:ASPNETCORE_ENVIRONMENT = 'Production'
        $env:Security__Enabled = 'true'
        $env:Security__AutoLoginAdmin = 'false'
        $env:RobotTcpSimulator__Enabled = 'false'
        $secureProcess = Start-Process -FilePath 'dotnet' `
            -ArgumentList @("`"$(Join-Path $staging 'VisionStudio.Api.dll')`"", '--urls', "http://127.0.0.1:$securePort") `
            -WorkingDirectory $staging `
            -PassThru -NoNewWindow -RedirectStandardOutput $secureOutLog -RedirectStandardError $secureErrLog
    }
    finally {
        $env:VISIONSTUDIO_DATA_ROOT = $previousDataRoot
        $env:ASPNETCORE_ENVIRONMENT = $previousAspNetEnv
        $env:Security__Enabled = $previousSecurity
        $env:Security__AutoLoginAdmin = $previousAutoLogin
        $env:RobotTcpSimulator__Enabled = $previousRobotSim
    }

    $secureDeadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $secureDeadline) {
        if ($secureProcess.HasExited) { break }
        try {
            # 安全开启后详细健康需要登录；探活走匿名 /healthz（只含 status/ready/productionReady）。
            $secureHealthResponse = Invoke-WebRequest -Uri "http://127.0.0.1:$securePort/healthz" -UseBasicParsing -TimeoutSec 3
            if ($secureHealthResponse.StatusCode -eq 200) {
                $secureHealth = [string]$secureHealthResponse.Content | ConvertFrom-Json
                if ($secureHealth.status -eq 'ok' -and $secureHealth.ready -eq $true) { $secureHealthy = $true; break }
            }
        }
        catch { Start-Sleep -Milliseconds 500 }
    }
    if ($secureHealthy) {
        try {
            $secureIndex = Invoke-WebRequest -Uri "http://127.0.0.1:$securePort/" -UseBasicParsing -TimeoutSec 5
            $secureFrontendOk = $secureIndex.StatusCode -eq 200 -and ([string]$secureIndex.Content) -match 'id="root"'
        }
        catch { $secureFrontendOk = $false }
        # 受保护端点必须拒绝匿名访问（PowerShell 5.1 对 401 抛异常，从响应取状态码）。
        try {
            $null = Invoke-WebRequest -Uri "http://127.0.0.1:$securePort/api/modules" -UseBasicParsing -TimeoutSec 5
        }
        catch {
            if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 401) { $secureAuthOk = $true }
        }
    }
}
finally {
    if ($secureProcess -and -not $secureProcess.HasExited) {
        Stop-Process -Id $secureProcess.Id -Force
        $secureProcess.WaitForExit(10000) | Out-Null
    }
}
if (-not $secureHealthy -or -not $secureFrontendOk -or -not $secureAuthOk) {
    Write-Host "Secure-configuration smoke stage FAILED (health=$secureHealthy, frontend=$secureFrontendOk, anonymous-401=$secureAuthOk). Keeping the current package." -ForegroundColor Red
    foreach ($logPath in @($secureOutLog, $secureErrLog)) {
        if (Test-Path $logPath) {
            Write-Host "--- secure-stage host log (tail): $logPath ---"
            Get-Content $logPath -Tail 20
        }
    }
    Remove-Item $secureData -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    exit 1
}
Write-Host "Secure-configuration smoke stage passed: health ok/ready with Security enabled + anonymous access rejected (401) + packaged frontend served."
Remove-Item $secureData -Recurse -Force -ErrorAction SilentlyContinue

# R08/F06 (2026-10-12 review): pre-upgrade database checkpoint via the SQLite Online Backup API
# (consistent under an active writer/checkpoint - the old sequential file copy could tear), with
# integrity + schema recorded in a manifest. The new host migrates the database forward and an
# older host refuses a newer schema, so rolling back the package alone is not enough; restore the
# checkpoint with the maintenance tool in a stop-the-world window (see the rollback notes below).
$liveDb = Join-Path $fullDataRoot 'visionstudio.db'
$checkpointDir = Join-Path $fullDataRoot 'upgrade-checkpoints'
if (Test-Path $liveDb) {
    $checkpoint = Join-Path $checkpointDir (Get-Date -Format yyyyMMddHHmmss)
    New-Item $checkpoint -ItemType Directory -Force | Out-Null
    dotnet run --project "$root/backend/src/VisionStudio.SqliteSnapshot/VisionStudio.SqliteSnapshot.csproj" -c Release -- snapshot $liveDb $checkpoint
    Assert-LastExitCode 'pre-upgrade database checkpoint (online backup API)'
    Write-Host "Pre-upgrade database checkpoint saved to: $checkpoint" -ForegroundColor Yellow
} else {
    Write-Host "No live database at '$liveDb'; nothing to checkpoint before the upgrade."
}

# 迁移旧包数据到外部数据根（在删除任何东西之前完成）：F07 先把数据复制到暂存目录，校验文件
# 数量/字节数并写入完成标记，最后原子改名到最终数据根——中断重试只会留下可替换的暂存残留，
# 绝不会把半份数据当作有效目标。已有数据（含上次完整迁移的标记）一律跳过、不覆盖。
$migrationResult = Invoke-LegacyDataMigration -SourceDataRoot (Join-Path $fullOutput 'data') -TargetDataRoot $fullDataRoot
switch ($migrationResult) {
    'Migrated' { Write-Host "Legacy data migrated into the data root (staged, verified, atomically swapped)." -ForegroundColor Yellow }
    'AlreadyMigrated' { Write-Host "Data root already holds migrated data; legacy migration skipped." -ForegroundColor Yellow }
    'TargetHasData' { Write-Host "Data root '$fullDataRoot' already contains data; legacy migration skipped." -ForegroundColor Yellow }
}

# 4) 事务式切换：切换失败自动回滚旧目录，绝不留下"旧包已改名、新包未就位"的中间态。
$swapped = $false
if (Test-Path $previous) {
    # Q03：清理前再次确认 previous 不是（也不包含）数据根——纵深防御，绝不删除生产数据。
    if (-not (Test-PublishPathsSeparated -Output $fullOutput -Staging $staging -Previous $previous -DataRoot $fullDataRoot)) {
        Write-Host "Refusing to remove the previous package directory: it overlaps the data root." -ForegroundColor Red
        exit 1
    }
    Remove-Item $previous -Recurse -Force
}
try {
    if (Test-Path $fullOutput) {
        Rename-Item $fullOutput $previous
        $swapped = $true
    }
    Move-Item $staging $fullOutput
}
catch {
    Write-Host "Package swap failed: $($_.Exception.Message). Rolling back to the previous package." -ForegroundColor Red
    if ($swapped -and (Test-Path $previous) -and -not (Test-Path $fullOutput)) {
        Rename-Item $previous $fullOutput
    }
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    exit 1
}

Write-Host "Runtime published to: $fullOutput"
Write-Host "Production data root (outside the package): $fullDataRoot"
Write-Host "Previous version kept at: $previous"
Write-Host "Start the runtime with: `$env:VISIONSTUDIO_DATA_ROOT='$fullDataRoot'; scripts/run-runtime.ps1"
Write-Host ""
Write-Host "Rollback procedure (R08/F06):" -ForegroundColor Yellow
Write-Host "  1. Stop the host, then restore the previous package: '$previous' -> '$fullOutput'."
Write-Host "  2. Restore the pre-upgrade database from its checkpoint with the maintenance tool"
Write-Host "     (the tool verifies the checkpoint, cleans target WAL/SHM sidecars and replaces the"
Write-Host "     database as one unit):"
Write-Host "       dotnet run --project backend/src/VisionStudio.SqliteSnapshot -c Release -- restore <checkpointDir> '$liveDb'"
Write-Host "     (a database migrated by the new version is rejected by the old schema guard, so the"
Write-Host "     package rollback alone is not enough)."
Write-Host "  3. Re-verify physical device state before resuming production - a data rollback NEVER"
Write-Host "     replaces device reconciliation, and unresolved device-action intents must be resolved"
Write-Host "     with recorded evidence (see the device-action safety gate)."
