using VisionStudio.Engine;

namespace VisionStudio.Api;

/// <summary>当前连续 NG 段内的同类型缺陷计数（2026-12-22 生产控制台一致性）。</summary>
public sealed record ProductionConsecutiveDefect(string DefectType, long Count);

/// <summary>一段连续 NG 被非 NG 结果终止时的恢复记录。</summary>
public sealed record ProductionNgRecoveryRecord(
    long PreviousConsecutiveNg,
    string? LastNgRunId,
    string? RecoveredByRunId,
    string RecoveredByDisposition,
    DateTimeOffset RecoveredAt);

/// <summary>一次周期结果对连续计数器的副作用，供运行时决定报警/停机（纯数据，便于测试）。</summary>
public sealed record ProductionStreakUpdate(
    bool NgWarningRaised = false,
    bool NgWarningCleared = false,
    bool ErrorWarningRaised = false,
    bool ErrorWarningCleared = false,
    bool NgStopRequested = false,
    bool NgRecovered = false);

/// <summary>连续计数器的不可变快照。</summary>
public sealed record ProductionStreakSnapshot(
    long ConsecutiveNg,
    long MaxConsecutiveNg,
    long ConsecutiveErrorCount,
    DateTimeOffset? LastOkAt,
    DateTimeOffset? LastNgAt,
    bool ConsecutiveNgWarning,
    bool ConsecutiveNgStopRequested,
    string? ConsecutiveNgStopReason,
    IReadOnlyList<ProductionConsecutiveDefect> ConsecutiveDefects,
    ProductionNgRecoveryRecord? LastNgRecovery);

/// <summary>
/// 生产运行状态的连续计数与连续缺陷统计（独立于最近 50 条追溯记录）。
/// 运行循环在 _stateSync 锁内调用，因此内部无需再加锁；本类只做确定性计数与阈值判定，
/// 报警与停机状态迁移留给 <see cref="ProductionStationRuntime"/> 统一执行。
/// </summary>
public sealed class ProductionStreakTracker
{
    private long _consecutiveNg;
    private long _maxConsecutiveNg;
    private long _consecutiveError;
    private DateTimeOffset? _lastOkAt;
    private DateTimeOffset? _lastNgAt;
    private bool _ngWarning;
    private bool _stopRequested;
    private bool _errorWarning;
    private string? _stopReason;
    private string? _lastNgRunId;
    private ProductionNgRecoveryRecord? _lastRecovery;
    private readonly Dictionary<string, long> _defects = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>新生产会话开始时清零（保持"本班次/本次启动"语义）。</summary>
    public void Reset()
    {
        _consecutiveNg = 0;
        _maxConsecutiveNg = 0;
        _consecutiveError = 0;
        _lastOkAt = null;
        _lastNgAt = null;
        _ngWarning = false;
        _stopRequested = false;
        _errorWarning = false;
        _stopReason = null;
        _lastNgRunId = null;
        _lastRecovery = null;
        _defects.Clear();
    }

    /// <summary>
    /// 记录一次成功执行的周期（处置 OK / NG / REVIEW）。NG 累积连续计数；
    /// 任何非 NG 成功结果都会终止 NG 连续段并恢复预警；任何成功结果都会中断连续异常段。
    /// </summary>
    public ProductionStreakUpdate OnSuccess(
        string disposition,
        string? runId,
        DateTimeOffset at,
        IReadOnlyList<string>? defectTypes,
        ProductionRuntimeConfig config)
    {
        var normalized = (disposition ?? string.Empty).Trim().ToUpperInvariant();
        var isNg = normalized == "NG";
        var isOk = normalized == "OK";
        var ngWarningRaised = false;
        var ngWarningCleared = false;
        var errorWarningCleared = false;
        var ngStopRequested = false;
        var ngRecovered = false;

        if (_consecutiveError > 0 || _errorWarning)
        {
            _consecutiveError = 0;
            if (_errorWarning) { _errorWarning = false; errorWarningCleared = true; }
        }

        if (isNg)
        {
            _lastNgAt = at;
            _lastNgRunId = runId;
            _consecutiveNg++;
            _maxConsecutiveNg = Math.Max(_maxConsecutiveNg, _consecutiveNg);
            if (defectTypes is { Count: > 0 })
            {
                foreach (var defectType in defectTypes)
                {
                    var key = (defectType ?? string.Empty).Trim();
                    if (key.Length == 0) continue;
                    _defects[key] = _defects.TryGetValue(key, out var count) ? count + 1 : 1;
                }
            }

            if (config.ConsecutiveNgWarningThreshold > 0
                && _consecutiveNg >= config.ConsecutiveNgWarningThreshold
                && !_ngWarning)
            {
                _ngWarning = true;
                ngWarningRaised = true;
            }

            if (config.ConsecutiveNgStopThreshold > 0
                && _consecutiveNg >= config.ConsecutiveNgStopThreshold
                && !_stopRequested)
            {
                _stopRequested = true;
                _stopReason =
                    $"Consecutive NG count {_consecutiveNg} reached configured stop threshold {config.ConsecutiveNgStopThreshold} (run {runId ?? "unknown"}).";
                ngStopRequested = true;
            }
        }
        else
        {
            if (_consecutiveNg > 0 || _ngWarning)
            {
                if (_consecutiveNg > 0)
                {
                    _lastRecovery = new ProductionNgRecoveryRecord(
                        _consecutiveNg, _lastNgRunId, runId, normalized, at);
                    ngRecovered = true;
                }
                _consecutiveNg = 0;
                _defects.Clear();
                if (_ngWarning) { _ngWarning = false; ngWarningCleared = true; }
            }
            if (isOk) _lastOkAt = at;
        }

        return new ProductionStreakUpdate(
            NgWarningRaised: ngWarningRaised,
            NgWarningCleared: ngWarningCleared,
            ErrorWarningCleared: errorWarningCleared,
            NgStopRequested: ngStopRequested,
            NgRecovered: ngRecovered);
    }

    /// <summary>记录一次失败周期（ERROR）：累计连续异常；失败结果不是 NG，会中断 NG 连续段。</summary>
    public ProductionStreakUpdate OnError(DateTimeOffset at, ProductionRuntimeConfig config)
    {
        var ngWarningCleared = false;
        var errorWarningRaised = false;

        if (_consecutiveNg > 0 || _ngWarning)
        {
            _consecutiveNg = 0;
            _defects.Clear();
            if (_ngWarning) { _ngWarning = false; ngWarningCleared = true; }
        }

        _consecutiveError++;
        if (config.ConsecutiveErrorWarningThreshold > 0
            && _consecutiveError >= config.ConsecutiveErrorWarningThreshold
            && !_errorWarning)
        {
            _errorWarning = true;
            errorWarningRaised = true;
        }

        return new ProductionStreakUpdate(
            NgWarningCleared: ngWarningCleared,
            ErrorWarningRaised: errorWarningRaised);
    }

    public long ConsecutiveNg => _consecutiveNg;
    public long MaxConsecutiveNg => _maxConsecutiveNg;
    public long ConsecutiveErrorCount => _consecutiveError;
    public DateTimeOffset? LastOkAt => _lastOkAt;
    public DateTimeOffset? LastNgAt => _lastNgAt;
    public bool ConsecutiveNgWarning => _ngWarning;
    public bool ConsecutiveNgStopRequested => _stopRequested;
    public string? ConsecutiveNgStopReason => _stopReason;
    public ProductionNgRecoveryRecord? LastNgRecovery => _lastRecovery;

    public ProductionStreakSnapshot Snapshot()
    {
        var defects = _defects
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new ProductionConsecutiveDefect(pair.Key, pair.Value))
            .ToArray();
        return new ProductionStreakSnapshot(
            _consecutiveNg,
            _maxConsecutiveNg,
            _consecutiveError,
            _lastOkAt,
            _lastNgAt,
            _ngWarning,
            _stopRequested,
            _stopReason,
            defects,
            _lastRecovery);
    }
}

/// <summary>从运行结果提取缺陷类型与产品条码（纯函数，供连续缺陷统计与周期身份使用）。</summary>
public static class ProductionResultFacts
{
    private static readonly HashSet<string> NonDefectMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "unknown", "ok", "pass", "passed", "ng", "fail", "failed", ""
    };

    public static IReadOnlyList<string> DefectTypes(WorkflowRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var report in result.NodeReports)
        {
            var defectNode = report.NodeType.StartsWith("defect.", StringComparison.OrdinalIgnoreCase);
            if (!defectNode) continue;
            var classified = ReadText(report.Summary, "defectType")
                ?? ReadText(report.Summary, "className")
                ?? ReadText(report.Summary, "defectClass");
            if (!string.IsNullOrWhiteSpace(classified) && !NonDefectMarkers.Contains(classified.Trim()))
                types.Add(classified.Trim());
            else if (!NonDefectMarkers.Contains(report.NodeType.Trim()))
                types.Add(report.NodeType.Trim().ToLowerInvariant());
        }
        return types.ToArray();
    }

    public static string? ProductSn(WorkflowRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        foreach (var report in result.NodeReports)
        {
            var value = ReadText(report.Summary, "productSn")
                ?? ReadText(report.Summary, "productSN")
                ?? ReadText(report.Summary, "sn")
                ?? ReadText(report.Summary, "serialNumber")
                ?? ReadText(report.Summary, "barcodeText")
                ?? ReadText(report.Summary, "barcode");
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return null;
    }

    public static IReadOnlyList<string> DefectTypes(IReadOnlyList<NodeRunReport>? reports)
    {
        if (reports is null || reports.Count == 0) return [];
        return DefectTypes(new WorkflowRunResult("trace-only", true, 0, false, 0, 0, reports, [], null));
    }

    public static string? DefectTypeOf(NodeRunReport report)
    {
        if (!report.NodeType.StartsWith("defect.", StringComparison.OrdinalIgnoreCase)) return null;
        var classified = ReadText(report.Summary, "defectType")
            ?? ReadText(report.Summary, "className")
            ?? ReadText(report.Summary, "defectClass");
        if (!string.IsNullOrWhiteSpace(classified) && !NonDefectMarkers.Contains(classified.Trim()))
            return classified.Trim();
        return NonDefectMarkers.Contains(report.NodeType.Trim()) ? null : report.NodeType.Trim().ToLowerInvariant();
    }

    private static string? ReadText(IReadOnlyDictionary<string, object?>? summary, string key)
    {
        if (summary is null || !summary.TryGetValue(key, out var raw) || raw is null) return null;
        return raw switch
        {
            string text => text.Trim(),
            System.Text.Json.JsonElement element => element.ValueKind == System.Text.Json.JsonValueKind.String
                ? element.GetString()?.Trim()
                : element.ToString().Trim(),
            _ => Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture)?.Trim()
        };
    }
}
