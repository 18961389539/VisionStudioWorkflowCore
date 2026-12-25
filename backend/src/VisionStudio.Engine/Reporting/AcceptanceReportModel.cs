using System.Globalization;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Reporting;

public sealed record AcceptanceProjectInfo(
    string ReportId,
    string ProjectName,
    string CustomerName,
    string EquipmentCode,
    string StationId,
    string LineName,
    string PreparedBy,
    DateTimeOffset GeneratedAt,
    string ReportType = "FAT");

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
    int NgCount,
    int UnlabeledCount = 0);

public sealed record AcceptanceQualityRates(
    int TotalValidated,
    int FalsePositiveCount,
    double? FalsePositiveRate,
    int FalseNegativeCount,
    double? FalseNegativeRate,
    double? DetectionAccuracy,
    QualityConfusionMatrix? ConfusionMatrix = null);

public sealed record AcceptanceRepeatabilityInfo(
    string? StudyId,
    string? StudyName,
    string Unit,
    double? Mean,
    double? StandardDeviation,
    double? Cpk,
    string QualityGrade,
    string AccuracyClaim,
    string? Status = null,
    string? ReasonCode = null,
    bool Required = false,
    bool Matched = false,
    bool Valid = false,
    string? Issue = null);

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
    double? UptimePercent,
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

/// <summary>验收报告证据绑定与拦截结果；任何 blocker 都会把正式结论降为 FAIL。</summary>
public sealed record AcceptanceEvidenceBinding(
    string StationId,
    string? TraceSource,
    int TraceCount,
    string? JobId,
    int? RecipeVersion,
    string? WorkflowHash,
    string? DependencyManifestHash,
    string? DatasetId,
    string? ValidationRunId,
    DateTimeOffset? From,
    DateTimeOffset? To,
    string? MetrologyStudyId,
    bool MetrologyRequired,
    bool MetrologyMatched,
    IReadOnlyList<string> Issues,
    IReadOnlyList<string> Blockers);

public sealed record AcceptanceNodeItem(
    string NodeId,
    string Name,
    string Type,
    int ParameterCount);

public sealed record AcceptanceParameterItem(
    string Target,
    string ValueSummary,
    string Source);

public sealed record AcceptanceTestSampleItem(
    string SampleId,
    string Source,
    string? ExpectedDisposition,
    string ActualDisposition,
    double DurationMs,
    string? Note = null);

public sealed record AcceptanceMeasurementItem(
    string MetricName,
    string Unit,
    double? Nominal,
    double? LowerTol,
    double? UpperTol,
    double? Mean,
    double? StdDev,
    double? Cpk,
    string Grade);

public sealed record AcceptanceExceptionRecord(
    string Source,
    string Code,
    string Severity,
    string Message,
    DateTimeOffset OccurredAt,
    string Status);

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
    AcceptanceSignOff SignOff,
    AcceptanceEvidenceBinding? Evidence = null,
    IReadOnlyList<AcceptanceNodeItem>? NodeInventory = null,
    IReadOnlyList<AcceptanceParameterItem>? ParameterInventory = null,
    IReadOnlyList<AcceptanceTestSampleItem>? TestSamples = null,
    IReadOnlyList<AcceptanceMeasurementItem>? MeasurementResults = null,
    IReadOnlyList<AcceptanceExceptionRecord>? ExceptionRecords = null);

public static class AcceptanceReportFormat
{
    public const string NoSample = "无样本";

    public static string Percent(double? value, string empty = NoSample)
        => value is { } rate
            ? rate.ToString("P2", CultureInfo.InvariantCulture)
            : empty;

    public static string PercentValue(double? value, string empty = NoSample)
        => value is { } rate
            ? $"{(rate * 100).ToString("F2", CultureInfo.InvariantCulture)}%"
            : empty;

    public static string Number(double? value, string format = "F2", string empty = "-")
        => value is { } number
            ? number.ToString(format, CultureInfo.InvariantCulture)
            : empty;
}

public static class AcceptanceReportBuilder
{
    public static AcceptanceTaktStats ComputeTaktPercentiles(IReadOnlyList<double> durationsMs, double targetTaktMs)
    {
        if (durationsMs.Count == 0)
            return new AcceptanceTaktStats(0, 0, 0, 0, 0, 0, targetTaktMs, MeetsTakt: false);

        var sorted = durationsMs.Where(d => double.IsFinite(d) && d >= 0).OrderBy(d => d).ToArray();
        if (sorted.Length == 0)
            return new AcceptanceTaktStats(0, 0, 0, 0, 0, 0, targetTaktMs, MeetsTakt: false);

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
        string supplierRep,
        AcceptanceRepeatabilityInfo? repeatability = null,
        IReadOnlyList<string>? blockers = null)
    {
        var conditions = new List<string>();
        var failReasons = new List<string>();
        if (blockers is { Count: > 0 })
            failReasons.AddRange(blockers);

        var matrix = quality.ConfusionMatrix;
        var falseNegativeRate = matrix is not null ? matrix.FalseNegativeRate : quality.FalseNegativeRate;
        var falsePositiveRate = matrix is not null ? matrix.FalsePositiveRate : quality.FalsePositiveRate;

        if (quality.TotalValidated == 0 || (matrix?.JudgedTotal ?? quality.TotalValidated) == 0)
            failReasons.Add("没有已判定的数据集验证样本，不能形成验收结论。");
        else
        {
            if (falseNegativeRate is not { } fnr)
                conditions.Add("无真 NG 样本，漏放率显示为无样本，不能据此宣称漏放达标。");
            else if (fnr > 0.01)
                failReasons.Add($"真 NG 漏放率 {AcceptanceReportFormat.Percent(fnr)} 超过 1.00% 门限");

            if (falsePositiveRate is not { } fpr)
                conditions.Add("无真 OK 样本，误检率显示为无样本，不能据此宣称误检达标。");
            else if (fpr > 0.05)
                conditions.Add($"真 OK 误检率 {AcceptanceReportFormat.Percent(fpr)} 偏高，建议持续优化光学/阈值");

            if (matrix is { AutomaticCoverage: { } coverage } && coverage < 0.99)
                conditions.Add($"自动判定覆盖率 {AcceptanceReportFormat.Percent(coverage)} 低于 99.00%，仍含待复核/异常/未知样本。");
        }

        if (takt.SampleCount == 0)
            failReasons.Add("验收时间窗内没有有效节拍样本。");
        else if (!takt.MeetsTakt)
            failReasons.Add($"P95 节拍 {takt.P95Ms:F1}ms 超过目标节拍 {takt.TargetTaktMs:F1}ms");

        if (stability.TotalRuns == 0 || stability.UptimePercent is null)
            failReasons.Add("验收时间窗内没有有效运行稳定性样本。");
        else if (stability.UptimePercent < 98.0)
            conditions.Add($"连续运行稳定率 {stability.UptimePercent:F2}% 低于 98%");

        var repeatabilityValid = repeatability is
        {
            Valid: true,
            Status: "Completed",
            AccuracyClaim: "Assessed",
            QualityGrade: var grade
        } && string.Equals(grade, "Pass", StringComparison.OrdinalIgnoreCase);
        if (repeatability is { Required: true } && !repeatabilityValid)
            failReasons.Add("已要求 MSA/重复性研究，但未提供有效且匹配的 Pass 研究。");
        else if (!repeatabilityValid)
            conditions.Add("未关联有效的重复性/MSA 研究，本报告不宣称重复精度通过。");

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
