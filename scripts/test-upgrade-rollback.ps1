# 升级 → 回滚演练（2026-12-01）。
#
# 为什么需要它：docs/windows-service.md 明确写了「回滚数据库需使用 VisionStudio.SqliteSnapshot 的
# 检查点恢复（新版本迁移过的库会被旧版本拒绝）」，但仓库此前只有正向迁移回归
# （test-data-migration.ps1 验的是"数据搬到新数据根"）和故障演练（l3-fault-drills.ps1 验的是
# 设备动作与重启一致性），**回滚路径从未被机器验证过一次**。
#
# 本脚本验证现场唯一可用的回滚动作链：
#   升级前取检查点 → 升级后产生新数据 → 停机 → restore 检查点 → 重启 → 数据回到快照时刻。
# 断言分三层：字节级（主库哈希）、启动级（宿主能起来）、语义级（快照后的作业必须消失）。
#
# 不在这里验证的部分：更高版本 schema 拒绝启动的守卫由 SchemaDowngradeGuardTests 覆盖
# （单元测试能直接改 schema_info，脚本侧没有 sqlite3 可依赖）。
#
# 编码：含非 ASCII，必须保留 UTF-8 BOM（PS 5.1 对无 BOM 的 UTF-8 会按 ANSI 解析并崩）。
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'lib/QualityGateHelpers.ps1')
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("vs-rollback-" + [Guid]::NewGuid().ToString('N'))
$dataRoot = Join-Path $work 'data'
$checkpoint = Join-Path $work 'checkpoint'
$port = 5089
$baseUrl = "http://127.0.0.1:$port"
$dbPath = Join-Path $dataRoot 'visionstudio.db'
$script:hostProcess = $null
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

function Invoke-Api {
    param([string]$Method, [string]$Path, [string]$Body)
    try {
        $request = New-Object System.Net.Http.HttpRequestMessage(
            (New-Object System.Net.Http.HttpMethod($Method.ToUpper())), "$baseUrl$Path")
        if ($Body) {
            $request.Content = New-Object System.Net.Http.StringContent(
                $Body, [System.Text.Encoding]::UTF8, 'application/json')
        }
        $response = $script:http.SendAsync($request).GetAwaiter().GetResult()
        return [pscustomobject]@{
            Status = [int]$response.StatusCode
            Body   = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        }
    }
    catch {
        return [pscustomobject]@{ Status = 0; Body = $_.Exception.GetBaseException().Message }
    }
}

# 强杀代替优雅停机：现场「升级失败要回滚」时运维就是直接停服务，不会等宿主排空。
# 代价是 SQLite 留下非空 -wal/-shm，restore 需要 --force（见下方说明）。
function Stop-Host {
    if ($script:hostProcess) {
        Stop-Process -Id $script:hostProcess.Id -Force -ErrorAction SilentlyContinue
        Wait-Process -Id $script:hostProcess.Id -Timeout 30 -ErrorAction SilentlyContinue
        $script:hostProcess = $null
    }
}

# 门禁的 Backend 段在 dotnet test 之前就跑到这里，Release 产物可能还不存在。
# 需要时单独构建一次 API 项目（增量通常几秒），让脚本既能被门禁调用，也能独立运行。
function Ensure-ApiBuilt {
    $dll = Join-Path $root 'backend/src/VisionStudio.Api/bin/Release/net10.0/VisionStudio.Api.dll'
    if (Test-Path $dll) { return $dll }
    $project = Join-Path $root 'backend/src/VisionStudio.Api/VisionStudio.Api.csproj'
    & dotnet build $project -c Release --nologo -v q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'API host build failed.' }
    if (-not (Test-Path $dll)) { throw "API host not built: $dll" }
    return $dll
}

function Start-Host {
    param([string]$Phase)
    New-Item -ItemType Directory -Force -Path $dataRoot | Out-Null
    # PS 5.1 会因为大小写重复的环境变量名（HTTP_PROXY/http_proxy）而让 Start-Process 直接抛异常。
    Normalize-EnvironmentForStartProcess -Context 'Rollback drill'
    $previousDataRoot = $env:VISIONSTUDIO_DATA_ROOT
    $previousEnv = $env:ASPNETCORE_ENVIRONMENT
    $previousSecurity = $env:Security__Enabled
    $previousAllowDisabled = $env:Security__AllowDisabledInProduction
    $previousRuntimeOnly = $env:VisionStudio__RuntimeOnly
    $previousRobotSim = $env:RobotTcpSimulator__Enabled
    try {
        $env:VISIONSTUDIO_DATA_ROOT = $dataRoot
        # 用 Production 而不是 Development：本演练要复现现场宿主的启动链（含启动期守卫）。
        # 免密是为了让脚本能直接建作业；AllowDisabledInProduction 是这个组合的显式逃生舱。
        $env:ASPNETCORE_ENVIRONMENT = 'Production'
        $env:Security__Enabled = 'false'
        $env:Security__AllowDisabledInProduction = 'true'
        # 建作业是变更端点，RuntimeOnly 会拒绝（403 runtime_only）。
        $env:VisionStudio__RuntimeOnly = 'false'
        $env:RobotTcpSimulator__Enabled = 'false'
        $env:ASPNETCORE_URLS = $baseUrl

        $dll = Ensure-ApiBuilt
        $script:hostProcess = Start-Process -FilePath 'dotnet' -ArgumentList @("`"$dll`"") `
            -WorkingDirectory (Split-Path -Parent (Split-Path -Parent $dll)) -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput (Join-Path $work "host-$Phase.out.log") `
            -RedirectStandardError (Join-Path $work "host-$Phase.err.log")
    }
    finally {
        $env:VISIONSTUDIO_DATA_ROOT = $previousDataRoot
        $env:ASPNETCORE_ENVIRONMENT = $previousEnv
        $env:Security__Enabled = $previousSecurity
        $env:Security__AllowDisabledInProduction = $previousAllowDisabled
        $env:VisionStudio__RuntimeOnly = $previousRuntimeOnly
        $env:RobotTcpSimulator__Enabled = $previousRobotSim
    }

    for ($i = 0; $i -lt 90; $i++) {
        Start-Sleep -Milliseconds 500
        if ($script:hostProcess.HasExited) { break }
        if ((Invoke-Api -Method Get -Path '/healthz').Status -eq 200) { return $true }
    }
    $errLog = Join-Path $work "host-$Phase.err.log"
    if (Test-Path $errLog) {
        Write-Host "--- $errLog (tail) ---" -ForegroundColor Yellow
        Get-Content $errLog -Tail 15 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host $_ }
    }
    return $false
}

# 用 samples/job-create-request.json 当模板：它是被金样与校验测试守着的合法配方。
# 手写最小流程会在 result.pass 这类必填输入上反复踩坑，模板的合法性由仓库自己保证。
function New-ProbeJob {
    param([string]$Id, [string]$Name)
    $template = Join-Path $root 'samples/job-create-request.json'
    $payload = Get-Content $template -Raw | ConvertFrom-Json
    $payload.id = $Id
    $payload.name = $Name
    return Invoke-Api -Method Post -Path '/api/jobs' -Body ($payload | ConvertTo-Json -Depth 40 -Compress)
}

function Invoke-SnapshotTool {
    param([string[]]$Arguments)
    $project = Join-Path $root 'backend/src/VisionStudio.SqliteSnapshot/VisionStudio.SqliteSnapshot.csproj'
    $dll = Join-Path $root 'backend/src/VisionStudio.SqliteSnapshot/bin/Release/net10.0/VisionStudio.SqliteSnapshot.dll'
    if (-not (Test-Path $dll)) {
        & dotnet build $project -c Release --nologo -v q | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'SqliteSnapshot build failed.' }
    }
    & dotnet $dll @Arguments 2>&1 | ForEach-Object { Write-Host "  [snapshot] $_" }
    return $LASTEXITCODE
}

New-Item -ItemType Directory -Force -Path $work | Out-Null
# PS 5.1 不预加载 System.Net.Http，[System.Net.Http.HttpClient] 会报 TypeNotFound。
Add-Type -AssemblyName System.Net.Http
$script:http = New-Object System.Net.Http.HttpClient
$script:http.Timeout = [TimeSpan]::FromSeconds(30)

try {
    # ---------- 1. 升级前：宿主迁移到当前 schema，并留下一条可识别的业务数据 ----------
    Assert-True (Start-Host 'before') 'host starts on a fresh data root (schema migrated to current version)'

    $before = New-ProbeJob -Id 'rollback-before' -Name 'Rollback Probe (before checkpoint)'
    Assert-True ($before.Status -eq 200) "job created before the checkpoint (status $($before.Status))"

    # ---------- 2. 取检查点（宿主运行中，Online Backup 拿一致性快照） ----------
    $snapshotExit = Invoke-SnapshotTool -Arguments @('snapshot', $dbPath, $checkpoint)
    Assert-True ($snapshotExit -eq 0) 'snapshot created from a running host'
    $checkpointDb = Join-Path $checkpoint 'visionstudio.db'
    Assert-True (Test-Path $checkpointDb) 'checkpoint contains the database copy'
    $snapshotHash = (Get-FileHash $checkpointDb -Algorithm SHA256).Hash

    # ---------- 3. 升级后：产生快照之后的新数据（回滚必须让它消失） ----------
    $after = New-ProbeJob -Id 'rollback-after' -Name 'Rollback Probe (after checkpoint)'
    Assert-True ($after.Status -eq 200) "job created after the checkpoint (status $($after.Status))"

    # ---------- 4. 停机 + 回滚 ----------
    Stop-Host
    Assert-True (Test-Path "$dbPath-wal") 'simulated hard stop leaves a WAL sidecar (restore must handle it)'

    # --force 的语义在这里是准确的：宿主确实已停，非空 sidecar 正是"升级后、未 checkpoint"的
    # 那部分数据，回滚就是要丢掉它。协议校验（manifest / 目标身份 / 保护副本）不会被跳过。
    $restoreExit = Invoke-SnapshotTool -Arguments @('restore', $checkpoint, $dbPath, '--force')
    Assert-True ($restoreExit -eq 0) 'restore exits zero (protocol checks passed)'

    # ---------- 5. 三层断言 ----------
    $restoredHash = (Get-FileHash $dbPath -Algorithm SHA256).Hash
    Assert-True ($restoredHash -eq $snapshotHash) 'restored database is byte-identical to the checkpoint'

    Assert-True (Start-Host 'after') 'host starts again after the rollback (old version accepts the restored db)'

    $jobsResponse = Invoke-Api -Method Get -Path '/api/jobs'
    Assert-True ($jobsResponse.Status -eq 200) 'jobs are readable after the rollback'
    $jobIds = @()
    if ($jobsResponse.Status -eq 200) {
        $jobIds = @($jobsResponse.Body | ConvertFrom-Json | ForEach-Object { $_.id })
    }
    Assert-True ($jobIds -contains 'rollback-before') 'data written before the checkpoint survived the rollback'
    Assert-True (-not ($jobIds -contains 'rollback-after')) 'data written after the checkpoint was rolled back'
}
finally {
    Stop-Host
    $script:http.Dispose()
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures -gt 0) {
    Write-Host "UPGRADE ROLLBACK: $failures failure(s)" -ForegroundColor Red
    exit 1
}
Write-Host "UPGRADE ROLLBACK PASSED" -ForegroundColor Green
