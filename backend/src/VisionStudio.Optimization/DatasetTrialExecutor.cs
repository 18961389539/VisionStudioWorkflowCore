namespace VisionStudio.Optimization;

/// <summary>优化数据集中的一条样本（只暴露离线评估所需的最小信息）。</summary>
public sealed record OptimizationDatasetItem(
    string ItemId,
    string ExpectedDisposition,
    IReadOnlyList<string>? DefectTypes = null,
    string? Note = null,
    /// <summary>数据集来源类型（TRACE/MEDIA），由 API 侧执行器使用；纯优化测试可为空。</summary>
    string? SourceKind = null,
    string? SourceRef = null);

/// <summary>单条样本在候选参数下的执行结果（由隔离的离线回放执行器填充）。</summary>
public sealed record OptimizationSampleOutcome(
    string ItemId,
    string ExpectedDisposition,
    string ActualDisposition,
    bool Success,
    double DurationMs,
    double? MeasurementValue = null,
    double? MeasurementNominal = null,
    IReadOnlyList<string>? DetectedDefectTypes = null,
    string? Error = null);

public sealed record OptimizationSampleRunRequest(
    string SessionId,
    string CandidateId,
    string NodeId,
    IReadOnlyDictionary<string, double> Parameters,
    OptimizationDatasetItem Item);

/// <summary>隔离执行抽象：真实实现使用离线回放（不写生产追溯、不触发设备动作）。</summary>
public interface IOptimizationSampleRunner
{
    Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct);
}

public sealed record OptimizationFailedSample(
    string ItemId,
    string ExpectedDisposition,
    string ActualDisposition,
    string? Error = null);

public sealed record OptimizationTrialExecution(
    OptimizationTrial Trial,
    IReadOnlyList<OptimizationFailedSample> FailedSamples);

/// <summary>
/// 数据集试验执行器：批量隔离执行候选参数，聚合混淆矩阵、执行时间 P95/P99、
/// 测量重复性（样本标准差）、测量偏差与缺陷类型覆盖，产出 ParameterRanker/CandidateEvaluator 可消费的 Trial。
/// 所有候选共享同一批样本与同一排序口径，重复评估按聚合口径记录。
/// </summary>
public sealed class DatasetTrialExecutor(IOptimizationSampleRunner runner)
{
    public async Task<OptimizationTrial> ExecuteAsync(
        string sessionId,
        string candidateId,
        string nodeId,
        IReadOnlyDictionary<string, double> parameters,
        IReadOnlyList<OptimizationDatasetItem> items,
        CancellationToken ct)
        => (await ExecuteDetailedAsync(sessionId, candidateId, nodeId, parameters, items, ct)).Trial;

    public async Task<OptimizationTrialExecution> ExecuteDetailedAsync(
        string sessionId,
        string candidateId,
        string nodeId,
        IReadOnlyDictionary<string, double> parameters,
        IReadOnlyList<OptimizationDatasetItem> items,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(items);

        var falseNegatives = 0;
        var falsePositives = 0;
        var truePositives = 0;
        var trueNegatives = 0;
        var executionErrors = 0;
        var durations = new List<double>(items.Count);
        var measurementValues = new List<double>();
        var measurementBiases = new List<double>();
        var failed = new List<OptimizationFailedSample>();
        var expectedDefectTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var detectedDefectTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var expected = NormalizeExpected(item.ExpectedDisposition);
            if (expected == "NG" && item.DefectTypes is { Count: > 0 })
                foreach (var type in item.DefectTypes)
                    if (!string.IsNullOrWhiteSpace(type)) expectedDefectTypes.Add(type.Trim());

            OptimizationSampleOutcome outcome;
            try
            {
                outcome = await runner.RunAsync(
                    new OptimizationSampleRunRequest(sessionId, candidateId, nodeId, parameters, item), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                outcome = new OptimizationSampleOutcome(item.ItemId, expected, "ERROR", false, 0, Error: ex.Message);
            }

            if (double.IsFinite(outcome.DurationMs) && outcome.DurationMs >= 0)
                durations.Add(outcome.DurationMs);
            if (outcome.DetectedDefectTypes is { Count: > 0 })
                foreach (var type in outcome.DetectedDefectTypes)
                    if (!string.IsNullOrWhiteSpace(type)) detectedDefectTypes.Add(type.Trim());
            if (outcome.MeasurementValue is { } value && double.IsFinite(value))
            {
                measurementValues.Add(value);
                if (outcome.MeasurementNominal is { } nominal && double.IsFinite(nominal))
                    measurementBiases.Add(value - nominal);
            }

            var actual = NormalizeActual(outcome);
            if (actual == "ERROR")
            {
                executionErrors++;
                // 执行异常无法给出判定：按期望标签保守计入漏检/误检，绝不当成正确判断。
                if (expected == "NG") falseNegatives++; else falsePositives++;
                failed.Add(new OptimizationFailedSample(item.ItemId, expected, actual, outcome.Error));
                continue;
            }

            if (expected == "NG")
            {
                if (actual == "NG") truePositives++;
                else
                {
                    falseNegatives++;
                    failed.Add(new OptimizationFailedSample(item.ItemId, expected, actual, outcome.Error));
                }
            }
            else
            {
                if (actual == "OK") trueNegatives++;
                else
                {
                    falsePositives++;
                    failed.Add(new OptimizationFailedSample(item.ItemId, expected, actual, outcome.Error));
                }
            }
        }

        var sortedDurations = durations.OrderBy(value => value).ToArray();
        var trial = new OptimizationTrial(
            CandidateId: candidateId,
            FalseNegatives: falseNegatives,
            FalsePositives: falsePositives,
            TruePositives: truePositives,
            TrueNegatives: trueNegatives,
            MeasurementStdDevPx: SampleStandardDeviation(measurementValues),
            CycleTimeMs: sortedDurations.Length == 0 ? null : Average(sortedDurations),
            ExpectedDefectTypes: expectedDefectTypes.Count,
            CoveredDefectTypes: expectedDefectTypes.Count == 0
                ? 0
                : expectedDefectTypes.Count(type => detectedDefectTypes.Contains(type)),
            MeasurementBiasPx: measurementBiases.Count == 0 ? null : Average([.. measurementBiases]),
            P95CycleTimeMs: Percentile(sortedDurations, 0.95),
            P99CycleTimeMs: Percentile(sortedDurations, 0.99),
            ParameterSensitivity: null,
            PositiveSamples: truePositives + falseNegatives,
            NegativeSamples: trueNegatives + falsePositives,
            ValidationSampleCount: items.Count,
            ExecutionErrors: executionErrors);

        return new OptimizationTrialExecution(trial, failed);
    }

    private static string NormalizeExpected(string value)
    {
        var normalized = (value ?? string.Empty).Trim().ToUpperInvariant();
        return normalized == "NG" ? "NG" : "OK";
    }

    private static string NormalizeActual(OptimizationSampleOutcome outcome)
    {
        if (!outcome.Success) return "ERROR";
        var normalized = (outcome.ActualDisposition ?? string.Empty).Trim().ToUpperInvariant();
        if (normalized == "OK") return "OK";
        if (normalized is "NG" or "REVIEW") return "NG";
        return "ERROR";
    }

    private static double? SampleStandardDeviation(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return null;
        var mean = Average(values);
        var sum = 0.0;
        foreach (var value in values)
        {
            var delta = value - mean;
            sum += delta * delta;
        }
        return Math.Sqrt(sum / (values.Count - 1));
    }

    private static double Average(IReadOnlyList<double> values)
    {
        var sum = 0.0;
        foreach (var value in values) sum += value;
        return sum / values.Count;
    }

    private static double? Percentile(double[] sortedValues, double percentile)
    {
        if (sortedValues.Length == 0) return null;
        var index = (sortedValues.Length - 1) * percentile;
        var low = (int)Math.Floor(index);
        var high = (int)Math.Ceiling(index);
        return low == high ? sortedValues[low] : sortedValues[low] + (sortedValues[high] - sortedValues[low]) * (index - low);
    }
}
