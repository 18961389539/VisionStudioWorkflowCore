using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 匹配节点统一契约（2026-12-18）。
///
/// 所有模板/形状/特征/轮廓匹配节点共用同一套输出与失败语义：
/// found / score / scoreThreshold / confidence / ambiguity / candidateCount /
/// position / angle / scale / inlierCount / overlap / occlusionRatio /
/// algorithmBackend / reason / candidatesJson / coordinateFrame / unit / diagnosticsJson。
///
/// score 保留算法原生口径，不假装跨算法可比；scoreSemantics 与 confidenceSemantics 写进
/// diagnosticsJson，confidence 统一定义为“高于阈值的归一化余量”，ambiguity 定义为
/// “次优候选分数 / 最优候选分数”。overlap/occlusionRatio/inlierCount 在没有对应物理量的
/// 后端输出 0 并在 diagnosticsJson 中明确写出 not-available / not-applicable。
/// </summary>
internal sealed record MatchingCandidateInfo(
    int Index,
    double X,
    double Y,
    double Angle,
    double Scale,
    double Score,
    bool Accepted,
    string Reason,
    IReadOnlyDictionary<string, object?>? Extra = null);

internal sealed class MatchingContractReport
{
    public required string NodeType { get; init; }
    public required string AlgorithmBackend { get; init; }
    public required string ScoreSemantics { get; init; }
    public required string AmbiguitySemantics { get; init; }
    public required string CandidateCountSemantics { get; init; }
    public required string InlierCountSemantics { get; init; }
    public required string OverlapSemantics { get; init; }
    public required string OcclusionRatioSemantics { get; init; }
    public required double ScoreThreshold { get; init; }
    public required long CandidateCount { get; init; }
    public required long InlierCount { get; init; }
    public required double OcclusionRatio { get; init; }
    public double? SecondBestScore { get; init; }
    public double? Overlap { get; init; }
    public double? ScoreRangeMin { get; init; }
    public double? ScoreRangeMax { get; init; }
    public string? ScoreDirection { get; init; }
    public string? FailureReason { get; init; }
    public IReadOnlyList<MatchingCandidateInfo>? Candidates { get; init; }
    public string? CoordinateFrame { get; init; }
    public string Unit { get; init; } = "px";
    public double ElapsedMs { get; init; }
    public double TimeoutMs { get; init; }
    public double ComputeBudgetMs { get; init; }
    public string? BudgetExceededReason { get; init; }
    public IDictionary<string, object?>? Parameters { get; init; }
    public IDictionary<string, object?>? ExtraDiagnostics { get; init; }
    public int? OverlayCount { get; init; }
    public string? AnnotatedImagePort { get; init; }
    public IDictionary<string, object?>? Capabilities { get; init; }
    public VisionPoint2D? Position { get; init; }
    public double? Angle { get; init; }
    public double? Scale { get; init; }
    public double MinScoreMargin { get; init; } = 0.05;
    public double MaxAmbiguityScore { get; init; } = 0.92;
    public double? CalibratedScore { get; init; }
    public bool? ReleaseBlocked { get; init; }
    public string? Verdict { get; init; }
}

internal static class MatchingContract
{
    public const string Schema = "matching-contract-v1";
    public const int CandidateJsonLimit = 200;

    public const string ConfidenceSemantics =
        "normalized margin above threshold: clamp((score - scoreThreshold) / max(1e-9, 1 - scoreThreshold), 0, 1); 0 when not found";

    public const string UniquenessSemantics =
        "isUnique = found && (secondBestScore <= 0 || (scoreMargin >= minScoreMargin && ambiguityScore <= maxAmbiguityScore)), where scoreMargin = max(0, bestScore - secondBestScore) and ambiguityScore = clamp(secondBestScore / bestScore, 0, 1)";

    internal static void Apply(
        Dictionary<string, VisionValue> outputs,
        Dictionary<string, object?> summary,
        MatchingContractReport report)
    {
        var found = outputs.TryGetValue("found", out var foundValue) && foundValue.Value is bool foundBool && foundBool;
        var score = ReadOutputDouble(outputs, "score");
        if (!double.IsFinite(score)) score = 0d;
        var rangeMin = report.ScoreRangeMin is { } declaredMin && double.IsFinite(declaredMin) ? declaredMin : 0d;
        var rangeMax = report.ScoreRangeMax is { } declaredMax && double.IsFinite(declaredMax) ? declaredMax : 1d;
        if (rangeMax <= rangeMin) { rangeMin = 0d; rangeMax = 1d; }
        var threshold = double.IsFinite(report.ScoreThreshold) ? Math.Clamp(report.ScoreThreshold, rangeMin, rangeMax) : rangeMin;
        var secondBestScore = report.SecondBestScore ?? TryGetDouble(summary, "secondBestScore") ?? 0d;
        if (!double.IsFinite(secondBestScore)) secondBestScore = 0d;
        var ambiguity = ComputeAmbiguity(score, secondBestScore);
        var scoreMargin = found ? Math.Max(0d, score - secondBestScore) : 0d;
        var minScoreMargin = double.IsFinite(report.MinScoreMargin) ? Math.Clamp(report.MinScoreMargin, 0d, 1d) : 0.05d;
        var maxAmbiguityScore = double.IsFinite(report.MaxAmbiguityScore) ? Math.Clamp(report.MaxAmbiguityScore, 0d, 1d) : 0.92d;
        var isUnique = found && (secondBestScore <= 1e-12 || (scoreMargin >= minScoreMargin && ambiguity <= maxAmbiguityScore));
        var confidence = found ? NormalizeMargin(score, threshold, rangeMin, rangeMax) : 0d;
        var reason = found ? "none" : NormalizeFailureReason(report.FailureReason ?? TryGetString(summary, "reason"));
        var coordinateFrame = string.IsNullOrWhiteSpace(report.CoordinateFrame) ? "CurrentImage" : report.CoordinateFrame.Trim();
        var overlap = report.Overlap ?? TryGetDouble(summary, "candidateOverlap") ?? ComputeMaxOverlap(outputs);
        var occlusionRatio = found ? Math.Clamp(double.IsFinite(report.OcclusionRatio) ? report.OcclusionRatio : 0d, 0, 1) : 0d;
        var candidates = report.Candidates ?? [];
        var candidatesJson = SerializeCandidates(candidates);

        outputs["score"] = VisionValue.Double(score);
        outputs["bestScore"] = VisionValue.Double(score);
        outputs["secondBestScore"] = VisionValue.Double(secondBestScore);
        outputs["scoreMargin"] = VisionValue.Double(scoreMargin);
        outputs["scoreThreshold"] = VisionValue.Double(threshold);
        if (report.CalibratedScore is { } calibratedScore)
            outputs["calibratedScore"] = VisionValue.Double(Math.Clamp(calibratedScore, 0d, 1d));
        if (report.ReleaseBlocked is { } releaseBlocked)
            outputs["releaseBlocked"] = VisionValue.Boolean(releaseBlocked);
        if (!string.IsNullOrWhiteSpace(report.Verdict))
            outputs["verdict"] = VisionValue.String(report.Verdict);
        if (report.ScoreRangeMin is not null) outputs["scoreRangeMin"] = VisionValue.Double(rangeMin);
        if (report.ScoreRangeMax is not null) outputs["scoreRangeMax"] = VisionValue.Double(rangeMax);
        if (report.ScoreDirection is not null) outputs["scoreDirection"] = VisionValue.String(report.ScoreDirection);
        outputs["confidence"] = VisionValue.Double(confidence);
        outputs["ambiguity"] = VisionValue.Double(ambiguity);
        outputs["ambiguityScore"] = VisionValue.Double(ambiguity);
        outputs["isUnique"] = VisionValue.Boolean(isUnique);
        outputs["candidateCount"] = VisionValue.Integer(Math.Max(0, report.CandidateCount));
        outputs["inlierCount"] = VisionValue.Integer(Math.Max(0, report.InlierCount));
        outputs["overlap"] = VisionValue.Double(Math.Clamp(overlap, 0, 1));
        outputs["occlusionRatio"] = VisionValue.Double(occlusionRatio);
        outputs["algorithmBackend"] = VisionValue.String(report.AlgorithmBackend);
        outputs["reason"] = VisionValue.String(reason);
        outputs["candidatesJson"] = VisionValue.String(candidatesJson);
        outputs["coordinateFrame"] = VisionValue.String(coordinateFrame);
        outputs["unit"] = VisionValue.String(string.IsNullOrWhiteSpace(report.Unit) ? "px" : report.Unit);
        outputs["diagnosticsJson"] = VisionValue.String(BuildDiagnosticsJson(outputs, report, found, score, threshold,
            confidence, ambiguity, secondBestScore, scoreMargin, isUnique, minScoreMargin, maxAmbiguityScore,
            overlap, occlusionRatio, reason, coordinateFrame, candidates.Count,
            rangeMin, rangeMax));

        if (report.Position is { } position)
            outputs["position"] = VisionValue.Point(position);
        else if (TryGetPoint(outputs, "center", out var center))
            outputs["position"] = VisionValue.Point(center);
        else if (found && TryGetOutputDouble(outputs, "x", out var px) && TryGetOutputDouble(outputs, "y", out var py))
            outputs["position"] = VisionValue.Point(new VisionPoint2D(px, py));
        if (report.Angle is { } angle && !outputs.ContainsKey("angle"))
            outputs["angle"] = VisionValue.Double(angle);
        if (report.Scale is { } scale && !outputs.ContainsKey("scale"))
            outputs["scale"] = VisionValue.Double(scale);

        StampDetectionFrame(outputs, coordinateFrame);

        summary["scoreThreshold"] = threshold;
        summary["bestScore"] = score;
        summary["secondBestScore"] = secondBestScore;
        summary["scoreMargin"] = scoreMargin;
        summary["confidence"] = confidence;
        summary["ambiguity"] = ambiguity;
        summary["ambiguityScore"] = ambiguity;
        summary["isUnique"] = isUnique;
        summary["candidateCount"] = Math.Max(0, report.CandidateCount);
        summary["inlierCount"] = Math.Max(0, report.InlierCount);
        summary["overlap"] = Math.Clamp(overlap, 0, 1);
        summary["occlusionRatio"] = occlusionRatio;
        summary["algorithmBackend"] = report.AlgorithmBackend;
        summary["reason"] = reason;
        summary["failureReason"] = found ? null : reason;
        summary["coordinateFrame"] = coordinateFrame;
        summary["unit"] = string.IsNullOrWhiteSpace(report.Unit) ? "px" : report.Unit;
        if (report.CalibratedScore is { } calibratedSummaryScore)
            summary["calibratedScore"] = Math.Clamp(calibratedSummaryScore, 0d, 1d);
        if (report.ReleaseBlocked is { } releaseSummaryBlocked)
            summary["releaseBlocked"] = releaseSummaryBlocked;
        if (!string.IsNullOrWhiteSpace(report.Verdict))
            summary["verdict"] = report.Verdict;
        summary["diagnosticsJson"] = outputs["diagnosticsJson"].Value;
    }

    internal static string BuildDiagnosticsJson(
        Dictionary<string, VisionValue> outputs,
        MatchingContractReport report,
        bool found,
        double score,
        double threshold,
        double confidence,
        double ambiguity,
        double secondBestScore,
        double scoreMargin,
        bool isUnique,
        double minScoreMargin,
        double maxAmbiguityScore,
        double overlap,
        double occlusionRatio,
        string reason,
        string coordinateFrame,
        int candidateJsonCount,
        double scoreRangeMin,
        double scoreRangeMax)
    {
        var diagnostics = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["nodeType"] = report.NodeType,
            ["algorithmBackend"] = report.AlgorithmBackend,
            ["found"] = found,
            ["score"] = score,
            ["bestScore"] = score,
            ["calibratedScore"] = report.CalibratedScore is { } cs ? Math.Clamp(cs, 0d, 1d) : null,
            ["releaseBlocked"] = report.ReleaseBlocked,
            ["verdict"] = report.Verdict,
            ["scoreThreshold"] = threshold,
            ["scoreRangeMin"] = scoreRangeMin,
            ["scoreRangeMax"] = scoreRangeMax,
            ["scoreDirection"] = report.ScoreDirection ?? "higher-is-better",
            ["scoreSemantics"] = report.ScoreSemantics,
            ["confidence"] = confidence,
            ["confidenceSemantics"] = ConfidenceSemantics,
            ["ambiguity"] = ambiguity,
            ["ambiguityScore"] = ambiguity,
            ["ambiguitySemantics"] = report.AmbiguitySemantics,
            ["scoreMargin"] = scoreMargin,
            ["isUnique"] = isUnique,
            ["minScoreMargin"] = minScoreMargin,
            ["maxAmbiguityScore"] = maxAmbiguityScore,
            ["uniquenessSemantics"] = UniquenessSemantics,
            ["candidateCount"] = Math.Max(0, report.CandidateCount),
            ["candidateCountSemantics"] = report.CandidateCountSemantics,
            ["inlierCount"] = Math.Max(0, report.InlierCount),
            ["inlierCountSemantics"] = report.InlierCountSemantics,
            ["overlap"] = Math.Clamp(overlap, 0, 1),
            ["overlapSemantics"] = report.OverlapSemantics,
            ["occlusionRatio"] = occlusionRatio,
            ["occlusionRatioSemantics"] = report.OcclusionRatioSemantics,
            ["reason"] = reason,
            ["failureReason"] = found ? null : reason,
            ["secondBestScore"] = secondBestScore,
            ["coordinateFrame"] = coordinateFrame,
            ["unit"] = string.IsNullOrWhiteSpace(report.Unit) ? "px" : report.Unit,
            ["elapsedMs"] = report.ElapsedMs,
            ["budget"] = new Dictionary<string, object?>
            {
                ["timeoutMs"] = report.TimeoutMs,
                ["computeBudgetMs"] = report.ComputeBudgetMs,
                ["exceeded"] = report.BudgetExceededReason is not null,
                ["exceededReason"] = report.BudgetExceededReason
            },
            ["candidatesJsonCount"] = candidateJsonCount,
            ["candidatesJsonLimit"] = CandidateJsonLimit,
            ["visualization"] = new Dictionary<string, object?>
            {
                ["overlayCount"] = report.OverlayCount ?? 0,
                ["annotatedImagePort"] = report.AnnotatedImagePort
            },
            ["capabilities"] = report.Capabilities,
            ["parameters"] = report.Parameters,
            ["extra"] = report.ExtraDiagnostics
        };
        return JsonSerializer.Serialize(diagnostics);
    }

    internal static double NormalizeMargin(double score, double threshold, double rangeMin = 0d, double rangeMax = 1d)
    {
        if (!double.IsFinite(score) || !double.IsFinite(threshold)) return 0d;
        if (rangeMax <= rangeMin) { rangeMin = 0d; rangeMax = 1d; }
        if (threshold >= rangeMax - 1e-9) return score >= threshold ? 1d : 0d;
        return Math.Clamp((score - threshold) / Math.Max(1e-9, rangeMax - threshold), 0, 1);
    }

    internal static double ComputeAmbiguity(double bestScore, double secondBestScore)
    {
        if (!double.IsFinite(bestScore) || bestScore <= 1e-12 || !double.IsFinite(secondBestScore) || secondBestScore <= 0) return 0d;
        return Math.Clamp(secondBestScore / bestScore, 0, 1);
    }

    internal static string NormalizeFailureReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "not-found";
        var trimmed = reason.Trim();
        return trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ? "not-found" : trimmed;
    }

    internal static string SerializeCandidates(IReadOnlyList<MatchingCandidateInfo> candidates)
    {
        var payload = new List<Dictionary<string, object?>>(Math.Min(candidates.Count, CandidateJsonLimit));
        for (var index = 0; index < candidates.Count && index < CandidateJsonLimit; index++)
        {
            var candidate = candidates[index];
            var item = new Dictionary<string, object?>
            {
                ["index"] = candidate.Index,
                ["x"] = candidate.X,
                ["y"] = candidate.Y,
                ["angle"] = candidate.Angle,
                ["scale"] = candidate.Scale,
                ["score"] = candidate.Score,
                ["accepted"] = candidate.Accepted,
                ["reason"] = candidate.Reason
            };
            if (candidate.Extra is not null)
                foreach (var pair in candidate.Extra) item[pair.Key] = pair.Value;
            payload.Add(item);
        }
        return JsonSerializer.Serialize(payload);
    }

    /// <summary>
    /// 把 JLVision 匹配结果里的候选字典（summary["candidateList"] + summary["suppressionReasons"]）
    /// 统一成契约候选列表。接受列表与抑制列表均为字典，避免跨程序集匿名类型不可访问。
    /// </summary>
    internal static IReadOnlyList<MatchingCandidateInfo> CollectCandidatesFromSummary(Dictionary<string, object?> summary)
    {
        var result = new List<MatchingCandidateInfo>();
        if (summary.TryGetValue("candidateList", out var acceptedValue) && acceptedValue is IEnumerable<object?> accepted)
        {
            foreach (var item in accepted)
            {
                if (item is not IDictionary<string, object?> entry) continue;
                var index = (int)ToDouble(ReadEntry(entry, "index"), result.Count);
                var extra = new Dictionary<string, object?>();
                foreach (var key in new[] { "rank", "calibratedScore", "confidence", "occlusionRatio", "measuredDeformation" })
                {
                    if (entry.TryGetValue(key, out var val) && val is not null)
                        extra[key] = val;
                }
                result.Add(new MatchingCandidateInfo(
                    index,
                    ToDouble(ReadEntry(entry, "x"), 0),
                    ToDouble(ReadEntry(entry, "y"), 0),
                    ToDouble(ReadEntry(entry, "angle"), 0),
                    ToDouble(ReadEntry(entry, "scale"), 1),
                    ToDouble(ReadEntry(entry, "score"), 0),
                    Accepted: true,
                    Reason: ReadEntry(entry, "reason") as string ?? "accepted",
                    Extra: extra.Count > 0 ? extra : null));
            }
        }
        if (summary.TryGetValue("suppressionReasons", out var suppressedValue) && suppressedValue is IEnumerable<object?> suppressed)
            AppendSuppressedCandidates(result, suppressed);
        if (summary.TryGetValue("suppressedCandidates", out var managedSuppressed) && managedSuppressed is IEnumerable<object?> managed)
            AppendSuppressedCandidates(result, managed);
        return result;
    }

    private static void AppendSuppressedCandidates(List<MatchingCandidateInfo> result, IEnumerable<object?> items)
    {
        foreach (var item in items)
        {
            if (item is not IDictionary<string, object?> entry) continue;
            var index = (int)ToDouble(ReadEntry(entry, "candidateIndex"), result.Count);
            result.Add(new MatchingCandidateInfo(
                index,
                ToDouble(ReadEntry(entry, "x"), 0),
                ToDouble(ReadEntry(entry, "y"), 0),
                ToDouble(ReadEntry(entry, "angleDeg"), ToDouble(ReadEntry(entry, "angle"), 0)),
                ToDouble(ReadEntry(entry, "scale"), 1),
                ToDouble(ReadEntry(entry, "score"), 0),
                Accepted: false,
                Reason: ReadEntry(entry, "reason") as string ?? "suppressed"));
        }
    }

    private static object? ReadEntry(IDictionary<string, object?> entry, string key)
        => entry.TryGetValue(key, out var value) ? value : null;

    internal static double BoxIoU(VisionRectangle2D a, VisionRectangle2D b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.X + a.Width, b.X + b.Width);
        var bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        if (right <= left || bottom <= top) return 0d;
        var intersection = (right - left) * (bottom - top);
        var union = a.Width * a.Height + b.Width * b.Height - intersection;
        return union <= 1e-12 ? 0d : Math.Clamp(intersection / union, 0, 1);
    }

    internal static double ComputeMaxOverlap(Dictionary<string, VisionValue> outputs)
    {
        if (!outputs.TryGetValue("detections", out var value) || value.Value is not IReadOnlyList<VisionDetection> detections || detections.Count < 2)
            return 0d;
        var best = detections[0].BoundingBox;
        var max = 0d;
        for (var index = 1; index < detections.Count; index++)
            max = Math.Max(max, BoxIoU(best, detections[index].BoundingBox));
        return max;
    }

    internal static double? TryGetDouble(Dictionary<string, object?> summary, string key)
    {
        if (!summary.TryGetValue(key, out var value) || value is null) return null;
        if (value is JsonElement json)
            return json.ValueKind == JsonValueKind.Number && json.TryGetDouble(out var parsed) ? parsed : null;
        return ToDouble(value, 0d);
    }

    internal static string? TryGetString(Dictionary<string, object?> summary, string key)
    {
        if (!summary.TryGetValue(key, out var value) || value is null) return null;
        if (value is JsonElement json) return json.ValueKind == JsonValueKind.String ? json.GetString() : null;
        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    internal static long TryGetLong(Dictionary<string, object?> summary, string key)
    {
        if (!summary.TryGetValue(key, out var value) || value is null) return 0;
        if (value is JsonElement json) return json.ValueKind == JsonValueKind.Number && json.TryGetInt64(out var parsed) ? parsed : 0;
        return (long)Math.Round(ToDouble(value, 0d));
    }

    internal static double ToDouble(object? value, double fallback)
    {
        return value switch
        {
            null => fallback,
            double d => double.IsFinite(d) ? d : fallback,
            float f => float.IsFinite(f) ? f : fallback,
            int i => i,
            long l => l,
            short s => s,
            byte b => b,
            decimal m => (double)m,
            JsonElement json => json.ValueKind == JsonValueKind.Number && json.TryGetDouble(out var parsed) ? parsed : fallback,
            _ => double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback
        };
    }

    private static double ReadOutputDouble(Dictionary<string, VisionValue> outputs, string name)
        => TryGetOutputDouble(outputs, name, out var value) ? value : 0d;

    private static bool TryGetOutputDouble(Dictionary<string, VisionValue> outputs, string name, out double value)
    {
        value = 0d;
        if (!outputs.TryGetValue(name, out var raw) || raw.Value is null) return false;
        value = ToDouble(raw.Value, 0d);
        return true;
    }

    private static bool TryGetPoint(Dictionary<string, VisionValue> outputs, string name, out VisionPoint2D point)
    {
        point = default;
        if (!outputs.TryGetValue(name, out var raw)) return false;
        if (raw.Value is VisionPoint2D typed) { point = typed; return true; }
        return false;
    }

    private static void StampDetectionFrame(Dictionary<string, VisionValue> outputs, string coordinateFrame)
    {
        if (!outputs.TryGetValue("detections", out var raw) || raw.Value is not IReadOnlyList<VisionDetection> detections || detections.Count == 0)
            return;
        var changed = false;
        var stamped = new VisionDetection[detections.Count];
        for (var index = 0; index < detections.Count; index++)
        {
            var detection = detections[index];
            if (detection.CoordinateFrame is null)
            {
                detection = detection with { CoordinateFrame = coordinateFrame };
                changed = true;
            }
            stamped[index] = detection;
        }
        if (changed) outputs["detections"] = VisionValue.Detections(stamped);
    }
}

/// <summary>
/// 匹配节点的统一超时/计算预算。timeoutMs 与 computeBudgetMs 都按墙钟毫秒执行；
/// 两者同时设置时取较小值，reason 区分 timeout 与 compute-budget-exceeded。
/// 调用方取消不会被吞掉（ResolveExceededReason 返回 null，调用方继续抛 OperationCanceledException）。
/// </summary>
internal sealed class MatchingBudget : IDisposable
{
    private readonly CancellationTokenSource? _cts;
    private readonly CancellationToken _callerToken;
    private readonly Stopwatch _watch = Stopwatch.StartNew();

    public CancellationToken Token { get; }
    public double TimeoutMs { get; }
    public double ComputeBudgetMs { get; }
    public double ElapsedMs => _watch.Elapsed.TotalMilliseconds;
    public bool Active { get; }

    private MatchingBudget(CancellationToken token, CancellationTokenSource? cts, CancellationToken callerToken,
        double timeoutMs, double computeBudgetMs, bool active)
    {
        Token = token;
        _cts = cts;
        _callerToken = callerToken;
        TimeoutMs = timeoutMs;
        ComputeBudgetMs = computeBudgetMs;
        Active = active;
    }

    public static MatchingBudget Start(NodeDefinition node, CancellationToken callerToken)
    {
        var timeoutMs = ReadMilliseconds(node, "timeoutMs", "timeoutMs");
        var computeBudgetMs = ReadMilliseconds(node, "computeBudgetMs", "computeBudgetMs");
        var effective = EffectiveMilliseconds(timeoutMs, computeBudgetMs);
        if (effective <= 0)
            return new MatchingBudget(callerToken, null, callerToken, timeoutMs, computeBudgetMs, active: false);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(effective));
        return new MatchingBudget(cts.Token, cts, callerToken, timeoutMs, computeBudgetMs, active: true);
    }

    public string? ResolveExceededReason()
    {
        if (!Active || !Token.IsCancellationRequested || _callerToken.IsCancellationRequested) return null;
        return ReasonFor(TimeoutMs, ComputeBudgetMs);
    }

    public static string ReasonFor(double timeoutMs, double computeBudgetMs)
        => timeoutMs > 0 && (computeBudgetMs <= 0 || timeoutMs <= computeBudgetMs) ? "timeout" : "compute-budget-exceeded";

    public static double EffectiveMilliseconds(double timeoutMs, double computeBudgetMs)
    {
        if (timeoutMs <= 0) return computeBudgetMs;
        if (computeBudgetMs <= 0) return timeoutMs;
        return Math.Min(timeoutMs, computeBudgetMs);
    }

    private static double ReadMilliseconds(NodeDefinition node, string parameter, string displayName)
    {
        var value = node.GetInt(parameter, 0);
        if (value is < 0 or > 3_600_000)
            throw new InvalidOperationException($"{node.Type} {displayName} must be within 0..3600000 ms (0 disables the explicit budget).");
        return value;
    }

    public void Dispose() => _cts?.Dispose();
}
