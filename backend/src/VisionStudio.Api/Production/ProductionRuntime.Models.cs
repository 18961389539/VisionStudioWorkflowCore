using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api;

public enum ProductionRuntimeState
{
    Stopped,
    Starting,
    Running,
    Recovering,
    Stopping,
    Faulted
}

public enum ProductionTriggerMode
{
    Continuous,
    ExternalSignal
}

public sealed record DefectEvidencePayload(
    double[] Bbox,
    string? Mask = null);

public sealed record DefectProductionResult(
    string Result,
    string DefectType,
    double Confidence,
    double Threshold,
    string ThresholdVersion,
    string ModelVersion,
    string? TrainingSetVersion,
    string SampleId,
    string SampleSource,
    bool ReviewRequired,
    bool HardSample,
    DefectEvidencePayload Evidence);

public sealed record ProductionStationResultSnapshot(
    string StationId,
    string RunId,
    string? JobId,
    int? JobVersion,
    bool Success,
    string Disposition,
    double DurationMs,
    DateTimeOffset CompletedAt,
    string? Error = null,
    /// <summary>本次生产会话标识（每次 Start 重新生成，用于隔离重复启动前的旧结果）。</summary>
    string? SessionId = null,
    /// <summary>检测周期编号（工位 + 会话 + 周期序号）。</summary>
    string? CycleId = null,
    /// <summary>图像采集编号，与周期/图片一一绑定。</summary>
    string? CaptureId = null,
    /// <summary>从节点摘要提取到的产品条码（可选）。</summary>
    string? ProductSn = null,
    /// <summary>PLC请求 → 工站周期 → 相机真实帧 → 视觉运行 → 结果发布 → PLC确认完整追溯链。</summary>
    VisionStudio.Engine.Device.ProductionCycleTraceLink? TraceLink = null,
    /// <summary>结构化缺陷检测结果（含模型/阈值/样本/复核/难例/证据，满足可追溯与不退化为纯 OK/NG）。</summary>
    DefectProductionResult? DefectResult = null);

/// <summary>连续 NG 报警/计数的恢复策略。</summary>
public enum ProductionNgRecoveryPolicy
{
    /// <summary>只有明确 OK 才恢复连续 NG 计数并清除报警；REVIEW/UNKNOWN 等保持原计数。</summary>
    OnlyOk = 0,
    /// <summary>连续指定数量 OK 后才恢复。</summary>
    ConsecutiveOk = 1,
    /// <summary>需要工程师手动确认恢复（自动周期不清除计数与报警）。</summary>
    ManualReset = 2,
    /// <summary>REVIEW/UNKNOWN 等未判定结果保持原计数，明确 OK 才恢复。</summary>
    IgnoreUnjudged = 3,
    /// <summary>未判定结果按异常处理（累计连续异常，同时保持连续 NG 计数）。</summary>
    FailClosed = 4
}

public sealed record ProductionRuntimeConfig(
    string? JobId = null,
    bool AutoStart = false,
    int CycleDelayMs = 25,
    int MaxCycleMs = 15000,
    int MaxConsecutiveFailures = 3,
    bool AutoRecover = true,
    int RecoveryDelayMs = 1000,
    int StopTimeoutMs = 5000,
    bool PtpDriftGuardEnabled = true,
    int PtpGuardWindowRuns = 20,
    int PtpGuardMinimumEvidenceRuns = 5,
    double PtpGuardMinimumReadyRate = 0.99,
    int PtpGuardCheckEveryCycles = 10,
    bool PtpGuardFaultOnMasterClockChange = true,
    bool SynchronizationHealthGuardEnabled = true,
    int SynchronizationGuardWindowRuns = 20,
    int SynchronizationGuardMinimumEvidenceRuns = 5,
    double SynchronizationGuardMaximumFailureRate = 0.05,
    double SynchronizationGuardMaximumFrameTimeoutRate = 0.05,
    int SynchronizationGuardMaxConsecutiveFailures = 2,
    int SynchronizationGuardMaxConsecutiveSkewViolations = 3,
    double SynchronizationGuardMaximumNativeFrameLossRate = 0.005,
    long SynchronizationGuardMaximumBufferUnderruns = 0,
    long SynchronizationGuardMaximumResynchronizations = 0,
    double SynchronizationGuardMaximumSequenceGapRate = 0.01,
    int SynchronizationGuardCheckEveryCycles = 5,
    int SynchronizationGuardUnhealthyChecksToFault = 2,
    int SynchronizationGuardHealthyChecksToRecover = 3,
    int SynchronizationGuardRecoveryTimeoutMs = 30000,
    /// <summary>同一故障事件内允许的自动恢复总次数：耗尽后锁定 Faulted，需人工核对与恢复。</summary>
    int MaxRecoveryAttempts = 3,
    ProductionTriggerMode TriggerMode = ProductionTriggerMode.Continuous,
    int TriggerTimeoutMs = 30000,
    /// <summary>连续 NG 预警阈值（0 = 关闭预警）。达到后产生 PROD-CONSECUTIVE-NG 报警。</summary>
    int ConsecutiveNgWarningThreshold = 5,
    /// <summary>连续 NG 停机阈值（0 = 关闭自动停机请求，由现场工程师显式配置）。达到后请求停机并锁定 Faulted。</summary>
    int ConsecutiveNgStopThreshold = 0,
    /// <summary>连续异常（ERROR）执行预警阈值（0 = 关闭预警）。达到后产生 PROD-CONSECUTIVE-ERROR 报警。</summary>
    int ConsecutiveErrorWarningThreshold = 3)
{
    /// <summary>周期级实时与资源边界。为空时使用宿主 <c>Production:Realtime</c>。</summary>
    public RealtimeResourcePolicy? Realtime { get; init; }

    /// <summary>连续 NG 报警与计数的恢复策略（默认 OnlyOk，避免 REVIEW/UNKNOWN 中断统计）。</summary>
    public ProductionNgRecoveryPolicy NgRecoveryPolicy { get; init; } = ProductionNgRecoveryPolicy.OnlyOk;

    /// <summary>当 <see cref="NgRecoveryPolicy"/> 为 ConsecutiveOk 时，恢复所需的连续 OK 数量。</summary>
    public int ConsecutiveOkRecoveryCount { get; init; } = 1;

    /// <summary>旧配置升级时未显式指定恢复策略，提示工程师确认。</summary>
    public bool RequiresRecoveryPolicyConfirmation { get; init; } = false;

    /// <summary>
    /// 是否允许生产工程使用未批准的 Experimental 节点（默认 false，仅管理员可显式开启）。
    /// </summary>
    public bool AllowUnapprovedNodesInProduction { get; init; } = false;

    /// <summary>可选覆盖：单批次丢帧/拒帧数告警阈值（null = 使用宿主默认，0 = 关闭计数告警）。</summary>
    public long? FrameDropCountThreshold { get; init; }

    /// <summary>可选覆盖：单批次丢帧率告警阈值（0..1，null = 使用宿主默认，0 = 关闭率值告警）。</summary>
    public double? FrameDropRateThreshold { get; init; }
}

public sealed record ProductionRuntimeStatus(
    ProductionRuntimeState State,
    string? JobId,
    int? LockedJobVersion,
    string? LockedWorkflowHash,
    string? LockedDependencyManifestHash,
    DateTimeOffset? StartedAt,
    DateTimeOffset? LastCycleAt,
    string? CurrentRunId,
    long CycleCount,
    long OkCount,
    long NgCount,
    long ErrorCount,
    int ConsecutiveFailures,
    long WatchdogTrips,
    double LastDurationMs,
    string? LastDisposition,
    string? LastError,
    bool ProductionLocked,
    ProductionPtpGuardSnapshot? PtpGuard,
    ProductionSynchronizationGuardSnapshot? SynchronizationGuard,
    int PendingTraceCount = 0,
    int TraceQueueCapacity = 8,
    /// <summary>当前故障事件内已消耗的自动恢复次数（成功后清零）。</summary>
    int RecoveryAttempts = 0,
    /// <summary>锁定快照的工作流是否引用设备（PLC）/机器人：含设备副作用的失败不允许自动重跑。</summary>
    bool HasDeviceSideEffects = false,
    string? StatusEpoch = null,
    long StatusVersion = 0,
    long ConsecutiveNgCount = 0,
    long MaxConsecutiveNgCount = 0,
    long ConsecutiveErrorCount = 0,
    DateTimeOffset? LastOkAt = null,
    DateTimeOffset? LastNgAt = null,
    bool ConsecutiveNgWarning = false,
    bool ConsecutiveNgStopRequested = false,
    string? ConsecutiveNgStopReason = null,
    IReadOnlyList<ProductionConsecutiveDefect>? ConsecutiveDefects = null,
    ProductionNgRecoveryRecord? LastNgRecovery = null,
    string? SessionId = null,
    long ReviewCount = 0,
    long UnknownCount = 0,
    long SkippedCount = 0,
    long CancelledCount = 0,
    VisionStudio.Abstractions.QualityMetricsSummary? QualityMetrics = null,
    IReadOnlyDictionary<string, long>? ConsecutiveSameDefectCount = null,
    IReadOnlyDictionary<string, long>? DefectCountInCurrentNgStreak = null,
    IReadOnlyDictionary<string, long>? DefectCountInLast100Cycles = null,
    IReadOnlyDictionary<string, long>? DefectCountInLast10Minutes = null,
    string? BatchId = null,
    long FrameDropCount = 0,
    double FrameDropRate = 0.0);

public sealed record ProductionStationRuntimeStatus(
    string StationId,
    ProductionRuntimeState State,
    string? JobId,
    int? LockedJobVersion,
    string? LockedWorkflowHash,
    string? LockedDependencyManifestHash,
    DateTimeOffset? StartedAt,
    DateTimeOffset? LastCycleAt,
    string? CurrentRunId,
    long CycleCount,
    long OkCount,
    long NgCount,
    long ErrorCount,
    int ConsecutiveFailures,
    long WatchdogTrips,
    double LastDurationMs,
    string? LastDisposition,
    string? LastError,
    bool ProductionLocked,
    ProductionPtpGuardSnapshot? PtpGuard,
    ProductionSynchronizationGuardSnapshot? SynchronizationGuard,
    int PendingTraceCount = 0,
    int TraceQueueCapacity = 8,
    int RecoveryAttempts = 0,
    bool HasDeviceSideEffects = false,
    string? StatusEpoch = null,
    long StatusVersion = 0,
    long ConsecutiveNgCount = 0,
    long MaxConsecutiveNgCount = 0,
    long ConsecutiveErrorCount = 0,
    DateTimeOffset? LastOkAt = null,
    DateTimeOffset? LastNgAt = null,
    bool ConsecutiveNgWarning = false,
    bool ConsecutiveNgStopRequested = false,
    string? ConsecutiveNgStopReason = null,
    IReadOnlyList<ProductionConsecutiveDefect>? ConsecutiveDefects = null,
    ProductionNgRecoveryRecord? LastNgRecovery = null,
    string? SessionId = null,
    long ReviewCount = 0,
    long UnknownCount = 0,
    long SkippedCount = 0,
    long CancelledCount = 0,
    VisionStudio.Abstractions.QualityMetricsSummary? QualityMetrics = null,
    IReadOnlyDictionary<string, long>? ConsecutiveSameDefectCount = null,
    IReadOnlyDictionary<string, long>? DefectCountInCurrentNgStreak = null,
    IReadOnlyDictionary<string, long>? DefectCountInLast100Cycles = null,
    IReadOnlyDictionary<string, long>? DefectCountInLast10Minutes = null,
    string? BatchId = null,
    long FrameDropCount = 0,
    double FrameDropRate = 0.0)
{
    public static ProductionStationRuntimeStatus From(string stationId, ProductionRuntimeStatus status) => new(
        stationId,
        status.State,
        status.JobId,
        status.LockedJobVersion,
        status.LockedWorkflowHash,
        status.LockedDependencyManifestHash,
        status.StartedAt,
        status.LastCycleAt,
        status.CurrentRunId,
        status.CycleCount,
        status.OkCount,
        status.NgCount,
        status.ErrorCount,
        status.ConsecutiveFailures,
        status.WatchdogTrips,
        status.LastDurationMs,
        status.LastDisposition,
        status.LastError,
        status.ProductionLocked,
        status.PtpGuard,
        status.SynchronizationGuard,
        status.PendingTraceCount,
        status.TraceQueueCapacity,
        status.RecoveryAttempts,
        status.HasDeviceSideEffects,
        status.StatusEpoch,
        status.StatusVersion,
        status.ConsecutiveNgCount,
        status.MaxConsecutiveNgCount,
        status.ConsecutiveErrorCount,
        status.LastOkAt,
        status.LastNgAt,
        status.ConsecutiveNgWarning,
        status.ConsecutiveNgStopRequested,
        status.ConsecutiveNgStopReason,
        status.ConsecutiveDefects,
        status.LastNgRecovery,
        status.SessionId,
        status.ReviewCount,
        status.UnknownCount,
        status.SkippedCount,
        status.CancelledCount,
        status.QualityMetrics,
        status.ConsecutiveSameDefectCount,
        status.DefectCountInCurrentNgStreak,
        status.DefectCountInLast100Cycles,
        status.DefectCountInLast10Minutes,
        status.BatchId,
        status.FrameDropCount,
        status.FrameDropRate);
}

public static class ProductionRuntimeStationIds
{
    public const string DefaultStationId = "default";

    public static bool IsDefault(string? stationId) =>
        string.IsNullOrWhiteSpace(stationId) ||
        string.Equals(stationId.Trim(), DefaultStationId, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? stationId)
    {
        if (string.IsNullOrWhiteSpace(stationId)) return DefaultStationId;
        var trimmed = stationId.Trim();
        if (string.Equals(trimmed, DefaultStationId, StringComparison.OrdinalIgnoreCase))
            return DefaultStationId;
        if (!ProductionFleetOptions.IsStationId(trimmed))
            throw new ApiValidationException(
                "StationId must be 1..64 ASCII letters, digits, '-' or '_'.");
        return trimmed;
    }

    public static string? NormalizeOptional(string? stationId)
    {
        var normalized = Normalize(stationId);
        return string.Equals(normalized, DefaultStationId, StringComparison.Ordinal) ? null : normalized;
    }
}

public sealed record ProductionStartRequest(string? JobId = null, string? BatchId = null);
public sealed record DeviceActionResolutionRequest(
    string RunId,
    string ManifestHash,
    IReadOnlyList<string> DeviceIds,
    IReadOnlyList<string> RobotIds,
    string Reason,
    string Evidence,
    string DeviceIdentityEvidence,
    /// <summary>F03：要核对的手动/临时运行动作意图（runId）——与生产意图二选一。</summary>
    string? ManualIntentId = null,
    /// <summary>R02（2026-10-11 复审）：生产核对同样必须指认原相机清单（与耐久安全状态精确匹配）。</summary>
    IReadOnlyList<string>? CameraIds = null);
public sealed record ProductionDeviceActionPendingState(
    string? RunId,
    string? ManifestHash,
    IReadOnlyList<string> DeviceIds,
    IReadOnlyList<string> RobotIds,
    IReadOnlyDictionary<string, string> DeviceFingerprints,
    DeviceActionSafetyPhase Phase,
    DateTimeOffset? SetAt,
    string? Reason,
    bool Unreadable,
    /// <summary>R02：动作时锁定的相机清单（旧记录缺省为空）。</summary>
    IReadOnlyList<string>? CameraIds = null);

public sealed class ProductionRuntimeConfigStore
{
    /// <summary>
    /// R3-05（2026-10-13 R3 审查）：自动恢复预算的上限。0 = 不自动恢复（失败立即 Faulted 等人工），
    /// 上限 100——配合 RecoveryDelayMs 的最大值仍让"有限重试"的等待时长可控；负数与极大值是
    /// 未定义语义（负数立即耗尽预算、极大值让约束失效），保存与读取都必须收敛到 [0, 100]。
    /// </summary>
    public const int MaxRecoveryAttemptsLimit = 100;

    private readonly string _dir;
    private readonly string _path;
    private readonly string? _stationId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public ProductionRuntimeConfigStore(IWebHostEnvironment env, IConfiguration? configuration = null)
        : this(env, configuration, stationId: null)
    {
    }

    public ProductionRuntimeConfigStore(IWebHostEnvironment env, IConfiguration? configuration, string? stationId)
    {
        _stationId = ProductionRuntimeStationIds.NormalizeOptional(stationId);
        _dir = Path.Combine(VisionStudioDataRoot.Resolve(env.ContentRootPath, configuration), "production");
        Directory.CreateDirectory(_dir);
        _path = _stationId is null
            ? Path.Combine(_dir, "runtime.json")
            : Path.Combine(_dir, $"runtime.{_stationId}.json");
    }

    public string StationId => _stationId ?? ProductionRuntimeStationIds.DefaultStationId;

    public static IReadOnlyList<string> DiscoverStationIds(IWebHostEnvironment env, IConfiguration? configuration = null)
    {
        var dir = Path.Combine(VisionStudioDataRoot.Resolve(env.ContentRootPath, configuration), "production");
        if (!Directory.Exists(dir)) return [];
        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in new[] { "runtime.*.json", "device-action-safety.*.json" })
        {
            var prefix = pattern.StartsWith("runtime.", StringComparison.Ordinal) ? "runtime." : "device-action-safety.";
            foreach (var file in Directory.GetFiles(dir, pattern))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var id = name[prefix.Length..];
                if (ProductionFleetOptions.IsStationId(id) &&
                    !string.Equals(id, ProductionRuntimeStationIds.DefaultStationId, StringComparison.OrdinalIgnoreCase))
                {
                    discovered.Add(id);
                }
            }
        }
        return discovered.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task DeleteAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (File.Exists(_path)) File.Delete(_path);
        }
        finally { _gate.Release(); }
    }

    public async Task<ProductionRuntimeConfig> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await ReadAsync(ct); }
        finally { _gate.Release(); }
    }

    private async Task<ProductionRuntimeConfig> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(_path)) return new ProductionRuntimeConfig();
        await using var stream = File.OpenRead(_path);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var config = JsonSerializer.Deserialize<ProductionRuntimeConfig>(document.RootElement.GetRawText(), _json) ?? new ProductionRuntimeConfig();
        var defaults = new ProductionRuntimeConfig();
        if (!HasProperty(document.RootElement, "ptpDriftGuardEnabled"))
        {
            config = config with
            {
                PtpDriftGuardEnabled = defaults.PtpDriftGuardEnabled,
                PtpGuardWindowRuns = defaults.PtpGuardWindowRuns,
                PtpGuardMinimumEvidenceRuns = defaults.PtpGuardMinimumEvidenceRuns,
                PtpGuardMinimumReadyRate = defaults.PtpGuardMinimumReadyRate,
                PtpGuardCheckEveryCycles = defaults.PtpGuardCheckEveryCycles,
                PtpGuardFaultOnMasterClockChange = defaults.PtpGuardFaultOnMasterClockChange
            };
        }
        if (!HasProperty(document.RootElement, "synchronizationHealthGuardEnabled"))
        {
            config = config with
            {
                SynchronizationHealthGuardEnabled = defaults.SynchronizationHealthGuardEnabled,
                SynchronizationGuardWindowRuns = defaults.SynchronizationGuardWindowRuns,
                SynchronizationGuardMinimumEvidenceRuns = defaults.SynchronizationGuardMinimumEvidenceRuns,
                SynchronizationGuardMaximumFailureRate = defaults.SynchronizationGuardMaximumFailureRate,
                SynchronizationGuardMaximumFrameTimeoutRate = defaults.SynchronizationGuardMaximumFrameTimeoutRate,
                SynchronizationGuardMaxConsecutiveFailures = defaults.SynchronizationGuardMaxConsecutiveFailures,
                SynchronizationGuardMaxConsecutiveSkewViolations = defaults.SynchronizationGuardMaxConsecutiveSkewViolations,
                SynchronizationGuardMaximumNativeFrameLossRate = defaults.SynchronizationGuardMaximumNativeFrameLossRate,
                SynchronizationGuardMaximumBufferUnderruns = defaults.SynchronizationGuardMaximumBufferUnderruns,
                SynchronizationGuardMaximumResynchronizations = defaults.SynchronizationGuardMaximumResynchronizations,
                SynchronizationGuardMaximumSequenceGapRate = defaults.SynchronizationGuardMaximumSequenceGapRate,
                SynchronizationGuardCheckEveryCycles = defaults.SynchronizationGuardCheckEveryCycles,
                SynchronizationGuardUnhealthyChecksToFault = defaults.SynchronizationGuardUnhealthyChecksToFault,
                SynchronizationGuardHealthyChecksToRecover = defaults.SynchronizationGuardHealthyChecksToRecover,
                SynchronizationGuardRecoveryTimeoutMs = defaults.SynchronizationGuardRecoveryTimeoutMs
            };
        }
        else if (!HasProperty(document.RootElement, "synchronizationGuardMaximumNativeFrameLossRate"))
        {
            // V0.44 already has the synchronization guard but predates vendor-native transport thresholds.
            // Apply V0.45 defaults explicitly instead of depending on constructor missing-parameter behavior.
            config = config with
            {
                SynchronizationGuardMaximumNativeFrameLossRate = defaults.SynchronizationGuardMaximumNativeFrameLossRate,
                SynchronizationGuardMaximumBufferUnderruns = defaults.SynchronizationGuardMaximumBufferUnderruns,
                SynchronizationGuardMaximumResynchronizations = defaults.SynchronizationGuardMaximumResynchronizations
            };
        }
        // R3-05：旧文件可能带着越界的恢复预算（负数立即耗尽预算 / 极大值让"有限重试"失效）——
        // 读取时收敛到合法区间（保存路径严格校验并 400），让运行语义始终受约束。
        if (config.MaxRecoveryAttempts < 0 || config.MaxRecoveryAttempts > MaxRecoveryAttemptsLimit)
            config = config with { MaxRecoveryAttempts = Math.Clamp(config.MaxRecoveryAttempts, 0, MaxRecoveryAttemptsLimit) };
        if (!HasProperty(document.RootElement, "triggerMode"))
        {
            config = config with
            {
                TriggerMode = defaults.TriggerMode,
                TriggerTimeoutMs = defaults.TriggerTimeoutMs
            };
        }
        if (!HasProperty(document.RootElement, "ngRecoveryPolicy"))
        {
            config = config with
            {
                NgRecoveryPolicy = ProductionNgRecoveryPolicy.OnlyOk,
                ConsecutiveOkRecoveryCount = 1,
                RequiresRecoveryPolicyConfirmation = true
            };
        }
        return config;
    }

    internal static string RevisionOf(ProductionRuntimeConfig config)
        => $"\"{Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(config)))}\"";

    public async Task<ProductionRuntimeConfig> SaveAsync(ProductionRuntimeConfig config, CancellationToken ct, string? expectedRevision = null)
    {
        Validate(config);
        await _gate.WaitAsync(ct);
        try
        {
            if (expectedRevision is not null && !string.Equals(expectedRevision, RevisionOf(await ReadAsync(ct)), StringComparison.Ordinal))
                throw new ApiConflictException("Production configuration changed. Reload it and review the changes before saving.");

            var temp = _path + ".tmp";
            await using (var stream = File.Create(temp))
                await JsonSerializer.SerializeAsync(stream, config, _json, ct);
            File.Move(temp, _path, true);
            return config;
        }
        finally { _gate.Release(); }
    }

    private static bool HasProperty(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.EnumerateObject().Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));

    private static void Validate(ProductionRuntimeConfig config)
    {
        if (config.CycleDelayMs < 0 || config.CycleDelayMs > 60000) throw new ApiValidationException("CycleDelayMs must be 0..60000.");
        if (config.MaxCycleMs < 100 || config.MaxCycleMs > 600000) throw new ApiValidationException("MaxCycleMs must be 100..600000.");
        if (config.MaxConsecutiveFailures < 1 || config.MaxConsecutiveFailures > 1000) throw new ApiValidationException("MaxConsecutiveFailures must be 1..1000.");
        // R3-05（2026-10-13 R3 审查）：自动恢复预算此前遗漏范围校验——负数立即耗尽预算、
        // 极大值让"有限重试"失去实际意义（探针实测 -1 与 int.MaxValue 均被 200 保存）。
        // 0 = 不自动恢复（失败立即 Faulted）；上限见 MaxRecoveryAttemptsLimit。
        if (config.MaxRecoveryAttempts < 0 || config.MaxRecoveryAttempts > MaxRecoveryAttemptsLimit)
            throw new ApiValidationException($"MaxRecoveryAttempts must be 0..{MaxRecoveryAttemptsLimit} (0 disables automatic recovery; failures lock Faulted for manual recovery).");
        if (config.RecoveryDelayMs < 0 || config.RecoveryDelayMs > 600000) throw new ApiValidationException("RecoveryDelayMs must be 0..600000.");
        if (config.StopTimeoutMs < 100 || config.StopTimeoutMs > 60000) throw new ApiValidationException("StopTimeoutMs must be 100..60000.");
        if (config.TriggerTimeoutMs < 100 || config.TriggerTimeoutMs > 300000) throw new ApiValidationException("TriggerTimeoutMs must be 100..300000.");
        if (config.PtpGuardWindowRuns < 5 || config.PtpGuardWindowRuns > 500) throw new ApiValidationException("PtpGuardWindowRuns must be 5..500.");
        if (config.PtpGuardMinimumEvidenceRuns < 1 || config.PtpGuardMinimumEvidenceRuns > config.PtpGuardWindowRuns) throw new ApiValidationException("PtpGuardMinimumEvidenceRuns must be 1..PtpGuardWindowRuns.");
        if (config.PtpGuardMinimumReadyRate < 0.5 || config.PtpGuardMinimumReadyRate > 1.0) throw new ApiValidationException("PtpGuardMinimumReadyRate must be 0.5..1.0.");
        if (config.PtpGuardCheckEveryCycles < 1 || config.PtpGuardCheckEveryCycles > 10000) throw new ApiValidationException("PtpGuardCheckEveryCycles must be 1..10000.");
        if (config.SynchronizationGuardWindowRuns < 5 || config.SynchronizationGuardWindowRuns > 500) throw new ApiValidationException("SynchronizationGuardWindowRuns must be 5..500.");
        if (config.SynchronizationGuardMinimumEvidenceRuns < 1 || config.SynchronizationGuardMinimumEvidenceRuns > config.SynchronizationGuardWindowRuns) throw new ApiValidationException("SynchronizationGuardMinimumEvidenceRuns must be 1..SynchronizationGuardWindowRuns.");
        if (config.SynchronizationGuardMaximumFailureRate < 0 || config.SynchronizationGuardMaximumFailureRate > 0.5) throw new ApiValidationException("SynchronizationGuardMaximumFailureRate must be 0..0.5.");
        if (config.SynchronizationGuardMaximumFrameTimeoutRate < 0 || config.SynchronizationGuardMaximumFrameTimeoutRate > 0.5) throw new ApiValidationException("SynchronizationGuardMaximumFrameTimeoutRate must be 0..0.5.");
        if (config.SynchronizationGuardMaxConsecutiveFailures < 1 || config.SynchronizationGuardMaxConsecutiveFailures > 100) throw new ApiValidationException("SynchronizationGuardMaxConsecutiveFailures must be 1..100.");
        if (config.SynchronizationGuardMaxConsecutiveSkewViolations < 1 || config.SynchronizationGuardMaxConsecutiveSkewViolations > 100) throw new ApiValidationException("SynchronizationGuardMaxConsecutiveSkewViolations must be 1..100.");
        if (config.SynchronizationGuardMaximumNativeFrameLossRate < 0 || config.SynchronizationGuardMaximumNativeFrameLossRate > 0.5) throw new ApiValidationException("SynchronizationGuardMaximumNativeFrameLossRate must be 0..0.5.");
        if (config.SynchronizationGuardMaximumBufferUnderruns < 0 || config.SynchronizationGuardMaximumBufferUnderruns > 1_000_000) throw new ApiValidationException("SynchronizationGuardMaximumBufferUnderruns must be 0..1000000.");
        if (config.SynchronizationGuardMaximumResynchronizations < 0 || config.SynchronizationGuardMaximumResynchronizations > 1_000_000) throw new ApiValidationException("SynchronizationGuardMaximumResynchronizations must be 0..1000000.");
        if (config.SynchronizationGuardMaximumSequenceGapRate < 0 || config.SynchronizationGuardMaximumSequenceGapRate > 0.5) throw new ApiValidationException("SynchronizationGuardMaximumSequenceGapRate must be 0..0.5.");
        if (config.SynchronizationGuardCheckEveryCycles < 1 || config.SynchronizationGuardCheckEveryCycles > 10000) throw new ApiValidationException("SynchronizationGuardCheckEveryCycles must be 1..10000.");
        if (config.SynchronizationGuardUnhealthyChecksToFault < 1 || config.SynchronizationGuardUnhealthyChecksToFault > 100) throw new ApiValidationException("SynchronizationGuardUnhealthyChecksToFault must be 1..100.");
        if (config.SynchronizationGuardHealthyChecksToRecover < 1 || config.SynchronizationGuardHealthyChecksToRecover > 100) throw new ApiValidationException("SynchronizationGuardHealthyChecksToRecover must be 1..100.");
        if (config.SynchronizationGuardRecoveryTimeoutMs < 1000 || config.SynchronizationGuardRecoveryTimeoutMs > 600000) throw new ApiValidationException("SynchronizationGuardRecoveryTimeoutMs must be 1000..600000.");
        if (config.ConsecutiveNgWarningThreshold is < 0 or > 1_000_000) throw new ApiValidationException("ConsecutiveNgWarningThreshold must be 0..1000000 (0 disables the warning).");
        if (config.ConsecutiveNgStopThreshold is < 0 or > 1_000_000) throw new ApiValidationException("ConsecutiveNgStopThreshold must be 0..1000000 (0 disables the stop request).");
        if (config.ConsecutiveOkRecoveryCount is < 1 or > 10_000) throw new ApiValidationException("ConsecutiveOkRecoveryCount must be 1..10000.");
        if (!Enum.IsDefined(config.NgRecoveryPolicy)) throw new ApiValidationException("NgRecoveryPolicy is invalid.");
        if (config.ConsecutiveErrorWarningThreshold is < 0 or > 1_000_000) throw new ApiValidationException("ConsecutiveErrorWarningThreshold must be 0..1000000 (0 disables the warning).");
    }
}

