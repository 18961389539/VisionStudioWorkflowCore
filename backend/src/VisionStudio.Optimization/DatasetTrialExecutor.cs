namespace VisionStudio.Optimization;

/// <summary>优化数据集中的一条样本（只暴露离线评估所需的最小信息）。</summary>
public sealed record OptimizationDatasetItem(
    string ItemId,
    string ExpectedDisposition,
    IReadOnlyList<string>? DefectTypes = null,
    string? Note = null,
    /// <summary>数据集来源类型（TRACE/MEDIA），由 API 侧执行器使用；纯优化测试可为空。</summary>
    string? SourceKind = null,
    string? SourceRef = null,
    /// <summary>防数据泄漏分组键：产品编号、采集组、生产批次、采集时间与图像内容哈希。</summary>
    string? ProductSerialNumber = null,
    string? CaptureGroupId = null,
    string? ProductionBatch = null,
    DateTimeOffset? CapturedAt = null,
    string? ImageContentHash = null,
    /// <summary>多标签缺陷标注列表；同一图片可标注多种缺陷并标记 Critical。</summary>
    IReadOnlyList<DefectAnnotation>? DefectAnnotations = null,
    /// <summary>期望测量单位（如 mm / px）与坐标系（如 world / pixel），以及分段标签。</summary>
    string? ExpectedUnit = null,
    string? ExpectedCoordinateFrame = null,
    string? SizeBucket = null,
    string? PositionBucket = null,
    string? AngleBucket = null)
{
    public IReadOnlyList<DefectAnnotation> EffectiveDefectAnnotations()
    {
        if (DefectAnnotations is { Count: > 0 })
            return DefectAnnotations
                .Where(d => !string.IsNullOrWhiteSpace(d.DefectType))
                .Select(d => d with { DefectType = d.DefectType.Trim() })
                .ToArray();
        if (DefectTypes is { Count: > 0 })
            return DefectTypes
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => new DefectAnnotation(t.Trim()))
                .ToArray();
        return [];
    }
}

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
    string? Error = null,
    string? MeasurementUnit = null,
    string? CoordinateFrame = null,
    string? PositionBucket = null,
    string? AngleBucket = null);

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
        CancellationToken ct,
        ReviewDispositionPolicy reviewPolicy = ReviewDispositionPolicy.TreatAsNg)
        => (await ExecuteDetailedAsync(sessionId, candidateId, nodeId, parameters, items, ct, reviewPolicy)).Trial;

    public async Task<OptimizationTrialExecution> ExecuteDetailedAsync(
        string sessionId,
        string candidateId,
        string nodeId,
        IReadOnlyDictionary<string, double> parameters,
        IReadOnlyList<OptimizationDatasetItem> items,
        CancellationToken ct,
        ReviewDispositionPolicy reviewPolicy = ReviewDispositionPolicy.TreatAsNg)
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
        var reviewCount = 0;
        var unknownCount = 0;
        var skippedCount = 0;
        var cancelledCount = 0;
        var durations = new List<double>(items.Count);
        var measurementValues = new List<double>();
        var measurementBiases = new List<double>();
        var measurements = new List<MeasurementObservation>();
        var failed = new List<OptimizationFailedSample>();
        var expectedDefectTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var detectedDefectTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var perDefectStats = new Dictionary<string, (int Expected, int Detected, bool Critical)>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var expected = NormalizeExpected(item.ExpectedDisposition);
            var itemAnnotations = item.EffectiveDefectAnnotations();
            var itemExpectedDefects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ann in itemAnnotations)
            {
                expectedDefectTypes.Add(ann.DefectType);
                itemExpectedDefects.Add(ann.DefectType);
                var current = perDefectStats.GetValueOrDefault(ann.DefectType);
                // 同一样本同一种缺陷按 1 次样本期望计入（不同缺陷独立计数），Critical 取或集。
                perDefectStats[ann.DefectType] = (current.Expected, current.Detected, current.Critical || ann.Critical);
            }
            foreach (var defectType in itemExpectedDefects)
            {
                var current = perDefectStats[defectType];
                perDefectStats[defectType] = (current.Expected + 1, current.Detected, current.Critical);
            }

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
            {
                var itemDetected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var type in outcome.DetectedDefectTypes)
                {
                    if (string.IsNullOrWhiteSpace(type)) continue;
                    var trimmed = type.Trim();
                    detectedDefectTypes.Add(trimmed);
                    itemDetected.Add(trimmed);
                }

                if (outcome.Success)
                {
                    foreach (var expectedDefect in itemExpectedDefects)
                    {
                        if (!itemDetected.Contains(expectedDefect)) continue;
                        var current = perDefectStats[expectedDefect];
                        perDefectStats[expectedDefect] = (current.Expected, current.Detected + 1, current.Critical);
                    }
                }
            }
            if (outcome.MeasurementValue is { } value && double.IsFinite(value))
            {
                measurementValues.Add(value);
                double? finiteNominal = outcome.MeasurementNominal is { } nominal && double.IsFinite(nominal) ? nominal : null;
                if (finiteNominal is { } nom)
                    measurementBiases.Add(value - nom);

                var workpieceKey = NonEmpty(item.ProductSerialNumber)
                    ?? NonEmpty(item.CaptureGroupId);
                measurements.Add(new MeasurementObservation(
                    Value: value,
                    Nominal: finiteNominal,
                    WorkpieceKey: workpieceKey,
                    Unit: NonEmpty(outcome.MeasurementUnit),
                    ExpectedUnit: NonEmpty(item.ExpectedUnit),
                    CoordinateFrame: NonEmpty(outcome.CoordinateFrame),
                    ExpectedCoordinateFrame: NonEmpty(item.ExpectedCoordinateFrame),
                    SizeBucket: NonEmpty(item.SizeBucket) ?? (finiteNominal is { } n ? $"nominal:{n.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}" : null),
                    PositionBucket: NonEmpty(outcome.PositionBucket) ?? NonEmpty(item.PositionBucket),
                    AngleBucket: NonEmpty(outcome.AngleBucket) ?? NonEmpty(item.AngleBucket)));
            }

            var actualDisposition = VisionStudio.Abstractions.QualityDispositions.Resolve(
                outcome.Success, outcome.ActualDisposition);
            var actualWire = VisionStudio.Abstractions.QualityDispositions.ToWireString(actualDisposition);

            if (actualDisposition == VisionStudio.Abstractions.QualityDisposition.Review)
            {
                reviewCount++;
                switch (reviewPolicy)
                {
                    case ReviewDispositionPolicy.TreatAsNg:
                        if (expected == "NG") truePositives++;
                        else
                        {
                            falsePositives++;
                            failed.Add(new OptimizationFailedSample(item.ItemId, expected, actualWire, outcome.Error));
                        }
                        continue;
                    case ReviewDispositionPolicy.TreatAsOk:
                        if (expected == "OK") trueNegatives++;
                        else
                        {
                            falseNegatives++;
                            failed.Add(new OptimizationFailedSample(item.ItemId, expected, actualWire, outcome.Error));
                        }
                        continue;
                    case ReviewDispositionPolicy.TreatAsFailure:
                        if (expected == "NG") falseNegatives++; else falsePositives++;
                        failed.Add(new OptimizationFailedSample(item.ItemId, expected, actualWire, outcome.Error));
                        continue;
                    case ReviewDispositionPolicy.ExcludeFromJudged:
                        continue;
                }
            }

            if (actualDisposition is VisionStudio.Abstractions.QualityDisposition.Error
                or VisionStudio.Abstractions.QualityDisposition.Unknown
                or VisionStudio.Abstractions.QualityDisposition.Skipped
                or VisionStudio.Abstractions.QualityDisposition.Cancelled)
            {
                if (actualDisposition == VisionStudio.Abstractions.QualityDisposition.Error) executionErrors++;
                else if (actualDisposition == VisionStudio.Abstractions.QualityDisposition.Unknown) unknownCount++;
                else if (actualDisposition == VisionStudio.Abstractions.QualityDisposition.Skipped) skippedCount++;
                else if (actualDisposition == VisionStudio.Abstractions.QualityDisposition.Cancelled) cancelledCount++;
                // 异常或未知判定无法给出确定质量结论：按期望标签保守计入漏检/误检，绝不当成正确判断。
                if (expected == "NG") falseNegatives++; else falsePositives++;
                failed.Add(new OptimizationFailedSample(item.ItemId, expected, actualWire, outcome.Error));
                continue;
            }

            if (expected == "NG")
            {
                if (actualDisposition == VisionStudio.Abstractions.QualityDisposition.Ng) truePositives++;
                else
                {
                    falseNegatives++;
                    failed.Add(new OptimizationFailedSample(item.ItemId, expected, actualWire, outcome.Error));
                }
            }
            else
            {
                if (actualDisposition == VisionStudio.Abstractions.QualityDisposition.Ok) trueNegatives++;
                else
                {
                    falsePositives++;
                    failed.Add(new OptimizationFailedSample(item.ItemId, expected, actualWire, outcome.Error));
                }
            }
        }

        var defectRecalls = perDefectStats.Count == 0
            ? null
            : perDefectStats
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair =>
                {
                    var recall = pair.Value.Expected > 0 ? (double)pair.Value.Detected / pair.Value.Expected : 1.0;
                    return new DefectRecallMetric(
                        pair.Key,
                        pair.Value.Expected,
                        pair.Value.Detected,
                        recall,
                        pair.Value.Critical);
                })
                .ToArray();

        var measurementSummary = BuildMeasurementSummary(measurements);
        var isPixelCompatible = measurementSummary is null
            || (measurementSummary.UnitConsistent
                && measurementSummary.CoordinateFrameConsistent
                && (measurementSummary.Unit is null || measurementSummary.Unit.Equals("px", StringComparison.OrdinalIgnoreCase)));

        var sortedDurations = durations.OrderBy(value => value).ToArray();
        var trial = new OptimizationTrial(
            CandidateId: candidateId,
            FalseNegatives: falseNegatives,
            FalsePositives: falsePositives,
            TruePositives: truePositives,
            TrueNegatives: trueNegatives,
            MeasurementStdDevPx: isPixelCompatible ? measurementSummary?.RepeatabilityStdDev : null,
            CycleTimeMs: sortedDurations.Length == 0 ? null : Average(sortedDurations),
            ExpectedDefectTypes: expectedDefectTypes.Count,
            CoveredDefectTypes: defectRecalls is not null
                ? defectRecalls.Count(metric => metric.DetectedCount > 0)
                : (expectedDefectTypes.Count == 0 ? 0 : expectedDefectTypes.Count(type => detectedDefectTypes.Contains(type))),
            MeasurementBiasPx: isPixelCompatible ? measurementSummary?.MeanBias : null,
            P95CycleTimeMs: Percentile(sortedDurations, 0.95),
            P99CycleTimeMs: Percentile(sortedDurations, 0.99),
            ParameterSensitivity: null,
            PositiveSamples: truePositives + falseNegatives,
            NegativeSamples: trueNegatives + falsePositives,
            ValidationSampleCount: items.Count,
            ExecutionErrors: executionErrors,
            ReviewCount: reviewCount,
            UnknownCount: unknownCount,
            SkippedCount: skippedCount,
            CancelledCount: cancelledCount,
            ReviewPolicy: reviewPolicy,
            DefectRecalls: defectRecalls,
            Measurement: measurementSummary);

        return new OptimizationTrialExecution(trial, failed);
    }

    private static string NormalizeExpected(string value)
    {
        var normalized = (value ?? string.Empty).Trim().ToUpperInvariant();
        return normalized == "NG" ? "NG" : "OK";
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

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private sealed record MeasurementObservation(
        double Value,
        double? Nominal,
        string? WorkpieceKey,
        string? Unit,
        string? ExpectedUnit,
        string? CoordinateFrame,
        string? ExpectedCoordinateFrame,
        string? SizeBucket,
        string? PositionBucket,
        string? AngleBucket);

    private static MeasurementEvaluationSummary? BuildMeasurementSummary(IReadOnlyList<MeasurementObservation> observations)
    {
        if (observations.Count == 0) return null;

        var observedUnits = observations
            .Select(o => o.Unit ?? o.ExpectedUnit)
            .Where(u => u is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var unitMismatchWithExpected = observations.Any(o =>
            o.Unit is not null && o.ExpectedUnit is not null && !string.Equals(o.Unit, o.ExpectedUnit, StringComparison.OrdinalIgnoreCase));
        var unitConsistent = observedUnits.Length <= 1 && !unitMismatchWithExpected;
        var primaryUnit = observedUnits.Length == 1 ? observedUnits[0] : (observedUnits.Length > 1 ? string.Join("/", observedUnits) : null);

        var observedFrames = observations
            .Select(o => o.CoordinateFrame ?? o.ExpectedCoordinateFrame)
            .Where(f => f is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var frameMismatchWithExpected = observations.Any(o =>
            o.CoordinateFrame is not null && o.ExpectedCoordinateFrame is not null && !string.Equals(o.CoordinateFrame, o.ExpectedCoordinateFrame, StringComparison.OrdinalIgnoreCase));
        var frameConsistent = observedFrames.Length <= 1 && !frameMismatchWithExpected;
        var primaryFrame = observedFrames.Length == 1 ? observedFrames[0] : (observedFrames.Length > 1 ? string.Join("/", observedFrames) : null);

        var issues = new List<string>();
        if (!unitConsistent) issues.Add($"测量单位不一致（{primaryUnit ?? "期望与实际不匹配"}）");
        if (!frameConsistent) issues.Add($"坐标系不一致（{primaryFrame ?? "期望与实际不匹配"}）");

        // 1. 重复性：优先按同一工件重复采集分组计算合并样本标准差
        double? repeatabilityStdDev = null;
        var repeatGroups = observations
            .Where(o => o.WorkpieceKey is not null)
            .GroupBy(o => o.WorkpieceKey!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= 2)
            .ToArray();

        if (repeatGroups.Length > 0)
        {
            double ss = 0;
            int df = 0;
            foreach (var g in repeatGroups)
            {
                var mean = g.Average(x => x.Value);
                foreach (var x in g)
                {
                    var d = x.Value - mean;
                    ss += d * d;
                }
                df += g.Count() - 1;
            }
            if (df > 0) repeatabilityStdDev = Math.Sqrt(ss / df);
        }
        else
        {
            // 若未提供工件分组键：仅当所有样本名义参考值一致（同一标准件）时直接按原始值求标准差，
            // 若存在不同名义参考值则绝对不能直接混算原始值标准差（否则把工件尺寸差异误判为算法不稳定）。
            var nominals = observations.Where(o => o.Nominal.HasValue).Select(o => o.Nominal!.Value).ToArray();
            var singleNominal = nominals.Length == 0 || (nominals.Max() - nominals.Min() <= 1e-9);
            if (singleNominal)
                repeatabilityStdDev = SampleStandardDeviation(observations.Select(o => o.Value).ToArray());
        }

        // 2. 测量偏差、MAE、RMSE、MaxAE、P95AE（测量值 - 参考值）
        var withNominal = observations.Where(o => o.Nominal.HasValue).ToArray();
        double? meanBias = null, mae = null, rmse = null, maxAe = null, p95Ae = null;
        if (withNominal.Length > 0)
        {
            var signedErrors = withNominal.Select(o => o.Value - o.Nominal!.Value).ToArray();
            var absErrors = signedErrors.Select(Math.Abs).OrderBy(e => e).ToArray();
            meanBias = Average(signedErrors);
            mae = Average(absErrors);
            rmse = Math.Sqrt(Average(signedErrors.Select(e => e * e).ToArray()));
            maxAe = absErrors[^1];
            p95Ae = Percentile(absErrors, 0.95);
        }

        return new MeasurementEvaluationSummary(
            Unit: primaryUnit,
            CoordinateFrame: primaryFrame,
            UnitConsistent: unitConsistent,
            CoordinateFrameConsistent: frameConsistent,
            ConsistencyIssue: issues.Count == 0 ? null : string.Join("；", issues),
            RepeatabilityStdDev: repeatabilityStdDev,
            MeanBias: meanBias,
            Mae: mae,
            Rmse: rmse,
            MaxAbsoluteError: maxAe,
            P95AbsoluteError: p95Ae,
            RepeatGroupCount: repeatGroups.Length,
            ErrorSampleCount: withNominal.Length,
            SizeBucketErrors: ComputeBucketErrors(withNominal, "size", o => o.SizeBucket),
            PositionBucketErrors: ComputeBucketErrors(withNominal, "position", o => o.PositionBucket),
            AngleBucketErrors: ComputeBucketErrors(withNominal, "angle", o => o.AngleBucket));
    }

    private static IReadOnlyList<SegmentedMeasurementError> ComputeBucketErrors(
        IReadOnlyList<MeasurementObservation> withNominal,
        string dimension,
        Func<MeasurementObservation, string?> bucketSelector)
    {
        return withNominal
            .Select(o => (Obs: o, Bucket: bucketSelector(o)))
            .Where(x => x.Bucket is not null)
            .GroupBy(x => x.Bucket!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var errs = g.Select(x => x.Obs.Value - x.Obs.Nominal!.Value).ToArray();
                var absErrs = errs.Select(Math.Abs).ToArray();
                return new SegmentedMeasurementError(
                    dimension,
                    g.Key,
                    errs.Length,
                    Average(errs),
                    Average(absErrs),
                    Math.Sqrt(Average(errs.Select(e => e * e).ToArray())),
                    absErrs.Max());
            })
            .ToArray();
    }
}
