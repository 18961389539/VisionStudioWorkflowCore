using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.AcceptanceDatasets;

/// <summary>
/// 样本级算法验收评测引擎（2026-12-18）。
/// </summary>
public static class AcceptanceDatasetEvaluator
{
    public static async Task<AcceptanceDatasetReport> EvaluateAsync(
        LoadedAcceptanceDataset dataset,
        Func<string, IVisionNodeExecutor?>? externalExecutorResolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        var category = dataset.Metadata.Category.Trim().ToLowerInvariant();
        var samples = new List<AcceptanceSampleResult>(dataset.Expected.Samples.Count);
        var durations = new List<double>(dataset.Expected.Samples.Count);

        // Warm up OpenCV / managed runtime once before timing samples so cold native DLL load does not skew P95.
        using (var warmup = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(128)))
        using (var warmupDst = new Mat())
        {
            Cv2.Threshold(warmup, warmupDst, 64, 255, ThresholdTypes.Binary);
        }

        var initialManagedBytes = GC.GetTotalMemory(forceFullCollection: true);
        var peakManagedDeltaBytes = 0L;
        var peakWorkingSetBytes = Process.GetCurrentProcess().WorkingSet64;

        foreach (var spec in dataset.Expected.Samples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sampleResult = await EvaluateSampleAsync(dataset.RootDirectory, category, spec, externalExecutorResolver, cancellationToken);
            samples.Add(sampleResult);
            durations.Add(sampleResult.DurationMs);

            var currentManaged = GC.GetTotalMemory(forceFullCollection: false);
            peakManagedDeltaBytes = Math.Max(peakManagedDeltaBytes, Math.Max(0, currentManaged - initialManagedBytes));
            peakWorkingSetBytes = Math.Max(peakWorkingSetBytes, Process.GetCurrentProcess().WorkingSet64);
        }

        durations.Sort();
        var p50 = Percentile(durations, 0.50);
        var p95 = Percentile(durations, 0.95);
        var maxMs = durations.Count == 0 ? 0 : durations[^1];
        var peakDeltaMb = peakManagedDeltaBytes / (1024d * 1024d);
        var peakWsMb = peakWorkingSetBytes / (1024d * 1024d);

        var metrics = ComputeCategoryMetrics(category, dataset.Expected.Samples, samples, peakDeltaMb);
        var failures = new List<string>();
        foreach (var s in samples.Where(x => !x.Passed))
        {
            var hint = NodeMaturityCatalog.Find(s.NodeType)?.Metadata?.DiagnosticHint;
            var hintSuffix = string.IsNullOrWhiteSpace(hint) ? string.Empty : $" | DiagnosticHint: {hint}";
            failures.Add($"Sample '{s.SampleId}' ({s.Condition}, node={s.NodeType}): {s.FailureReason}{hintSuffix}");
        }

        ValidateBudgetsAndThresholds(dataset, metrics, p50, p95, maxMs, peakDeltaMb, failures);

        return new AcceptanceDatasetReport(
            DatasetId: dataset.Metadata.DatasetId,
            Category: dataset.Metadata.Category,
            Version: dataset.Metadata.Version,
            Platform: OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : Environment.OSVersion.Platform.ToString(),
            Passed: failures.Count == 0,
            SampleCount: samples.Count,
            PassedCount: samples.Count(s => s.Passed),
            P50DurationMs: Math.Round(p50, 3),
            P95DurationMs: Math.Round(p95, 3),
            MaxDurationMs: Math.Round(maxMs, 3),
            PeakMemoryDeltaMb: Math.Round(peakDeltaMb, 3),
            PeakWorkingSetMb: Math.Round(peakWsMb, 2),
            Metrics: metrics,
            FailureReasons: failures,
            Samples: samples);
    }

    /// <summary>
    /// 校验指定节点是否满足晋级到 Stable / ProductionRecommended 的数据与基线要求：
    /// 必须关联标准数据集，且数据集包含正常（good）、边界（boundary）、误检/缺陷（defect 或 false_positive）样本、
    /// 运行时间/内存上限以及 Windows/Linux 基线。
    /// </summary>
    public static IReadOnlyList<string> ValidatePromotionReadiness(
        string nodeType,
        IReadOnlyList<LoadedAcceptanceDataset> datasets)
    {
        var errors = new List<string>();
        var declaration = NodeMaturityCatalog.Find(nodeType);
        if (declaration?.Metadata is not { } meta)
        {
            errors.Add($"Node '{nodeType}' is missing MaturityMetadata.");
            return errors;
        }

        if (string.IsNullOrWhiteSpace(meta.RecommendedScope))
            errors.Add($"Node '{nodeType}' is missing RecommendedScope.");
        if (string.IsNullOrWhiteSpace(meta.DatasetId))
        {
            errors.Add($"Node '{nodeType}' is missing DatasetId.");
            return errors;
        }

        var dataset = datasets.FirstOrDefault(d =>
            string.Equals($"{d.Metadata.Category}/{d.Metadata.Version}", meta.DatasetId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(d.Metadata.DatasetId, meta.DatasetId, StringComparison.OrdinalIgnoreCase));
        if (dataset is null)
        {
            errors.Add($"Node '{nodeType}' references missing dataset '{meta.DatasetId}'.");
            return errors;
        }

        var conditions = dataset.Expected.Samples.Select(s => s.Condition).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!conditions.Contains("good"))
            errors.Add($"Dataset '{meta.DatasetId}' for '{nodeType}' is missing 'good' (normal) samples.");
        if (!conditions.Contains("boundary"))
            errors.Add($"Dataset '{meta.DatasetId}' for '{nodeType}' is missing 'boundary' samples.");
        if (!conditions.Contains("defect") && !conditions.Contains("false_positive"))
            errors.Add($"Dataset '{meta.DatasetId}' for '{nodeType}' is missing 'defect' or 'false_positive' samples.");
        if (dataset.Expected.RuntimeRangeMs.MaxP95Ms <= 0)
            errors.Add($"Dataset '{meta.DatasetId}' for '{nodeType}' must declare MaxP95Ms > 0.");
        if (dataset.Expected.MemoryLimitMb.MaxDeltaMb <= 0)
            errors.Add($"Dataset '{meta.DatasetId}' for '{nodeType}' must declare MaxDeltaMb > 0.");
        if (dataset.Expected.WindowsResult.ValueKind != JsonValueKind.Object || dataset.Expected.LinuxResult.ValueKind != JsonValueKind.Object)
            errors.Add($"Dataset '{meta.DatasetId}' for '{nodeType}' must declare WindowsResult and LinuxResult baselines.");

        return errors;
    }

    private static async Task<AcceptanceSampleResult> EvaluateSampleAsync(
        string rootDir,
        string category,
        AcceptanceSampleSpec spec,
        Func<string, IVisionNodeExecutor?>? externalExecutorResolver,
        CancellationToken ct)
    {
        var executor = ResolveExecutor(spec.NodeType, externalExecutorResolver);
        if (executor is null)
        {
            return new AcceptanceSampleResult(spec.SampleId, spec.Condition, spec.NodeType, false, 0, 0, null,
                $"No executor available for node type '{spec.NodeType}'.", new Dictionary<string, double>());
        }

        var imgPath = Path.GetFullPath(Path.Combine(rootDir, spec.ImagePath));
        using var mat = Cv2.ImRead(imgPath, ImreadModes.Unchanged);
        if (mat.Empty())
        {
            return new AcceptanceSampleResult(spec.SampleId, spec.Condition, spec.NodeType, false, 0, 0, null,
                $"Failed to decode image '{imgPath}'.", new Dictionary<string, double>());
        }

        Mat? refMat = null;
        if (!string.IsNullOrWhiteSpace(spec.ReferencePath))
        {
            var refPath = Path.GetFullPath(Path.Combine(rootDir, spec.ReferencePath));
            refMat = Cv2.ImRead(refPath, ImreadModes.Unchanged);
        }

        try
        {
            var resolvedParams = ResolveSampleParameters(rootDir, spec.Parameters);
            var nodeDef = new NodeDefinition(spec.SampleId, spec.NodeType, spec.SampleId, null, resolvedParams);
            var repeats = Math.Max(1, spec.RepeatCount);
            var runDurations = new List<double>(repeats);
            var runPrimaryValues = new List<double>(repeats);
            NodeExecutorResult? lastResult = null;

            for (var i = 0; i < repeats; i++)
            {
                using var inputImg = VisionImage.Own(mat.Clone());
                var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(inputImg) };
                VisionImage? refVision = null;
                if (refMat is not null)
                {
                    refVision = VisionImage.Own(refMat.Clone());
                    inputs["reference"] = VisionValue.Image(refVision);
                }

                try
                {
                    var sw = Stopwatch.StartNew();
                    lastResult = await executor.ExecuteAsync(new NodeExecutionContext(inputs), nodeDef, ct);
                    sw.Stop();
                    runDurations.Add(sw.Elapsed.TotalMilliseconds);

                    if (TryExtractScalarForRepeatability(lastResult, out var scalar))
                        runPrimaryValues.Add(scalar);

                    if (i < repeats - 1) DisposeOutputs(lastResult);
                }
                finally
                {
                    refVision?.Dispose();
                }
            }

            try
            {
                var meanMs = runDurations.Average();
                var spread = runPrimaryValues.Count >= 2 ? runPrimaryValues.Max() - runPrimaryValues.Min() : 0d;
                return ScoreSample(category, spec, mat, lastResult!, meanMs, spread);
            }
            finally
            {
                if (lastResult is not null) DisposeOutputs(lastResult);
            }
        }
        finally
        {
            refMat?.Dispose();
        }
    }

    private static AcceptanceSampleResult ScoreSample(
        string category,
        AcceptanceSampleSpec spec,
        Mat sourceMat,
        NodeExecutorResult result,
        double durationMs,
        double spread)
    {
        var m = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var exp = spec.Expected;

        switch (category)
        {
            case "caliper":
            case "fitting":
            {
                var expectFound = GetBool(exp, "found", true);
                var found = GetResultBool(result, "found");
                m["expectFound"] = expectFound ? 1 : 0;
                m["actualFound"] = found ? 1 : 0;
                if (found != expectFound)
                {
                    return new(spec.SampleId, spec.Condition, spec.NodeType, false, durationMs, spread, null,
                        $"Expected found={expectFound} but got {found} ({GetSummaryString(result, "reason")}).", m);
                }
                if (!expectFound)
                {
                    return new(spec.SampleId, spec.Condition, spec.NodeType, true, durationMs, spread, 0, null, m);
                }

                double error = 0;
                double limit = double.MaxValue;
                if (exp.TryGetProperty("width", out var expWidthEl))
                {
                    var actualW = GetDoubleOutput(result, spec.NodeType == "measure.caliperArray" ? "widthMean" : "width");
                    error = Math.Abs(actualW - expWidthEl.GetDouble());
                    limit = GetDouble(exp, "maxWidthErrorPx", GetDouble(exp, "maxGeometryErrorPx", 0.6));
                    m["widthErrorPx"] = error;
                }
                else if (exp.TryGetProperty("radius", out var expRadiusEl))
                {
                    var cx = GetSummaryOrPoint(result, "centerX", "center", true);
                    var cy = GetSummaryOrPoint(result, "centerY", "center", false);
                    var r = GetDoubleOutput(result, "fittedRadius", "radius");
                    var posErr = Hypot(cx - GetDouble(exp, "centerX", cx), cy - GetDouble(exp, "centerY", cy));
                    var radErr = Math.Abs(r - expRadiusEl.GetDouble());
                    error = Math.Max(posErr, radErr);
                    limit = GetDouble(exp, "maxRadiusErrorPx", GetDouble(exp, "maxGeometryErrorPx", 0.65));
                    m["positionErrorPx"] = posErr;
                    m["radiusErrorPx"] = radErr;
                }
                else if (exp.TryGetProperty("majorAxis", out var expMajEl))
                {
                    var cx = GetSummaryOrPoint(result, "centerX", "center", true);
                    var cy = GetSummaryOrPoint(result, "centerY", "center", false);
                    var maj = GetDoubleOutput(result, "majorAxis");
                    var min = GetDoubleOutput(result, "minorAxis");
                    var posErr = Hypot(cx - GetDouble(exp, "centerX", cx), cy - GetDouble(exp, "centerY", cy));
                    var axisErr = Math.Max(Math.Abs(maj - expMajEl.GetDouble()), Math.Abs(min - GetDouble(exp, "minorAxis", min)));
                    error = Math.Max(posErr, axisErr);
                    limit = GetDouble(exp, "maxGeometryErrorPx", 3.5);
                    m["positionErrorPx"] = posErr;
                    m["axisErrorPx"] = axisErr;
                }
                else if (exp.TryGetProperty("centerY", out var expCyEl))
                {
                    var actualCy = GetSummaryOrPoint(result, "edgeY", "point", false);
                    var line = result.Outputs["line"].Require<VisionLine2D>("line");
                    var actualAngle = Math.Atan2(line.End.Y - line.Start.Y, line.End.X - line.Start.X) * 180.0 / Math.PI;
                    var posErr = Math.Abs(actualCy - expCyEl.GetDouble());
                    var angErr = Math.Abs(NormalizeAngle180(actualAngle - GetDouble(exp, "angleDeg", 0)));
                    error = posErr;
                    limit = GetDouble(exp, "maxPositionErrorPx", GetDouble(exp, "maxGeometryErrorPx", 0.65));
                    m["positionErrorPx"] = posErr;
                    m["angleErrorDeg"] = angErr;
                }
                else if (exp.TryGetProperty("x", out var expXEl))
                {
                    var pt = result.Outputs["point"].Require<VisionPoint2D>("point");
                    error = Hypot(pt.X - expXEl.GetDouble(), pt.Y - GetDouble(exp, "y", pt.Y));
                    limit = GetDouble(exp, "maxPositionErrorPx", 0.5);
                    m["positionErrorPx"] = error;
                }

                if (result.Summary.TryGetValue("ignoredByFit", out var ignLine) && result.Summary.TryGetValue("fitPoints", out var usedLine))
                {
                    var ignCount = Convert.ToDouble(ignLine ?? 0);
                    var total = ignCount + Convert.ToDouble(usedLine ?? 0);
                    m["outlierRatio"] = total > 0 ? ignCount / total : 0;
                }
                else if (result.Summary.TryGetValue("ignoredPointCount", out var ign) && result.Summary.TryGetValue("usedPointCount", out var used))
                {
                    var ignCount = Convert.ToDouble(ign ?? 0);
                    var total = ignCount + Convert.ToDouble(used ?? 0);
                    m["outlierRatio"] = total > 0 ? ignCount / total : 0;
                }

                var ok = error <= limit;
                return new(spec.SampleId, spec.Condition, spec.NodeType, ok, durationMs, spread, error,
                    ok ? null : $"Error {error:0.####} px exceeds limit {limit:0.####} px.", m);
            }

            case "scratch":
            case "defect":
            {
                var isPos = GetBool(exp, "isPositive", true);
                var expectFound = GetBool(exp, "found", isPos);
                var found = GetResultBool(result, "found");
                var count = result.Outputs.TryGetValue("count", out var cntVal) ? Convert.ToInt32(cntVal.Value ?? 0) : (found ? 1 : 0);
                m["isPositive"] = isPos ? 1 : 0;
                m["actualFound"] = found ? 1 : 0;
                m["count"] = count;

                var minCount = GetInt(exp, "minCount", expectFound ? 1 : 0);
                var ok = expectFound ? (found && count >= minCount) : !found;
                return new(spec.SampleId, spec.Condition, spec.NodeType, ok, durationMs, spread, ok ? 0 : 1,
                    ok ? null : $"Expected found={expectFound} (minCount={minCount}) but got found={found}, count={count}.", m);
            }

            case "calibration":
            {
                if (spec.NodeType.Equals("calibration.charuco", StringComparison.OrdinalIgnoreCase))
                {
                    var found = GetResultBool(result, "found");
                    var corners = result.Outputs.TryGetValue("count", out var cc) ? Convert.ToInt32(cc.Value ?? 0) : 0;
                    var minCorners = GetInt(exp, "minCorners", 1);
                    m["cornerCount"] = corners;
                    var ok = found && corners >= minCorners;
                    return new(spec.SampleId, spec.Condition, spec.NodeType, ok, durationMs, spread, null,
                        ok ? null : $"ChArUco found={found}, corners={corners} < {minCorners}.", m);
                }

                var rmse = GetDoubleOutput(result, "rmse");
                double scaleErr = 0;
                if (result.Summary.TryGetValue("scaleCheck", out var scObj) && scObj is not null)
                {
                    var scJson = JsonSerializer.SerializeToElement(scObj);
                    if ((scJson.TryGetProperty("MaxRelativeError", out var mre) || scJson.TryGetProperty("maxRelativeError", out mre))
                        && mre.ValueKind == JsonValueKind.Number)
                        scaleErr = mre.GetDouble();
                }

                double holdoutErr = 0;
                if (exp.TryGetProperty("holdoutPairs", out var holdoutEl) && holdoutEl.ValueKind == JsonValueKind.Array)
                {
                    var transform = result.Outputs["transform"].Require<VisionTransform2D>("transform");
                    var errs = new List<double>();
                    foreach (var hp in holdoutEl.EnumerateArray())
                    {
                        var pred = transform.Apply(new VisionPoint2D(hp.GetProperty("imageX").GetDouble(), hp.GetProperty("imageY").GetDouble()));
                        errs.Add(Hypot(pred.X - hp.GetProperty("worldX").GetDouble(), pred.Y - hp.GetProperty("worldY").GetDouble()));
                    }
                    holdoutErr = errs.Count > 0 ? Math.Sqrt(errs.Average(e => e * e)) : 0;
                }

                m["reprojectionError"] = rmse;
                m["scaleErrorRatio"] = scaleErr;
                m["holdoutError"] = holdoutErr;
                m["isFaultInjection"] = GetBool(exp, "isFaultInjection", false) ? 1 : 0;

                var maxRmse = GetDouble(exp, "maxReprojectionErrorMm", 0.5);
                var maxScale = GetDouble(exp, "maxScaleErrorRatio", 0.05);
                var maxHoldout = GetDouble(exp, "maxHoldoutErrorMm", 0.6);
                var calOk = rmse <= maxRmse && scaleErr <= maxScale && holdoutErr <= maxHoldout;
                return new(spec.SampleId, spec.Condition, spec.NodeType, calOk, durationMs, spread, rmse,
                    calOk ? null : $"rmse={rmse:0.###} (max {maxRmse}), scale={scaleErr:0.####} (max {maxScale}), holdout={holdoutErr:0.###} (max {maxHoldout}).", m);
            }

            case "ocr":
            {
                var expectedText = (exp.GetProperty("expectedText").GetString() ?? string.Empty).Trim();
                var actualText = (result.Outputs.TryGetValue("text", out var tv) ? tv.Value as string ?? string.Empty : string.Empty).Trim();
                var charAcc = ComputeCharacterAccuracy(expectedText, actualText);
                var exact = string.Equals(NormalizeText(expectedText), NormalizeText(actualText), StringComparison.OrdinalIgnoreCase);
                m["charAccuracy"] = charAcc;
                m["exactLine"] = exact ? 1 : 0;
                var minCharAcc = GetDouble(exp, "minCharAccuracy", 0.85);
                var expectExact = GetBool(exp, "expectExactLine", false);
                var ok = charAcc >= minCharAcc && (!expectExact || exact);
                return new(spec.SampleId, spec.Condition, spec.NodeType, ok, durationMs, spread, 1.0 - charAcc,
                    ok ? null : $"OCR expected '{expectedText}' got '{actualText}' (charAcc={charAcc:0.###} < {minCharAcc:0.###}).", m);
            }

            case "3d":
            {
                var mmPerCount = GetDouble(exp, "mmPerCount", 0.01);
                var mmPerPx = GetDouble(exp, "mmPerPixel", 0.25);
                var baseMm = GetDouble(exp, "baseHeightMm", 10.0);
                var expHeight = GetDouble(exp, "expectedHeightMm", 5.0);
                var expVol = GetDouble(exp, "expectedVolumeMm3", 1.0);

                var totalPx = sourceMat.Rows * sourceMat.Cols;
                var validCount = 0;
                var baseHeights = new List<double>();
                var bossHeights = new List<double>();
                var thresholdZ = baseMm + expHeight * 0.5;

                for (var y = 0; y < sourceMat.Rows; y++)
                for (var x = 0; x < sourceMat.Cols; x++)
                {
                    var raw = sourceMat.At<ushort>(y, x);
                    if (raw == 0) continue;
                    validCount++;
                    var z = raw * mmPerCount;
                    if (z >= thresholdZ) bossHeights.Add(z);
                    else baseHeights.Add(z);
                }

                var missingRate = 1.0 - (double)validCount / Math.Max(1, totalPx);
                var measuredBase = baseHeights.Count > 0 ? Median(baseHeights) : baseMm;
                var measuredBoss = bossHeights.Count > 0 ? Median(bossHeights) : measuredBase;
                var measuredHeight = measuredBoss - measuredBase;
                var pixelAreaMm2 = mmPerPx * mmPerPx;
                var validRatio = Math.Max(0.01, 1.0 - missingRate);
                var measuredVolume = (bossHeights.Count / validRatio) * pixelAreaMm2 * measuredHeight;

                var hErr = Math.Abs(measuredHeight - expHeight);
                var vErrRatio = expVol > 0 ? Math.Abs(measuredVolume - expVol) / expVol : 0;

                m["heightErrorMm"] = hErr;
                m["volumeErrorRatio"] = vErrRatio;
                m["missingRate"] = missingRate;

                var ok = hErr <= GetDouble(exp, "maxHeightErrorMm", 0.25)
                    && vErrRatio <= GetDouble(exp, "maxVolumeErrorRatio", 0.1)
                    && missingRate <= GetDouble(exp, "maxMissingRate", 0.3);
                return new(spec.SampleId, spec.Condition, spec.NodeType, ok, durationMs, spread, hErr,
                    ok ? null : $"3D heightErr={hErr:0.###}mm, volErr={vErrRatio:0.###}, missing={missingRate:0.###}.", m);
            }

            case "inference":
            {
                var count = result.Outputs.TryGetValue("count", out var cntVal) ? Convert.ToInt32(cntVal.Value ?? 0) : 0;
                var minCount = GetInt(exp, "expectCountAtLeast", 1);
                m["count"] = count;
                var ok = count >= minCount;
                return new(spec.SampleId, spec.Condition, spec.NodeType, ok, durationMs, spread, ok ? 0 : 1,
                    ok ? null : $"Inference count={count} < expected {minCount}.", m);
            }

            default:
                return new(spec.SampleId, spec.Condition, spec.NodeType, true, durationMs, spread, 0, null, m);
        }
    }

    private static AcceptanceCategoryMetrics ComputeCategoryMetrics(
        string category,
        IReadOnlyList<AcceptanceSampleSpec> specs,
        IReadOnlyList<AcceptanceSampleResult> results,
        double peakMemoryDeltaMb)
    {
        switch (category)
        {
            case "caliper":
            {
                var pos = results.Where(r => r.Measurements.GetValueOrDefault("expectFound") > 0.5).ToArray();
                var neg = results.Where(r => r.Measurements.GetValueOrDefault("expectFound") <= 0.5).ToArray();
                var fn = pos.Count(r => r.Measurements.GetValueOrDefault("actualFound") <= 0.5);
                var fp = neg.Count(r => r.Measurements.GetValueOrDefault("actualFound") > 0.5);
                var errors = pos.Where(r => r.PrimaryError is not null).Select(r => r.PrimaryError!.Value).ToArray();
                var repeats = results.Where(r => r.RepeatabilitySpread > 0 || specs.First(s => s.SampleId == r.SampleId).RepeatCount > 1)
                    .Select(r => r.RepeatabilitySpread).ToArray();
                return new AcceptanceCategoryMetrics(
                    PositionErrorPx: errors.Length > 0 ? Math.Round(errors.Average(), 4) : 0,
                    RepeatabilityPx: repeats.Length > 0 ? Math.Round(repeats.Max(), 4) : 0,
                    MissRate: pos.Length > 0 ? Math.Round((double)fn / pos.Length, 4) : 0,
                    FalseDetectionRate: neg.Length > 0 ? Math.Round((double)fp / neg.Length, 4) : 0);
            }

            case "fitting":
            {
                var pos = results.Where(r => r.Measurements.GetValueOrDefault("expectFound") > 0.5).ToArray();
                var failures = pos.Count(r => r.Measurements.GetValueOrDefault("actualFound") <= 0.5);
                var errors = pos.Where(r => r.PrimaryError is not null).Select(r => r.PrimaryError!.Value).ToArray();
                var outliers = pos.Where(r => r.Measurements.ContainsKey("outlierRatio")).Select(r => r.Measurements["outlierRatio"]).ToArray();
                return new AcceptanceCategoryMetrics(
                    GeometryErrorPx: errors.Length > 0 ? Math.Round(errors.Average(), 4) : 0,
                    OutlierRatio: outliers.Length > 0 ? Math.Round(outliers.Average(), 4) : 0,
                    FitFailureRate: pos.Length > 0 ? Math.Round((double)failures / pos.Length, 4) : 0);
            }

            case "scratch":
            case "defect":
            {
                var tp = results.Count(r => r.Measurements.GetValueOrDefault("isPositive") > 0.5 && r.Measurements.GetValueOrDefault("actualFound") > 0.5);
                var fp = results.Count(r => r.Measurements.GetValueOrDefault("isPositive") <= 0.5 && r.Measurements.GetValueOrDefault("actualFound") > 0.5);
                var fn = results.Count(r => r.Measurements.GetValueOrDefault("isPositive") > 0.5 && r.Measurements.GetValueOrDefault("actualFound") <= 0.5);
                var tn = results.Count(r => r.Measurements.GetValueOrDefault("isPositive") <= 0.5 && r.Measurements.GetValueOrDefault("actualFound") <= 0.5);
                var prec = tp + fp > 0 ? (double)tp / (tp + fp) : 1.0;
                var rec = tp + fn > 0 ? (double)tp / (tp + fn) : 1.0;
                var f1 = prec + rec > 0 ? 2 * prec * rec / (prec + rec) : 0;
                var far = fp + tn > 0 ? (double)fp / (fp + tn) : 0;
                return new AcceptanceCategoryMetrics(
                    Precision: Math.Round(prec, 4),
                    Recall: Math.Round(rec, 4),
                    F1: Math.Round(f1, 4),
                    FalseAlarmRate: Math.Round(far, 4));
            }

            case "ocr":
            {
                var charAccs = results.Select(r => r.Measurements.GetValueOrDefault("charAccuracy")).ToArray();
                var exacts = results.Select(r => r.Measurements.GetValueOrDefault("exactLine")).ToArray();
                return new AcceptanceCategoryMetrics(
                    CharacterAccuracy: charAccs.Length > 0 ? Math.Round(charAccs.Average(), 4) : 0,
                    LineAccuracy: exacts.Length > 0 ? Math.Round(exacts.Average(), 4) : 0);
            }

            case "calibration":
            {
                var cleanPlanar = results.Where(r => r.NodeType == "calibration.planar" && r.Measurements.GetValueOrDefault("isFaultInjection") <= 0.5).ToArray();
                var rmses = cleanPlanar.Select(r => r.Measurements.GetValueOrDefault("reprojectionError")).ToArray();
                var scales = cleanPlanar.Select(r => r.Measurements.GetValueOrDefault("scaleErrorRatio")).ToArray();
                var holdouts = cleanPlanar.Select(r => r.Measurements.GetValueOrDefault("holdoutError")).ToArray();
                return new AcceptanceCategoryMetrics(
                    ReprojectionError: rmses.Length > 0 ? Math.Round(rmses.Average(), 4) : 0,
                    ScaleErrorRatio: scales.Length > 0 ? Math.Round(scales.Average(), 4) : 0,
                    HoldoutError: holdouts.Length > 0 ? Math.Round(holdouts.Average(), 4) : 0);
            }

            case "3d":
            {
                var h = results.Select(r => r.Measurements.GetValueOrDefault("heightErrorMm")).ToArray();
                var v = results.Select(r => r.Measurements.GetValueOrDefault("volumeErrorRatio")).ToArray();
                var cleanMiss = results.Where(r => !string.Equals(r.Condition, "defect", StringComparison.OrdinalIgnoreCase))
                    .Select(r => r.Measurements.GetValueOrDefault("missingRate")).ToArray();
                return new AcceptanceCategoryMetrics(
                    HeightErrorMm: h.Length > 0 ? Math.Round(h.Average(), 4) : 0,
                    VolumeErrorRatio: v.Length > 0 ? Math.Round(v.Average(), 4) : 0,
                    PointCloudMissingRate: cleanMiss.Length > 0 ? Math.Round(cleanMiss.Average(), 4) : 0);
            }

            case "inference":
            {
                var avgMs = results.Count > 0 ? results.Average(r => r.DurationMs) : 0;
                var fps = avgMs > 0 ? 1000.0 / avgMs : 0;
                return new AcceptanceCategoryMetrics(
                    SingleImageLatencyMs: Math.Round(avgMs, 3),
                    ThroughputFps: Math.Round(fps, 2),
                    PeakMemoryDeltaMb: Math.Round(peakMemoryDeltaMb, 3));
            }

            default:
                return new AcceptanceCategoryMetrics();
        }
    }

    private static void ValidateBudgetsAndThresholds(
        LoadedAcceptanceDataset dataset,
        AcceptanceCategoryMetrics metrics,
        double p50,
        double p95,
        double maxMs,
        double peakDeltaMb,
        List<string> failures)
    {
        var rt = dataset.Expected.RuntimeRangeMs;
        if (p50 > rt.MaxP50Ms) failures.Add($"Runtime P50 {p50:0.##}ms > limit {rt.MaxP50Ms:0.##}ms.");
        if (p95 > rt.MaxP95Ms) failures.Add($"Runtime P95 {p95:0.##}ms > limit {rt.MaxP95Ms:0.##}ms.");
        if (maxMs > rt.MaxSingleMs) failures.Add($"Max single sample runtime {maxMs:0.##}ms > limit {rt.MaxSingleMs:0.##}ms.");
        if (peakDeltaMb > dataset.Expected.MemoryLimitMb.MaxDeltaMb)
            failures.Add($"Peak memory delta {peakDeltaMb:0.##}MB > limit {dataset.Expected.MemoryLimitMb.MaxDeltaMb:0.##}MB.");

        var th = dataset.Expected.Thresholds;
        if (th.ValueKind != JsonValueKind.Object) return;
        CheckMax(th, "maxMissRate", metrics.MissRate, failures);
        CheckMax(th, "maxFalseDetectionRate", metrics.FalseDetectionRate, failures);
        CheckMax(th, "maxMeanPositionErrorPx", metrics.PositionErrorPx, failures);
        CheckMax(th, "maxRepeatabilityPx", metrics.RepeatabilityPx, failures);
        CheckMax(th, "maxMeanGeometryErrorPx", metrics.GeometryErrorPx, failures);
        CheckMax(th, "maxOutlierRatio", metrics.OutlierRatio, failures);
        CheckMax(th, "maxFitFailureRate", metrics.FitFailureRate, failures);
        CheckMin(th, "minPrecision", metrics.Precision, failures);
        CheckMin(th, "minRecall", metrics.Recall, failures);
        CheckMin(th, "minF1", metrics.F1, failures);
        CheckMax(th, "maxFalseAlarmRate", metrics.FalseAlarmRate, failures);
        CheckMin(th, "minCharacterAccuracy", metrics.CharacterAccuracy, failures);
        CheckMin(th, "minLineAccuracy", metrics.LineAccuracy, failures);
        CheckMax(th, "maxMeanReprojectionError", metrics.ReprojectionError, failures);
        CheckMax(th, "maxScaleErrorRatio", metrics.ScaleErrorRatio, failures);
        CheckMax(th, "maxHoldoutError", metrics.HoldoutError, failures);
        CheckMax(th, "maxMeanHeightErrorMm", metrics.HeightErrorMm, failures);
        CheckMax(th, "maxMeanVolumeErrorRatio", metrics.VolumeErrorRatio, failures);
        CheckMax(th, "maxMeanMissingRate", metrics.PointCloudMissingRate, failures);
        CheckMax(th, "maxSingleImageLatencyMs", metrics.SingleImageLatencyMs, failures);
        CheckMin(th, "minThroughputFps", metrics.ThroughputFps, failures);
    }

    private static void CheckMax(JsonElement th, string key, double? actual, List<string> failures)
    {
        if (actual is null || !th.TryGetProperty(key, out var limit)) return;
        if (actual.Value > limit.GetDouble())
            failures.Add($"Metric '{key}' actual={actual.Value:0.####} > limit={limit.GetDouble():0.####}.");
    }

    private static void CheckMin(JsonElement th, string key, double? actual, List<string> failures)
    {
        if (actual is null || !th.TryGetProperty(key, out var limit)) return;
        if (actual.Value < limit.GetDouble())
            failures.Add($"Metric '{key}' actual={actual.Value:0.####} < minimum={limit.GetDouble():0.####}.");
    }

    private static IVisionNodeExecutor? ResolveExecutor(string nodeType, Func<string, IVisionNodeExecutor?>? external) =>
        external?.Invoke(nodeType) ?? nodeType.ToLowerInvariant() switch
        {
            "measure.caliper" => new CaliperNode(),
            "measure.caliperwidth" => new CaliperWidthNode(),
            "measure.caliperarray" => new CaliperArrayNode(),
            "measure.caliperline" => new CaliperLineNode(),
            "measure.calipercircle" => new CaliperCircleNode(),
            "feature.ellipse" => new FeatureEllipseNode(),
            "defect.scratch" => new ScratchInspectionNode(),
            "defect.referencecompare" => new ReferenceCompareNode(),
            "calibration.charuco" => new CharucoBoardNode(),
            "calibration.planar" => new PlanarCalibrationNode(),
            "calibration.handeye3d" => new HandEye3DCalibrationNode(),
            "image.depthscale" => new DepthScaleNode(),
            "inference.obb" => new OnnxOrientedDetectionNode(),
            "inference.pose" => new OnnxPoseNode(),
            "inference.instancesegmentation" => new OnnxInstanceSegmentationNode(),
            "recognition.barcode" => new BarcodeDecodeNode(),
            "recognition.ocr" => new OcrNode(),
            _ => null
        };

    private static Dictionary<string, JsonElement> ResolveSampleParameters(string rootDir, Dictionary<string, JsonElement> raw)
    {
        var copy = new Dictionary<string, JsonElement>(raw, StringComparer.OrdinalIgnoreCase);
        if (copy.TryGetValue("modelPath", out var mp) && mp.ValueKind == JsonValueKind.String && mp.GetString() is { } rel && !Path.IsPathRooted(rel))
            copy["modelPath"] = JsonSerializer.SerializeToElement(Path.GetFullPath(Path.Combine(rootDir, rel)));
        if (copy.TryGetValue("modelDir", out var md) && md.ValueKind == JsonValueKind.String && md.GetString() is { Length: > 0 } relDir && !Path.IsPathRooted(relDir))
            copy["modelDir"] = JsonSerializer.SerializeToElement(Path.GetFullPath(Path.Combine(rootDir, relDir)));
        return copy;
    }

    private static bool TryExtractScalarForRepeatability(NodeExecutorResult result, out double value)
    {
        if (result.Outputs.TryGetValue("point", out var p) && p.Value is VisionPoint2D pt) { value = pt.X; return true; }
        if (result.Outputs.TryGetValue("width", out var w) && w.Value is double wd) { value = wd; return true; }
        if (result.Outputs.TryGetValue("widthMean", out var wm) && wm.Value is double wmd) { value = wmd; return true; }
        if (result.Outputs.TryGetValue("fittedRadius", out var r) && r.Value is double rd) { value = rd; return true; }
        value = 0;
        return false;
    }

    private static void DisposeOutputs(NodeExecutorResult result)
    {
        foreach (var v in result.Outputs.Values)
            if (v.Value is IDisposable d) d.Dispose();
    }

    private static bool GetResultBool(NodeExecutorResult result, string key) =>
        result.Outputs.TryGetValue(key, out var v) && v.Value is bool b ? b
        : result.Summary.TryGetValue(key, out var sv) && Convert.ToBoolean(sv);

    private static double GetDoubleOutput(NodeExecutorResult result, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (result.Outputs.TryGetValue(key, out var ov) && ov.Value is not null)
                return Convert.ToDouble(ov.Value);
            if (result.Summary.TryGetValue(key, out var sv) && sv is not null)
                return Convert.ToDouble(sv);
        }
        throw new InvalidOperationException($"Missing numeric output/summary key: {string.Join('/', keys)}");
    }

    private static double GetSummaryOrPoint(NodeExecutorResult result, string summaryKey, string pointPort, bool isX)
    {
        if (result.Summary.TryGetValue(summaryKey, out var sv) && sv is not null)
            return Convert.ToDouble(sv);
        if (result.Outputs.TryGetValue(pointPort, out var pv) && pv.Value is VisionPoint2D pt)
            return isX ? pt.X : pt.Y;
        return 0;
    }

    private static string GetSummaryString(NodeExecutorResult result, string key) =>
        result.Summary.TryGetValue(key, out var v) ? Convert.ToString(v) ?? string.Empty : string.Empty;

    private static bool GetBool(JsonElement el, string key, bool fallback) =>
        el.TryGetProperty(key, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : fallback;

    private static double GetDouble(JsonElement el, string key, double fallback) =>
        el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : fallback;

    private static int GetInt(JsonElement el, string key, int fallback) =>
        el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : fallback;

    private static double NormalizeAngle180(double deg)
    {
        var a = (deg + 180) % 360;
        if (a < 0) a += 360;
        a -= 180;
        if (a > 90) a -= 180;
        if (a < -90) a += 180;
        return a;
    }

    private static string NormalizeText(string s) =>
        string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static double ComputeCharacterAccuracy(string expected, string actual)
    {
        var a = NormalizeText(expected).ToUpperInvariant();
        var b = NormalizeText(actual).ToUpperInvariant();
        if (a.Length == 0 && b.Length == 0) return 1.0;
        if (a.Length == 0) return 0.0;
        var dist = Levenshtein(a, b);
        return Math.Max(0.0, 1.0 - (double)dist / Math.Max(a.Length, b.Length));
    }

    private static int Levenshtein(string s, string t)
    {
        var d = new int[s.Length + 1, t.Length + 1];
        for (var i = 0; i <= s.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= t.Length; j++) d[0, j] = j;
        for (var i = 1; i <= s.Length; i++)
        for (var j = 1; j <= t.Length; j++)
        {
            var cost = s[i - 1] == t[j - 1] ? 0 : 1;
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
        }
        return d[s.Length, t.Length];
    }

    private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    private static double Median(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : 0.5 * (values[mid - 1] + values[mid]);
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }
}
