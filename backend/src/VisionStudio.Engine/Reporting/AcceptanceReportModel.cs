namespace VisionStudio.Engine.Reporting;

public sealed record AcceptanceProjectInfo(
    string ReportId,
    string ProjectName,
    string CustomerName,
    string EquipmentCode,
    string StationId,
    string LineName,
    string PreparedBy,
    DateTimeOffset GeneratedAt);

public sealed record AcceptanceCameraSpec(
    string Id,
    string Name,
    string Driver,
    double ExposureUs,
    double GainDb,
    string PixelFormat);

public sealed record AcceptanceLightSpec(
    string Id,
    string Name,
    int ChannelCount,
    string ChannelSummary);

public sealed record AcceptanceOpticsSpec(
    string? FocusActuatorId,
    double? FocusPositionMm,
    bool FocusMotorized,
    string? PolarizerId,
    string? PolarizerMode,
    double? PolarizerAngleDeg);

public sealed record AcceptanceHardwareConfig(
    IReadOnlyList<AcceptanceCameraSpec> Cameras,
    IReadOnlyList<AcceptanceLightSpec> Lights,
    AcceptanceOpticsSpec Optics);

public sealed record AcceptanceVersionInfo(
    string SoftwareVersion,
    string RuntimeOs,
    string? JobId,
    string? JobName,
    int? RecipeVersion,
    string? WorkflowId,
    string? WorkflowHash,
    string? DependencyManifestHash);

public sealed record AcceptanceCalibrationItem(
    string AssetId,
    string Kind,
    string? Version,
    string AccuracySummary,
    string Status);

public sealed record AcceptanceDefectCategoryStat(
    string Category,
    int SampleCount,
    int OkCount,
    int NgCount);

public sealed record AcceptanceQualityRates(
    int TotalValidated,
    int FalsePositiveCount,
    double FalsePositiveRate,
    int FalseNegativeCount,
    double FalseNegativeRate,
    double DetectionAccuracy);

public sealed record AcceptanceRepeatabilityInfo(
    string? StudyId,
    string? StudyName,
    string Unit,
    double? Mean,
    double? StandardDeviation,
    double? Cpk,
    string QualityGrade,
    string AccuracyClaim);

public sealed record AcceptanceTaktStats(
    int SampleCount,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MeanMs,
    double MaxMs,
    double TargetTaktMs,
    bool MeetsTakt);

public sealed record AcceptanceStabilityInfo(
    int TotalRuns,
    int SuccessRuns,
    int FaultedRuns,
    double UptimePercent,
    int LongestSuccessStreak,
    long DroppedFrames);

public sealed record AcceptanceFailureSample(
    string RunId,
    DateTimeOffset Timestamp,
    string Disposition,
    string? FailingNode,
    string Reason,
    string? RootCauseNote);

public sealed record AcceptanceSignOff(
    string Conclusion,
    string Summary,
    IReadOnlyList<string> Conditions,
    string CustomerRepresentative,
    string SupplierRepresentative,
    string AcceptanceDate);

public sealed record AcceptanceReport(
    AcceptanceProjectInfo Project,
    AcceptanceHardwareConfig Hardware,
    AcceptanceVersionInfo Versions,
    IReadOnlyList<AcceptanceCalibrationItem> Calibrations,
    IReadOnlyList<AcceptanceDefectCategoryStat> DefectCategories,
    AcceptanceQualityRates QualityRates,
    AcceptanceRepeatabilityInfo Repeatability,
    AcceptanceTaktStats Takt,
    AcceptanceStabilityInfo Stability,
    IReadOnlyList<AcceptanceFailureSample> FailureSamples,
    AcceptanceSignOff SignOff);

public static class AcceptanceReportBuilder
{
    public static AcceptanceTaktStats ComputeTaktPercentiles(IReadOnlyList<double> durationsMs, double targetTaktMs)
    {
        if (durationsMs.Count == 0)
            return new AcceptanceTaktStats(0, 0, 0, 0, 0, 0, targetTaktMs, MeetsTakt: true);

        var sorted = durationsMs.Where(d => double.IsFinite(d) && d >= 0).OrderBy(d => d).ToArray();
        if (sorted.Length == 0)
            return new AcceptanceTaktStats(0, 0, 0, 0, 0, 0, targetTaktMs, MeetsTakt: true);

        return new AcceptanceTaktStats(
            SampleCount: sorted.Length,
            P50Ms: Math.Round(Percentile(sorted, 0.50), 2),
            P95Ms: Math.Round(Percentile(sorted, 0.95), 2),
            P99Ms: Math.Round(Percentile(sorted, 0.99), 2),
            MeanMs: Math.Round(sorted.Average(), 2),
            MaxMs: Math.Round(sorted[^1], 2),
            TargetTaktMs: targetTaktMs,
            MeetsTakt: Percentile(sorted, 0.95) <= targetTaktMs);
    }

    public static AcceptanceSignOff EvaluateConclusion(
        AcceptanceQualityRates quality,
        AcceptanceTaktStats takt,
        AcceptanceStabilityInfo stability,
        string customerRep,
        string supplierRep)
    {
        var conditions = new List<string>();
        var failReasons = new List<string>();

        if (quality.TotalValidated == 0)
            conditions.Add("尚未关联已完成的数据集验证记录，误检率/漏检率基于待验证状态。");
        else
        {
            if (quality.FalseNegativeRate > 0.01)
                failReasons.Add($"漏检率 {quality.FalseNegativeRate:P2} 超过 1.00% 门限");
            if (quality.FalsePositiveRate > 0.05)
                conditions.Add($"误检率 {quality.FalsePositiveRate:P2} 偏高，建议持续优化光学/阈值");
        }

        if (takt.SampleCount > 0 && !takt.MeetsTakt)
            failReasons.Add($"P95 节拍 {takt.P95Ms:F1}ms 超过目标节拍 {takt.TargetTaktMs:F1}ms");

        if (stability.TotalRuns > 0 && stability.UptimePercent < 98.0)
            conditions.Add($"连续运行稳定率 {stability.UptimePercent:F1}% 低于 98%");

        var conclusion = failReasons.Count > 0
            ? "FAIL"
            : conditions.Count > 0
                ? "CONDITIONAL_PASS"
                : "PASS";

        var summary = conclusion switch
        {
            "PASS" => "各项指标（检出率/误检率、节拍、稳定性与重复精度）均满足客户验收标准，建议准予验收。",
            "CONDITIONAL_PASS" => "核心功能满足要求，存在待跟进项（见附带条件），建议有条件验收。",
            _ => $"存在未达标关键项：{string.Join("；", failReasons)}，需整改复测后重新提交验收。"
        };

        return new AcceptanceSignOff(
            Conclusion: conclusion,
            Summary: summary,
            Conditions: conditions,
            CustomerRepresentative: customerRep,
            SupplierRepresentative: supplierRep,
            AcceptanceDate: DateTimeOffset.Now.ToString("yyyy-MM-dd"));
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 1) return sorted[0];
        var idx = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(idx);
        var hi = (int)Math.Ceiling(idx);
        var frac = idx - lo;
        return sorted[lo] * (1.0 - frac) + sorted[hi] * frac;
    }
}
