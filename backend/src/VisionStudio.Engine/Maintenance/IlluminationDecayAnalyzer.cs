using System.Globalization;
using System.Text;

namespace VisionStudio.Engine.Maintenance;

/// <summary>一次光源/亮度采样（可来自 image.illuminationNormalize 的 illuminationDrift、平场曝光比对或 SPC 趋势）。</summary>
public sealed record IlluminationSample(
    DateTimeOffset Timestamp,
    double MeanBrightness,
    double? ExposureMs = null,
    string? LampId = null);

/// <summary>光源衰减分析阈值：默认衰减 ≥10% 预警、≥20% 严重；基线/当前各取首尾若干样本平均。</summary>
public sealed record IlluminationDecayOptions(
    double WarningPercent = 10,
    double CriticalPercent = 20,
    int BaselineSamples = 5);

public enum IlluminationRisk
{
    Normal,
    Warning,
    Critical,
    InsufficientData
}

public sealed record IlluminationDecayReport(
    string LampId,
    int SampleCount,
    double BaselineBrightness,
    double CurrentBrightness,
    double DecayPercent,
    double SlopePerDay,
    IlluminationRisk Risk,
    string Message);

/// <summary>
/// 光源衰减监控（2026-12）：对长期亮度采样建立基线并计算当前衰减百分比、日均斜率与预警等级。
/// 数据可复用 illuminationDrift / 平场曝光比对 / SPC 上升趋势；纯函数、可单测。
/// </summary>
public static class IlluminationDecayAnalyzer
{
    public static IlluminationDecayReport Analyze(
        IEnumerable<IlluminationSample> samples, IlluminationDecayOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var settings = options ?? new IlluminationDecayOptions();
        var valid = samples
            .Where(sample => sample is not null && double.IsFinite(sample.MeanBrightness) && sample.MeanBrightness > 0)
            .OrderBy(sample => sample.Timestamp)
            .ToArray();
        var lampId = valid.Select(sample => sample.LampId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)) ?? "default";

        if (valid.Length < 2)
            return new IlluminationDecayReport(lampId, valid.Length, 0, 0, 0, 0, IlluminationRisk.InsufficientData,
                "样本不足（至少需要 2 次有效亮度采样）无法评估光源衰减。");

        var window = Math.Max(1, settings.BaselineSamples);
        var baseline = valid.Take(window).Average(sample => sample.MeanBrightness);
        var current = valid.Skip(Math.Max(0, valid.Length - window)).Average(sample => sample.MeanBrightness);
        var decayPercent = baseline <= 0 ? 0 : (baseline - current) / baseline * 100;
        var slope = SlopePerDay(valid);

        var risk = decayPercent >= settings.CriticalPercent
            ? IlluminationRisk.Critical
            : decayPercent >= settings.WarningPercent
                ? IlluminationRisk.Warning
                : IlluminationRisk.Normal;
        var message = risk switch
        {
            IlluminationRisk.Critical => $"光源衰减 {decayPercent:F1}%（阈值 {settings.CriticalPercent:F0}%），亮度已明显下降，请检查/更换光源。",
            IlluminationRisk.Warning => $"光源衰减 {decayPercent:F1}%（阈值 {settings.WarningPercent:F0}%），建议安排光源维护。",
            _ => $"光源衰减 {decayPercent:F1}%，处于正常范围。"
        };
        return new IlluminationDecayReport(lampId, valid.Length, Round(baseline), Round(current),
            Round(decayPercent), Round(slope), risk, message);
    }

    /// <summary>按光源分组分析（多光源产线）。</summary>
    public static IReadOnlyList<IlluminationDecayReport> AnalyzeByLamp(
        IEnumerable<IlluminationSample> samples, IlluminationDecayOptions? options = null)
        => samples
            .GroupBy(sample => string.IsNullOrWhiteSpace(sample.LampId) ? "default" : sample.LampId!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => Analyze(group, options))
            .ToArray();

    /// <summary>生成光源衰减看板（Markdown 表）。</summary>
    public static string RenderMarkdown(IReadOnlyList<IlluminationDecayReport> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);
        var sb = new StringBuilder();
        sb.AppendLine("# 光源衰减看板");
        sb.AppendLine();
        sb.AppendLine("| 光源 | 样本 | 基线亮度 | 当前亮度 | 衰减% | 日均斜率 | 风险 | 说明 |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var report in reports)
            sb.AppendFormat("| {0} | {1} | {2:F2} | {3:F2} | {4:F1}% | {5:F4} | {6} | {7} |\n",
                report.LampId, report.SampleCount, report.BaselineBrightness, report.CurrentBrightness,
                report.DecayPercent, report.SlopePerDay, RiskText(report.Risk), report.Message);
        return sb.ToString();
    }

    private static double SlopePerDay(IReadOnlyList<IlluminationSample> samples)
    {
        var origin = samples[0].Timestamp;
        var xs = samples.Select(sample => (sample.Timestamp - origin).TotalDays).ToArray();
        var ys = samples.Select(sample => sample.MeanBrightness).ToArray();
        var meanX = xs.Average();
        var meanY = ys.Average();
        double covariance = 0, variance = 0;
        for (var i = 0; i < xs.Length; i += 1)
        {
            covariance += (xs[i] - meanX) * (ys[i] - meanY);
            variance += (xs[i] - meanX) * (xs[i] - meanX);
        }
        return variance <= 0 ? 0 : covariance / variance;
    }

    private static string RiskText(IlluminationRisk risk) => risk switch
    {
        IlluminationRisk.Normal => "正常",
        IlluminationRisk.Warning => "预警",
        IlluminationRisk.Critical => "严重",
        _ => "样本不足"
    };

    private static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 4) : 0;
}