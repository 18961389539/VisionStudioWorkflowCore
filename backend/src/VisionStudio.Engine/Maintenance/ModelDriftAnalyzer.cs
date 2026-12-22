using System.Globalization;
using System.Text;

namespace VisionStudio.Engine.Maintenance;

public enum DriftRisk
{
    Normal,
    Watch,
    Drift
}

/// <summary>某个输入特征的基线/当前直方图计数（同分箱）。</summary>
public sealed record HistogramDriftInput(
    string FeatureName,
    IReadOnlyList<double> BaselineCounts,
    IReadOnlyList<double> CurrentCounts);

/// <summary>某个模型版本在两个批次的性能指标（0..1 比率）。</summary>
public sealed record PerformanceDriftInput(
    string ModelId,
    string? ModelVersion,
    double BaselineAccuracy,
    double CurrentAccuracy,
    double BaselineMissRate,
    double CurrentMissRate,
    double BaselineFalseAlarmRate,
    double CurrentFalseAlarmRate);

public sealed record HistogramDriftResult(string FeatureName, double Psi, DriftRisk Risk, string Message);

public sealed record PerformanceDriftResult(
    string ModelId,
    string? ModelVersion,
    double AccuracyDelta,
    double MissRateDelta,
    double FalseAlarmRateDelta,
    DriftRisk Risk,
    string Message);

public sealed record ModelDriftReport(
    IReadOnlyList<HistogramDriftResult> Features,
    PerformanceDriftResult? Performance,
    DriftRisk Overall,
    string Summary);

/// <summary>
/// 模型漂移监控（2026-12）：输入分布漂移（Population Stability Index, PSI）+ 批次性能漂移
/// （准确率/漏检率/误检率相对基线）。纯统计、可单测；数据可复用运行历史中的特征直方图与按批次指标。
/// 阈值约定：PSI &lt;0.1 正常、0.1~0.25 观察、&gt;0.25 漂移；性能按准确率下降/漏检上升分级。
/// </summary>
public static class ModelDriftAnalyzer
{
    private const double Epsilon = 1e-6;

    public static double PopulationStabilityIndex(
        IReadOnlyList<double> baselineCounts, IReadOnlyList<double> currentCounts, double epsilon = Epsilon)
    {
        ArgumentNullException.ThrowIfNull(baselineCounts);
        ArgumentNullException.ThrowIfNull(currentCounts);
        if (baselineCounts.Count != currentCounts.Count)
            throw new InvalidOperationException("PSI requires baseline and current histograms with the same number of bins.");
        if (baselineCounts.Count == 0) return 0;

        var baselineTotal = baselineCounts.Sum(value => Math.Max(0, double.IsFinite(value) ? value : 0));
        var currentTotal = currentCounts.Sum(value => Math.Max(0, double.IsFinite(value) ? value : 0));
        if (baselineTotal <= 0 || currentTotal <= 0) return 0;

        double psi = 0;
        for (var i = 0; i < baselineCounts.Count; i += 1)
        {
            var baseline = Math.Max(epsilon, Math.Max(0, double.IsFinite(baselineCounts[i]) ? baselineCounts[i] : 0) / baselineTotal);
            var current = Math.Max(epsilon, Math.Max(0, double.IsFinite(currentCounts[i]) ? currentCounts[i] : 0) / currentTotal);
            psi += (current - baseline) * Math.Log(current / baseline);
        }
        return Math.Round(psi, 6);
    }

    public static ModelDriftReport Analyze(
        IEnumerable<HistogramDriftInput> features, PerformanceDriftInput? performance = null)
    {
        ArgumentNullException.ThrowIfNull(features);
        var featureResults = features.Select(feature =>
        {
            var psi = PopulationStabilityIndex(feature.BaselineCounts, feature.CurrentCounts);
            var risk = RiskForPsi(psi);
            var message = risk switch
            {
                DriftRisk.Drift => $"特征 {feature.FeatureName} 分布漂移显著（PSI={psi:F3}），建议复核数据/模型。",
                DriftRisk.Watch => $"特征 {feature.FeatureName} 分布有变化（PSI={psi:F3}），进入观察。",
                _ => $"特征 {feature.FeatureName} 分布稳定（PSI={psi:F3}）。"
            };
            return new HistogramDriftResult(feature.FeatureName, psi, risk, message);
        }).ToArray();

        var performanceResult = performance is null ? null : AnalyzePerformance(performance);
        var overall = Combine(featureResults.Select(result => result.Risk)
            .Concat(performanceResult is null ? [] : [performanceResult.Risk]));
        var summary = overall == DriftRisk.Drift
            ? "检测到模型漂移，建议重新收集样本/训练或回退模型版本。"
            : overall == DriftRisk.Watch
                ? "检测到轻微漂移迹象，建议持续观察并扩充验证样本。"
                : "模型与输入分布稳定，未发现明显漂移。";
        return new ModelDriftReport(featureResults, performanceResult, overall, summary);
    }

    public static string RenderMarkdown(ModelDriftReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        sb.AppendLine("# 模型漂移监控");
        sb.AppendFormat("- 总体状态: {0}\n- {1}\n\n", RiskText(report.Overall), report.Summary);

        if (report.Features.Count > 0)
        {
            sb.AppendLine("## 输入分布漂移（PSI）");
            sb.AppendLine("| 特征 | PSI | 风险 | 说明 |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var feature in report.Features)
                sb.AppendFormat("| {0} | {1:F3} | {2} | {3} |\n",
                    feature.FeatureName, feature.Psi, RiskText(feature.Risk), feature.Message);
            sb.AppendLine();
        }

        if (report.Performance is { } performance)
        {
            sb.AppendLine("## 模型性能漂移");
            sb.AppendLine("| 模型 | 版本 | 准确率Δ | 漏检Δ | 误检Δ | 风险 | 说明 |");
            sb.AppendLine("|---|---|---|---|---|---|---|");
            sb.AppendFormat("| {0} | {1} | {2:+0.00%;-0.00%;0} | {3:+0.00%;-0.00%;0} | {4:+0.00%;-0.00%;0} | {5} | {6} |\n",
                performance.ModelId, performance.ModelVersion ?? "-", performance.AccuracyDelta,
                performance.MissRateDelta, performance.FalseAlarmRateDelta, RiskText(performance.Risk), performance.Message);
        }
        return sb.ToString();
    }

    private static PerformanceDriftResult AnalyzePerformance(PerformanceDriftInput performance)
    {
        ArgumentNullException.ThrowIfNull(performance);
        var accuracyDelta = performance.CurrentAccuracy - performance.BaselineAccuracy;
        var missDelta = performance.CurrentMissRate - performance.BaselineMissRate;
        var falseAlarmDelta = performance.CurrentFalseAlarmRate - performance.BaselineFalseAlarmRate;
        var accuracyDrop = -accuracyDelta;

        var risk = accuracyDrop >= 0.03 || missDelta >= 0.02
            ? DriftRisk.Drift
            : accuracyDrop >= 0.01 || missDelta >= 0.01 || falseAlarmDelta >= 0.02
                ? DriftRisk.Watch
                : DriftRisk.Normal;
        var message = risk == DriftRisk.Drift
            ? "批次性能相对基线明显下降，建议暂停放行并复核模型/样本。"
            : risk == DriftRisk.Watch
                ? "批次性能较基线轻微下降，建议加密抽检。"
                : "批次性能与基线一致。";
        return new PerformanceDriftResult(performance.ModelId, performance.ModelVersion,
            Math.Round(accuracyDelta, 6), Math.Round(missDelta, 6), Math.Round(falseAlarmDelta, 6), risk, message);
    }

    private static DriftRisk RiskForPsi(double psi) =>
        psi >= 0.25 ? DriftRisk.Drift : psi >= 0.1 ? DriftRisk.Watch : DriftRisk.Normal;

    private static DriftRisk Combine(IEnumerable<DriftRisk> risks) =>
        risks.Aggregate(DriftRisk.Normal, (worst, risk) => risk > worst ? risk : worst);

    private static string RiskText(DriftRisk risk) => risk switch
    {
        DriftRisk.Drift => "漂移",
        DriftRisk.Watch => "观察",
        _ => "正常"
    };
}