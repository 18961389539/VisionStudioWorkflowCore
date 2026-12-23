namespace VisionStudio.AI.RootCause;

public sealed record SignalTrendDelta(
    string MetricName,
    double BaselineMean,
    double AnomalyMean,
    double RelativeDeltaPercent,
    double AbsoluteDelta,
    bool ChangedSignificantly);

public sealed record ImageQualityTrendSummary(
    SignalTrendDelta? Exposure,
    SignalTrendDelta? Gain,
    SignalTrendDelta? MeanBrightness,
    SignalTrendDelta? Sharpness,
    SignalTrendDelta? EdgeStrength,
    SignalTrendDelta? CircleInliers,
    SignalTrendDelta? TemplateMatchScore,
    SignalTrendDelta? PartOffsetMagnitude,
    SignalTrendDelta? PlcCycleTimeMs,
    int BaselineDroppedFrames,
    int AnomalyDroppedFrames,
    IReadOnlyDictionary<string, (double BaselineRate, double AnomalyRate)> DefectRateChanges);

/// <summary>对比基线期与异常期的图像质量、相机曝光/增益、模板匹配、工件偏移、缺陷分布、PLC节拍与丢帧趋势。</summary>
public static class ImageQualityTrendAnalyzer
{
    public static ImageQualityTrendSummary Analyze(
        IReadOnlyList<RootCauseObservationSample> baseline,
        IReadOnlyList<RootCauseObservationSample> anomaly)
    {
        var exposure = Compare("CameraExposureUs", baseline, anomaly, s => s.CameraExposureUs, minRelPercent: 3.0);
        var gain = Compare("CameraGain", baseline, anomaly, s => s.CameraGain, minRelPercent: 5.0);
        var brightness = Compare("MeanBrightness", baseline, anomaly, s => s.MeanBrightness, minRelPercent: 8.0);
        var sharpness = Compare("Sharpness", baseline, anomaly, s => s.Sharpness, minRelPercent: 10.0);
        var edgeStrength = Compare("EdgeStrength", baseline, anomaly, s => s.EdgeStrength, minRelPercent: 10.0);
        var circleInliers = Compare("CircleInliers", baseline, anomaly, s => s.CircleInliers, minRelPercent: 10.0);
        var templateScore = Compare("TemplateMatchScore", baseline, anomaly, s => s.TemplateMatchScore, minRelPercent: 8.0);
        var partOffset = Compare("PartOffsetMagnitude", baseline, anomaly,
            s => (s.PartOffsetX.HasValue || s.PartOffsetY.HasValue)
                ? Math.Sqrt((s.PartOffsetX ?? 0) * (s.PartOffsetX ?? 0) + (s.PartOffsetY ?? 0) * (s.PartOffsetY ?? 0))
                : null,
            minRelPercent: 20.0);
        var plcCycle = Compare("PlcCycleTimeMs", baseline, anomaly, s => s.PlcCycleTimeMs ?? s.CycleTimeMs, minRelPercent: 15.0);

        var baseDropped = baseline.Sum(s => Math.Max(0, s.DroppedFrames));
        var anomDropped = anomaly.Sum(s => Math.Max(0, s.DroppedFrames));

        var defectChanges = new Dictionary<string, (double BaselineRate, double AnomalyRate)>(StringComparer.OrdinalIgnoreCase);
        var allDefects = baseline.Concat(anomaly)
            .SelectMany(s => s.DefectTypes ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var defect in allDefects)
        {
            var baseRate = baseline.Count == 0 ? 0 : baseline.Count(s => s.DefectTypes?.Contains(defect, StringComparer.OrdinalIgnoreCase) == true) / (double)baseline.Count;
            var anomRate = anomaly.Count == 0 ? 0 : anomaly.Count(s => s.DefectTypes?.Contains(defect, StringComparer.OrdinalIgnoreCase) == true) / (double)anomaly.Count;
            if (anomRate - baseRate >= 0.02)
                defectChanges[defect] = (baseRate, anomRate);
        }

        return new ImageQualityTrendSummary(
            exposure, gain, brightness, sharpness, edgeStrength, circleInliers,
            templateScore, partOffset, plcCycle, baseDropped, anomDropped, defectChanges);
    }

    private static SignalTrendDelta? Compare(
        string name,
        IReadOnlyList<RootCauseObservationSample> baseline,
        IReadOnlyList<RootCauseObservationSample> anomaly,
        Func<RootCauseObservationSample, double?> selector,
        double minRelPercent)
    {
        var baseVals = baseline.Select(selector).Where(v => v.HasValue && double.IsFinite(v.Value)).Select(v => v!.Value).ToArray();
        var anomVals = anomaly.Select(selector).Where(v => v.HasValue && double.IsFinite(v.Value)).Select(v => v!.Value).ToArray();
        if (baseVals.Length == 0 || anomVals.Length == 0) return null;

        var baseMean = baseVals.Average();
        var anomMean = anomVals.Average();
        var absDelta = anomMean - baseMean;
        var relPercent = Math.Abs(baseMean) > 1e-9 ? (absDelta / Math.Abs(baseMean)) * 100.0 : (Math.Abs(absDelta) > 1e-9 ? 100.0 : 0.0);
        return new SignalTrendDelta(name, baseMean, anomMean, relPercent, absDelta, Math.Abs(relPercent) >= minRelPercent);
    }
}
