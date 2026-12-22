using VisionStudio.Algorithms.Contracts;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Api;

/// <summary>生产操作台展示的一条完整检验记录（含逐节点报告与叠加层）。</summary>
public sealed record ProductionOperatorTrace(
    string RunId,
    DateTimeOffset StartedAt,
    string Disposition,
    string ExecutionStatus,
    double TotalDurationMs,
    bool HasPreview,
    int PreviewWidth,
    int PreviewHeight,
    IReadOnlyList<NodeRunReport> NodeReports,
    IReadOnlyList<VisionOverlay> Overlays);

/// <summary>
/// 生产操作台的历史记录摘要（不含逐节点报告，供结果分类与连续不良统计）。
/// </summary>
public sealed record ProductionOperatorTraceSummary(
    string RunId,
    DateTimeOffset StartedAt,
    string Disposition,
    double TotalDurationMs);

/// <summary>推理设备（ONNX Runtime）的就绪状态。</summary>
public sealed record ProductionInferenceStatus(string Backend, string Version, bool Available, string Detail);

/// <summary>
/// 独立生产运行界面的单一快照：状态、配方、最近结果、测量/叠加层、
/// 设备健康与活动报警。
/// 一次读取保证同一画面里的数字来自同一时刻，
/// 避免操作员在多个轮询之间看到互相矛盾的信息。
/// </summary>
public sealed record ProductionOperatorConsoleSnapshot(
    ProductionStationRuntimeStatus Status,
    StationJob? Job,
    ProductionRuntimeConfig Config,
    ProductionOperatorTrace? LatestTrace,
    IReadOnlyList<ProductionOperatorTraceSummary> RecentTraces,
    IReadOnlyList<AlarmRecord> ActiveAlarms,
    AlarmSummary AlarmSummary,
    IReadOnlyList<AssetHealthSnapshot> Assets,
    ProductionInferenceStatus Inference,
    int ConsecutiveNg,
    DateTimeOffset CapturedAt);

/// <summary>换型的依赖校验请求。</summary>
public sealed record ProductionRecipeSwitchRequest(string JobId, string? StationId = null);

/// <summary>
/// 按依赖类别归组的换型校验结果（相机 / 标定 / 模型依赖是操作员最关心的三类）。
/// </summary>
public sealed record ProductionRecipeDependencyCheck(
    string Category,
    int ExpectedItems,
    bool Passed,
    IReadOnlyList<RuntimeDependencyDrift> Drifts);

/// <summary>
/// 换型预检结果：当前生产状态是否允许换型 + 已发布配方的依赖是否全部匹配。
/// </summary>
public sealed record ProductionRecipeSwitchCheck(
    bool Compatible,
    string JobId,
    int Version,
    string? WorkflowHash,
    string? ManifestHash,
    IReadOnlyList<ProductionRecipeDependencyCheck> Checks,
    IReadOnlyList<string> Blockers);

/// <summary>
/// 换型执行结果：check 为执行前的完整校验，config/status 为换型后的现场状态。
/// </summary>
public sealed record ProductionRecipeSwitchResult(
    ProductionRecipeSwitchCheck Check,
    ProductionStationRuntimeStatus Status,
    ProductionRuntimeConfig Config);

/// <summary>
/// 独立生产运行界面的读取与换型门面。
///
/// 设计边界：
/// - **只读聚合**：操作台轮询一个快照端点，
///   不再由前端各自拼接生产状态、追溯、设备与报警；
/// - **换型必须先预检**：相机/标定/模型依赖不匹配时拒绝换型（返回 409 + 分类明细），
///   防止操作员在未核对现场资产的情况下把产线切到不适用的配方；
/// - **换型只在停机状态执行**：生产运行期间由
///   <see cref="ProductionStationRuntime.UpdateConfigAsync"/> 的锁定检查兜底，避免运行中替换配方；
/// - **前端关闭不影响生产**：快照与换型都只调用后端生产运行时，
///   不持有任何执行生命周期。
/// </summary>
public sealed class ProductionOperatorConsoleService(
    ProductionRuntimeService production,
    JobStore jobs,
    TraceabilityStore traces,
    RunStore runs,
    AlarmStore alarms,
    DiagnosticsCenterService diagnostics,
    RuntimeDependencyManifestService dependencies)
{
    private const int RecentTraceLimit = 50;
    private const int ActiveAlarmLimit = 50;

    public async Task<ProductionOperatorConsoleSnapshot> GetSnapshotAsync(string? stationId, CancellationToken ct)
    {
        var status = StatusOf(stationId);
        var config = await ConfigOfAsync(stationId, ct);
        var jobId = status.JobId ?? config.JobId;
        var job = jobId is { Length: > 0 } ? await jobs.GetStationJobAsync(jobId, ct) : null;
        var source = TraceSourceOf(stationId);

        var recent = jobId is { Length: > 0 }
            ? (await traces.PageAsync(
                new TraceQuery(0, RecentTraceLimit, jobId, status.LockedJobVersion,
                    Source: source, From: status.StartedAt, IncludeReports: false),
                ct)).Items
            : [];
        var activeAlarmPage = await alarms.ListAsync(
            true, 0, ActiveAlarmLimit, ct, pendingOnly: false, source: AlarmSourceOf(stationId));
        var activeAlarms = activeAlarmPage.Items;
        var summary = await alarms.GetSummaryAsync(ct, AlarmSourceOf(stationId));

        var latestResult = await LatestResultOfAsync(stationId);
        // 换型后立即刷新页面时，内存里的 latestResult 可能仍属于上一配方；
        // 只接受与当前 Job 匹配的结果，否则回退到当前会话/当前配方的最近追溯。
        var latestRunId = latestResult is not null
            && (jobId is null || string.Equals(latestResult.JobId, jobId, StringComparison.OrdinalIgnoreCase))
            ? latestResult.RunId
            : status.CurrentRunId is { } currentRun && recent.Any(trace => trace.RunId == currentRun)
                ? currentRun
                : recent.FirstOrDefault()?.RunId;
        var latestTrace = latestRunId is { Length: > 0 } ? await BuildTraceAsync(latestRunId, ct) : null;

        var recentSummaries = recent
            .Select(x => new ProductionOperatorTraceSummary(x.RunId, x.StartedAt, x.Disposition, x.TotalDurationMs))
            .ToArray();

        return new ProductionOperatorConsoleSnapshot(
            status,
            job,
            config,
            latestTrace,
            recentSummaries,
            activeAlarms,
            summary,
            diagnostics.Assets(),
            InferenceStatus(),
            ConsecutiveNg(recent),
            DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// 换型预检（只读）。运行中同样返回明细，但 blockers 明确说明必须先停机。
    /// </summary>
    public async Task<ProductionRecipeSwitchCheck> CheckSwitchAsync(
        string? stationId, string jobId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(jobId)) throw new ApiValidationException("JobId is required.");

        var status = StatusOf(stationId);
        var blockers = new List<string>();
        if (status.ProductionLocked)
            blockers.Add("生产运行中禁止换型；请先停止生产，确认设备安全后再执行换型。");

        var snapshot = await jobs.GetPublishedSnapshotAsync(jobId, ct);
        RuntimeDependencyValidation? validation = null;
        try
        {
            validation = await dependencies.ValidateAsync(snapshot.DependencyManifest, snapshot.Workflow, ct);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException
            or InvalidDataException or IOException or ApiConflictException)
        {
            blockers.Add($"依赖校验无法完成：{ex.Message}");
        }

        var drifts = validation?.Drifts ?? [];
        var checks = BuildDependencyChecks(snapshot.DependencyManifest, drifts);
        return new ProductionRecipeSwitchCheck(
            blockers.Count == 0 && (validation?.Compatible ?? false),
            snapshot.JobId,
            snapshot.Version,
            snapshot.WorkflowHash,
            snapshot.DependencyManifest.ManifestHash,
            checks,
            blockers);
    }

    /// <summary>
    /// 执行换型。调用方必须已经通过 <see cref="CheckSwitchAsync"/>；这里会再次校验，
    /// 因为预检与执行之间现场资产可能已经变化（不做“信任前端”的二次校验捷径）。
    /// </summary>
    public async Task<ProductionRecipeSwitchResult> SwitchAsync(string? stationId, string jobId, CancellationToken ct)
    {
        var check = await CheckSwitchAsync(stationId, jobId, ct);
        var status = StatusOf(stationId);
        if (status.ProductionLocked)
            throw new ApiConflictException("Stop Production Runtime before switching recipes.");

        if (!check.Compatible)
            return new ProductionRecipeSwitchResult(check, status, await ConfigOfAsync(stationId, ct));

        var config = await ConfigOfAsync(stationId, ct);
        var normalized = ProductionRuntimeStationIds.IsDefault(stationId)
            ? ProductionRuntimeStationIds.DefaultStationId
            : ProductionRuntimeStationIds.Normalize(stationId);
        ProductionRuntimeConfig saved;
        try
        {
            saved = await production.UpdateConfigAsync(normalized, config with { JobId = jobId }, ct);
        }
        catch (InvalidOperationException ex)
        {
            // 预检与写入之间可能被人启动生产：统一转成 409，前端可提示刷新状态。
            throw new ApiConflictException(ex.Message, ex);
        }
        return new ProductionRecipeSwitchResult(check, StatusOf(stationId), saved);
    }

    private ProductionStationRuntimeStatus StatusOf(string? stationId)
        => ProductionRuntimeStationIds.IsDefault(stationId)
            ? ProductionStationRuntimeStatus.From(ProductionRuntimeStationIds.DefaultStationId, production.Status)
            : production.GetStatus(stationId!);

    private Task<ProductionRuntimeConfig> ConfigOfAsync(string? stationId, CancellationToken ct)
        => ProductionRuntimeStationIds.IsDefault(stationId)
            ? production.GetConfigAsync(ct)
            : production.GetConfigAsync(ProductionRuntimeStationIds.Normalize(stationId), ct);

    private Task<ProductionStationResultSnapshot?> LatestResultOfAsync(string? stationId)
    {
        var normalized = ProductionRuntimeStationIds.IsDefault(stationId)
            ? ProductionRuntimeStationIds.DefaultStationId
            : stationId!;
        return Task.FromResult(production.GetLatestResult(normalized));
    }

    private async Task<ProductionOperatorTrace?> BuildTraceAsync(string runId, CancellationToken ct)
    {
        var record = await traces.GetAsync(runId, ct);
        if (record is null) return null;
        var overlays = await traces.GetOverlaysAsync(runId, ct) ?? [];
        var previewWidth = 0;
        var previewHeight = 0;
        var hasPreview = record.HasPreview;
        if (runs.TryGet(runId, out var artifact))
        {
            previewWidth = artifact.Width;
            previewHeight = artifact.Height;
        }

        // 操作台每 3 秒轮询一次：只投影测量/缺陷相关节点与摘要。
        // 不把完整 NodeReports（含轮廓、输入输出快照）塞进轮询响应，
        // 否则 NG 大图会拖慢车间网络。
        var operatorReports = record.NodeReports
            .Where(report => MeasurementResultContract.IsMeasurementNode(report.NodeType)
                || report.NodeType.StartsWith("defect.", StringComparison.OrdinalIgnoreCase))
            .Select(report => report with
            {
                Summary = MeasurementResultContract.IsMeasurementNode(report.NodeType)
                    ? report.Summary
                    : new Dictionary<string, object?>(),
                Inputs = null,
                Outputs = null,
            })
            .ToArray();

        return new ProductionOperatorTrace(
            record.RunId, record.StartedAt, record.Disposition, record.ExecutionStatus, record.TotalDurationMs,
            hasPreview, previewWidth, previewHeight, operatorReports, overlays);
    }

    private static int ConsecutiveNg(IReadOnlyList<RunTraceRecord> recent)
    {
        var count = 0;
        foreach (var item in recent)
        {
            if (!string.Equals(item.Disposition, "NG", StringComparison.OrdinalIgnoreCase)) break;
            count++;
        }
        return count;
    }

    internal static IReadOnlyList<ProductionRecipeDependencyCheck> BuildDependencyChecks(
        RuntimeDependencyManifest manifest, IReadOnlyList<RuntimeDependencyDrift> drifts)
    {
        ProductionRecipeDependencyCheck Check(string category, int count, params string[] driftKinds)
            => new(category, count, !drifts.Any(d => driftKinds.Contains(d.Kind, StringComparer.OrdinalIgnoreCase)),
                drifts.Where(d => driftKinds.Contains(d.Kind, StringComparer.OrdinalIgnoreCase)).ToArray());

        return
        [
            Check("Camera", manifest.Cameras.Count, "Camera", "CameraHardware"),
            Check("Calibration", manifest.Calibrations.Count, "Calibration"),
            Check("ModelAsset", manifest.ModelAssets?.Count ?? 0, "ModelAsset"),
            Check("Device", manifest.Devices.Count, "Device", "DeviceHardware"),
            Check("Robot", manifest.Robots.Count, "Robot", "RobotHardware"),
            Check("Plugin", manifest.Plugins.Count, "Plugin"),
            Check("WorkflowModule", manifest.Modules?.Count ?? 0, "WorkflowModule"),
            Check("Engine", 1, "Engine", "ManifestSchema", "Manifest")
        ];
    }

    private static ProductionInferenceStatus InferenceStatus()
    {
        try
        {
            var registry = AlgorithmPackageRegistry.Default;
            if (registry.TryGetBackend<IOnnxInferenceBackend>(AlgorithmPackageIds.Onnx, out var onnx))
                return new ProductionInferenceStatus(
                    "ONNX Runtime", onnx!.GetVersionString(), true, "Inference backend loaded.");
            return new ProductionInferenceStatus(
                "ONNX Runtime", "unavailable", false,
                "ONNX Runtime package is not loaded; inference nodes are unavailable.");
        }
        catch (Exception ex)
        {
            // 推理设备状态读取失败不应让整个操作台不可用；
            // 把原因显示在设备区，工程师可据此处置。
            return new ProductionInferenceStatus(
                "ONNX Runtime", "unavailable", false, $"Inference status read failed: {ex.Message}");
        }
    }

    private static string TraceSourceOf(string? stationId)
        => ProductionRuntimeStationIds.IsDefault(stationId)
            ? "ProductionRuntime"
            : $"ProductionRuntime:{ProductionRuntimeStationIds.Normalize(stationId)}";

    private static string? AlarmSourceOf(string? stationId)
        => ProductionRuntimeStationIds.IsDefault(stationId)
            ? null
            : $"ProductionRuntime:{ProductionRuntimeStationIds.Normalize(stationId)}";
}