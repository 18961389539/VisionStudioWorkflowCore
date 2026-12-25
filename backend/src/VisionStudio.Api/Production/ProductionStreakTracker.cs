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

public sealed record PersistedProductionStreakState(
    long ConsecutiveNg,
    long MaxConsecutiveNg,
    long ConsecutiveError,
    int ConsecutiveOkForRecovery,
    DateTimeOffset? LastOkAt,
    DateTimeOffset? LastNgAt,
    bool NgWarning,
    bool StopRequested,
    string? StopReason,
    string? LastNgRunId,
    ProductionNgRecoveryRecord? LastRecovery,
    IReadOnlyDictionary<string, long>? Defects,
    IReadOnlyDictionary<string, long>? ConsecutiveSameDefects);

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
    ProductionNgRecoveryRecord? LastNgRecovery,
    IReadOnlyDictionary<string, long>? ConsecutiveSameDefectCount = null,
    IReadOnlyDictionary<string, long>? DefectCountInCurrentNgStreak = null,
    IReadOnlyDictionary<string, long>? DefectCountInLast100Cycles = null,
    IReadOnlyDictionary<string, long>? DefectCountInLast10Minutes = null);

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
    private int _consecutiveOkForRecovery;
    private DateTimeOffset? _lastOkAt;
    private DateTimeOffset? _lastNgAt;
    private bool _ngWarning;
    private bool _stopRequested;
    private bool _errorWarning;
    private string? _stopReason;
    private string? _lastNgRunId;
    private ProductionNgRecoveryRecord? _lastRecovery;
    private readonly Dictionary<string, long> _defects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _consecutiveSameDefects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<IReadOnlyList<string>> _last100Cycles = new(101);
    private readonly Dictionary<string, long> _last100DefectCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(DateTimeOffset At, IReadOnlyList<string> Defects)> _last10MinEvents = new();
    private readonly Dictionary<string, long> _last10MinDefectCounts = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _latestWindowTime;

    /// <summary>新生产会话开始时清零（保持"本班次/本次启动"语义）。</summary>
    public void Reset()
    {
        _consecutiveNg = 0;
        _maxConsecutiveNg = 0;
        _consecutiveError = 0;
        _consecutiveOkForRecovery = 0;
        _lastOkAt = null;
        _lastNgAt = null;
        _ngWarning = false;
        _stopRequested = false;
        _errorWarning = false;
        _stopReason = null;
        _lastNgRunId = null;
        _lastRecovery = null;
        _defects.Clear();
        _consecutiveSameDefects.Clear();
        _last100Cycles.Clear();
        _last100DefectCounts.Clear();
        _last10MinEvents.Clear();
        _last10MinDefectCounts.Clear();
        _latestWindowTime = null;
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
        var parsed = VisionStudio.Abstractions.QualityDispositions.Parse(disposition);
        var normalized = VisionStudio.Abstractions.QualityDispositions.ToWireString(parsed);
        var isNg = parsed == VisionStudio.Abstractions.QualityDisposition.Ng;
        var isOk = parsed == VisionStudio.Abstractions.QualityDisposition.Ok;
        var ngWarningRaised = false;
        var ngWarningCleared = false;
        var errorWarningRaised = false;
        var errorWarningCleared = false;
        var ngStopRequested = false;
        var ngRecovered = false;

        var normalizedDefects = NormalizeDefects(defectTypes);
        RecordSlidingWindows(at, isNg ? normalizedDefects : []);

        if (isNg)
        {
            if (_consecutiveError > 0 || _errorWarning)
            {
                _consecutiveError = 0;
                if (_errorWarning) { _errorWarning = false; errorWarningCleared = true; }
            }

            _consecutiveOkForRecovery = 0;
            _lastNgAt = at;
            _lastNgRunId = runId;
            _consecutiveNg++;
            _maxConsecutiveNg = Math.Max(_maxConsecutiveNg, _consecutiveNg);

            foreach (var key in normalizedDefects)
                _defects[key] = _defects.TryGetValue(key, out var count) ? count + 1 : 1;

            var present = new HashSet<string>(normalizedDefects, StringComparer.OrdinalIgnoreCase);
            foreach (var existingKey in _consecutiveSameDefects.Keys.Where(k => !present.Contains(k)).ToArray())
                _consecutiveSameDefects.Remove(existingKey);
            foreach (var key in present)
                _consecutiveSameDefects[key] = _consecutiveSameDefects.TryGetValue(key, out var c) ? c + 1 : 1;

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
        else if (isOk)
        {
            if (_consecutiveError > 0 || _errorWarning)
            {
                _consecutiveError = 0;
                if (_errorWarning) { _errorWarning = false; errorWarningCleared = true; }
            }

            _lastOkAt = at;
            if (_consecutiveNg > 0 || _ngWarning)
            {
                var shouldRecover = config.NgRecoveryPolicy switch
                {
                    ProductionNgRecoveryPolicy.ManualReset => false,
                    ProductionNgRecoveryPolicy.ConsecutiveOk => ++_consecutiveOkForRecovery >= Math.Max(1, config.ConsecutiveOkRecoveryCount),
                    _ => true // OnlyOk, IgnoreUnjudged, FailClosed: explicit OK recovers immediately
                };

                if (shouldRecover)
                {
                    if (_consecutiveNg > 0)
                    {
                        _lastRecovery = new ProductionNgRecoveryRecord(
                            _consecutiveNg, _lastNgRunId, runId, normalized, at);
                        ngRecovered = true;
                    }
                    _consecutiveNg = 0;
                    _consecutiveOkForRecovery = 0;
                    _defects.Clear();
                    _consecutiveSameDefects.Clear();
                    if (_ngWarning) { _ngWarning = false; ngWarningCleared = true; }
                }
            }
            else
            {
                _consecutiveOkForRecovery = 0;
            }
        }
        else
        {
            // REVIEW / UNKNOWN / SKIPPED / CANCELLED 等非 OK、非 NG 判定：
            // 绝不清除 _consecutiveNg 与 _ngWarning，防止待复核或未知结果中断连续 NG 统计或意外解除报警。
            if (config.NgRecoveryPolicy == ProductionNgRecoveryPolicy.FailClosed)
            {
                _consecutiveError++;
                if (config.ConsecutiveErrorWarningThreshold > 0
                    && _consecutiveError >= config.ConsecutiveErrorWarningThreshold
                    && !_errorWarning)
                {
                    _errorWarning = true;
                    errorWarningRaised = true;
                }
            }
            else if (_consecutiveError > 0 || _errorWarning)
            {
                _consecutiveError = 0;
                if (_errorWarning) { _errorWarning = false; errorWarningCleared = true; }
            }
        }

        return new ProductionStreakUpdate(
            NgWarningRaised: ngWarningRaised,
            NgWarningCleared: ngWarningCleared,
            ErrorWarningRaised: errorWarningRaised,
            ErrorWarningCleared: errorWarningCleared,
            NgStopRequested: ngStopRequested,
            NgRecovered: ngRecovered);
    }

    /// <summary>记录一次失败周期（ERROR）：累计连续异常；执行失败不是明确 OK，不清除连续 NG 计数与报警。</summary>
    public ProductionStreakUpdate OnError(DateTimeOffset at, ProductionRuntimeConfig config)
    {
        var errorWarningRaised = false;

        RecordSlidingWindows(at, []);
        _consecutiveOkForRecovery = 0;

        _consecutiveError++;
        if (config.ConsecutiveErrorWarningThreshold > 0
            && _consecutiveError >= config.ConsecutiveErrorWarningThreshold
            && !_errorWarning)
        {
            _errorWarning = true;
            errorWarningRaised = true;
        }

        return new ProductionStreakUpdate(
            NgWarningCleared: false,
            ErrorWarningRaised: errorWarningRaised);
    }

    /// <summary>工程师手动确认恢复连续 NG 计数与报警。</summary>
    public ProductionStreakUpdate ManualResetNgStreak(string operatorId, string? reason, DateTimeOffset at)
    {
        var hadNg = _consecutiveNg > 0;
        var hadWarning = _ngWarning;
        if (hadNg)
        {
            _lastRecovery = new ProductionNgRecoveryRecord(
                _consecutiveNg,
                _lastNgRunId,
                $"manual:{operatorId}",
                string.IsNullOrWhiteSpace(reason) ? "MANUAL_RESET" : $"MANUAL_RESET:{reason.Trim()}",
                at);
        }

        _consecutiveNg = 0;
        _consecutiveOkForRecovery = 0;
        _defects.Clear();
        _consecutiveSameDefects.Clear();
        _ngWarning = false;
        _stopRequested = false;
        _stopReason = null;

        return new ProductionStreakUpdate(
            NgWarningCleared: hadWarning,
            NgRecovered: hadNg);
    }

    public PersistedProductionStreakState ExportState() => new(
        _consecutiveNg,
        _maxConsecutiveNg,
        _consecutiveError,
        _consecutiveOkForRecovery,
        _lastOkAt,
        _lastNgAt,
        _ngWarning,
        _stopRequested,
        _stopReason,
        _lastNgRunId,
        _lastRecovery,
        new Dictionary<string, long>(_defects, StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, long>(_consecutiveSameDefects, StringComparer.OrdinalIgnoreCase));

    public void RestoreState(PersistedProductionStreakState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _consecutiveNg = state.ConsecutiveNg;
        _maxConsecutiveNg = state.MaxConsecutiveNg;
        _consecutiveError = state.ConsecutiveError;
        _consecutiveOkForRecovery = state.ConsecutiveOkForRecovery;
        _lastOkAt = state.LastOkAt;
        _lastNgAt = state.LastNgAt;
        _ngWarning = state.NgWarning;
        _stopRequested = state.StopRequested;
        _stopReason = state.StopReason;
        _lastNgRunId = state.LastNgRunId;
        _lastRecovery = state.LastRecovery;
        _defects.Clear();
        if (state.Defects is not null)
            foreach (var (k, v) in state.Defects) _defects[k] = v;
        _consecutiveSameDefects.Clear();
        if (state.ConsecutiveSameDefects is not null)
            foreach (var (k, v) in state.ConsecutiveSameDefects) _consecutiveSameDefects[k] = v;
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
            _lastRecovery,
            new Dictionary<string, long>(_consecutiveSameDefects, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, long>(_defects, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, long>(_last100DefectCounts, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, long>(_last10MinDefectCounts, StringComparer.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<string> NormalizeDefects(IReadOnlyList<string>? defectTypes)
    {
        if (defectTypes is not { Count: > 0 }) return [];
        var list = new List<string>(defectTypes.Count);
        foreach (var defectType in defectTypes)
        {
            var key = (defectType ?? string.Empty).Trim();
            if (key.Length > 0) list.Add(key);
        }
        return list;
    }

    private void RecordSlidingWindows(DateTimeOffset at, IReadOnlyList<string> defects)
    {
        var distinct = defects.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        _last100Cycles.Enqueue(distinct);
        foreach (var d in distinct)
            _last100DefectCounts[d] = _last100DefectCounts.TryGetValue(d, out var c) ? c + 1 : 1;
        while (_last100Cycles.Count > 100)
        {
            var evicted = _last100Cycles.Dequeue();
            foreach (var d in evicted)
            {
                if (_last100DefectCounts.TryGetValue(d, out var c))
                {
                    if (c <= 1) _last100DefectCounts.Remove(d);
                    else _last100DefectCounts[d] = c - 1;
                }
            }
        }

        if (_latestWindowTime is null || at > _latestWindowTime.Value)
            _latestWindowTime = at;
        var cutoff = _latestWindowTime.Value - TimeSpan.FromMinutes(10);
        if (distinct.Length > 0 && at >= cutoff)
        {
            _last10MinEvents.Enqueue((at, distinct));
            foreach (var d in distinct)
                _last10MinDefectCounts[d] = _last10MinDefectCounts.TryGetValue(d, out var c) ? c + 1 : 1;
        }
        while (_last10MinEvents.Count > 0 && _last10MinEvents.Peek().At < cutoff)
        {
            var (_, evicted) = _last10MinEvents.Dequeue();
            foreach (var d in evicted)
            {
                if (_last10MinDefectCounts.TryGetValue(d, out var c))
                {
                    if (c <= 1) _last10MinDefectCounts.Remove(d);
                    else _last10MinDefectCounts[d] = c - 1;
                }
            }
        }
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

    public static (string? CameraSerialNumber, long? HardwareFrameId, DateTimeOffset? CaptureTimestamp) CameraProvenance(
        WorkflowRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        string? serial = null;
        long? frameId = null;
        DateTimeOffset? capturedAt = null;
        foreach (var report in result.NodeReports)
        {
            var isCamera = report.NodeType.Equals("image.acquire", StringComparison.OrdinalIgnoreCase)
                || report.NodeType.StartsWith("camera.", StringComparison.OrdinalIgnoreCase);
            if (!isCamera) continue;
            serial ??= ReadText(report.Summary, "cameraSerialNumber")
                ?? ReadText(report.Summary, "serialNumber")
                ?? ReadText(report.Summary, "cameraId");
            if (frameId is null && (report.Summary.TryGetValue("hardwareFrameId", out var rawFrame)
                || report.Summary.TryGetValue("frameId", out rawFrame)))
            {
                if (rawFrame is long l) frameId = l;
                else if (rawFrame is int i) frameId = i;
                else if (rawFrame is string s && long.TryParse(s, out var parsed)) frameId = parsed;
            }
            if (capturedAt is null && report.Summary.TryGetValue("captureTimestamp", out var rawTs))
            {
                if (rawTs is DateTimeOffset dto) capturedAt = dto;
                else if (rawTs is string tsStr && DateTimeOffset.TryParse(tsStr, out var parsedTs)) capturedAt = parsedTs;
            }
        }
        return (serial, frameId, capturedAt);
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

    public static DefectProductionResult? DefectResult(WorkflowRunResult result, string disposition, string captureId)
    {
        ArgumentNullException.ThrowIfNull(result);
        NodeRunReport? defectReport = null;
        foreach (var report in result.NodeReports)
        {
            if (report.NodeType.StartsWith("defect.", StringComparison.OrdinalIgnoreCase)
                || report.Summary.ContainsKey("defectType")
                || report.Summary.ContainsKey("modelVersion"))
            {
                defectReport = report;
                if (report.Summary.TryGetValue("passed", out var p) && p is bool pb && !pb)
                    break;
            }
        }

        if (defectReport is null) return null;
        var s = defectReport.Summary;
        var defectType = DefectTypeOf(defectReport) ?? ReadText(s, "defectType") ?? "none";
        var confidence = ReadDouble(s, "confidence") ?? 0d;
        var threshold = ReadDouble(s, "threshold") ?? 0.5d;
        var thresholdVersion = ReadText(s, "thresholdVersion") ?? "1";
        var modelVersion = ReadText(s, "modelVersion") ?? ReadText(s, "algorithmVersion") ?? "1";
        var trainingSetVersion = ReadText(s, "trainingSetVersion") ?? ReadText(s, "datasetVersion");
        var sampleId = ReadText(s, "sampleId") ?? captureId;
        var sampleSource = ReadText(s, "sampleSource") ?? "production";
        var reviewRequired = ReadBool(s, "reviewRequired") ?? false;
        var hardSample = ReadBool(s, "hardSample") ?? false;

        double[] bbox = [0, 0, 0, 0];
        string? maskRef = ReadText(s, "maskRef");
        if (s.TryGetValue("evidence", out var evObj) && evObj is IReadOnlyDictionary<string, object?> evDict)
        {
            if (evDict.TryGetValue("bbox", out var bVal) && bVal is double[] bArr && bArr.Length == 4)
                bbox = bArr;
            if (maskRef is null && evDict.TryGetValue("mask", out var mVal))
                maskRef = mVal?.ToString();
        }
        else if (s.TryGetValue("diagnosticsJson", out var djObj) && djObj is string djStr && !string.IsNullOrWhiteSpace(djStr))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(djStr);
                if (doc.RootElement.TryGetProperty("evidence", out var evEl))
                {
                    if (evEl.TryGetProperty("bbox", out var bEl) && bEl.ValueKind == System.Text.Json.JsonValueKind.Array && bEl.GetArrayLength() == 4)
                        bbox = [bEl[0].GetDouble(), bEl[1].GetDouble(), bEl[2].GetDouble(), bEl[3].GetDouble()];
                    if (maskRef is null && evEl.TryGetProperty("mask", out var mEl) && mEl.ValueKind == System.Text.Json.JsonValueKind.String)
                        maskRef = mEl.GetString();
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // reason: optional diagnostic JSON evidence; malformed or non-object payloads must not block production result recording.
            }
        }

        return new DefectProductionResult(
            Result: disposition,
            DefectType: defectType,
            Confidence: Math.Round(confidence, 6),
            Threshold: Math.Round(threshold, 6),
            ThresholdVersion: thresholdVersion,
            ModelVersion: modelVersion,
            TrainingSetVersion: trainingSetVersion,
            SampleId: sampleId,
            SampleSource: sampleSource,
            ReviewRequired: reviewRequired,
            HardSample: hardSample,
            Evidence: new DefectEvidencePayload(bbox, maskRef));
    }

    private static double? ReadDouble(IReadOnlyDictionary<string, object?>? summary, string key)
    {
        if (summary is null || !summary.TryGetValue(key, out var raw) || raw is null) return null;
        return raw switch
        {
            double d => double.IsFinite(d) ? d : null,
            float f => float.IsFinite(f) ? f : null,
            int i => i,
            long l => l,
            decimal m => (double)m,
            System.Text.Json.JsonElement el when el.ValueKind == System.Text.Json.JsonValueKind.Number && el.TryGetDouble(out var p) => p,
            _ => double.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null
        };
    }

    private static bool? ReadBool(IReadOnlyDictionary<string, object?>? summary, string key)
    {
        if (summary is null || !summary.TryGetValue(key, out var raw) || raw is null) return null;
        return raw switch
        {
            bool b => b,
            System.Text.Json.JsonElement el when el.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => el.GetBoolean(),
            _ => bool.TryParse(Convert.ToString(raw), out var parsed) ? parsed : null
        };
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
