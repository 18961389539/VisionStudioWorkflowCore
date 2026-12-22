using System.Globalization;
using System.Net;
using System.Text;

namespace VisionStudio.Api.Metrology;

/// <summary>
/// 计量验收报告生成：Markdown（技术查看）与打印就绪 HTML（现场导出 PDF）。
///
/// 报告必须包含需求 3.3 指定的相机、镜头、标定、配方及算法版本；缺失项显式写“未提供”，
/// 不允许用默认值伪造设备身份。精度声明区分 Assessed（有客户约定）与 NotAssessed（不承诺）。
/// </summary>
public static class MetrologyReportBuilder
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string BuildMarkdown(MetrologyStudy study)
    {
        ArgumentNullException.ThrowIfNull(study);
        var builder = new StringBuilder();
        builder.Append("# ").AppendLine(study.Name);
        builder.Append("- StudyId: ").AppendLine(study.Id);
        builder.Append("- StudyType: ").AppendLine(study.StudyType.ToString());
        builder.Append("- AcquisitionMode: ").AppendLine(study.AcquisitionMode.ToString());
        builder.Append("- Status: ").AppendLine(study.Status.ToString());
        builder.Append("- QualityGrade: ").AppendLine(study.QualityGrade);
        builder.Append("- ReasonCode: ").AppendLine(study.ReasonCode);
        builder.Append("- AccuracyClaim: ").AppendLine(study.AccuracyClaim);
        builder.Append("- GeneratedAt: ").AppendLine(study.CompletedAt.ToString("u", Invariant));
        builder.AppendLine();

        builder.AppendLine("## 结论");
        builder.Append("- 判定: ").AppendLine(Qualify(study.QualityGrade));
        builder.Append("- 原因: ").AppendLine(study.ReasonCode);
        builder.Append("- 精度声明: ").AppendLine(study.AccuracyClaim == "Assessed"
            ? "已按客户约定精度要求评估。"
            : "未提供客户精度要求，本报告不承诺绝对精度（不得对外宣称统一 0.01 mm）。");
        builder.AppendLine();

        builder.AppendLine("## 采集证据");
        builder.Append("- 模式: ").AppendLine(study.AcquisitionMode == MetrologyAcquisitionMode.LiveReacquire
            ? "真实重新采集（LiveReacquire）"
            : "固定图像重复计算（FixedImageRepeat）");
        builder.Append("- 证据状态: ").AppendLine(study.Evidence.Status);
        builder.Append("- 唯一采集编号: ").Append(study.Evidence.DistinctCaptureIds.ToString(Invariant))
            .Append(" / 样本 ").AppendLine(study.SampleCount.ToString(Invariant));
        builder.Append("- 说明: ").AppendLine(study.Evidence.Message);
        builder.AppendLine();

        builder.AppendLine("## 统计结果");
        AppendMetric(builder, "SampleCount", study.Statistics.SampleCount);
        AppendMetric(builder, "Mean", study.Statistics.Mean);
        AppendMetric(builder, "StandardDeviation", study.Statistics.StandardDeviation);
        AppendMetric(builder, "Minimum", study.Statistics.Minimum);
        AppendMetric(builder, "Maximum", study.Statistics.Maximum);
        AppendMetric(builder, "Range", study.Statistics.Range);
        AppendMetric(builder, "Bias", study.Statistics.Bias);
        AppendMetric(builder, "BiasPercent", study.Statistics.BiasPercent);
        AppendMetric(builder, "RepeatabilityStdDev", study.Statistics.RepeatabilityStdDev);
        AppendMetric(builder, "ExpandedUncertainty", study.Statistics.ExpandedUncertainty);
        AppendMetric(builder, "TotalError", study.Statistics.TotalError);
        AppendMetric(builder, "PercentTolerance", study.Statistics.PercentTolerance);
        AppendMetric(builder, "Grr", study.Statistics.Grr);
        AppendMetric(builder, "PercentGrr", study.Statistics.PercentGrr);
        AppendMetric(builder, "Reproducibility", study.Statistics.Reproducibility);
        AppendMetric(builder, "DistinctCategories", study.Statistics.DistinctCategories);
        AppendMetric(builder, "Slope", study.Statistics.Slope);
        AppendMetric(builder, "RSquared", study.Statistics.RSquared);
        AppendMetric(builder, "OutOfControlSubgroups", study.Statistics.OutOfControlSubgroups);
        if (!string.IsNullOrWhiteSpace(study.Statistics.Detail))
            builder.Append("- Detail: ").AppendLine(study.Statistics.Detail);
        builder.AppendLine();

        builder.AppendLine("## 设备与配方上下文");
        AppendText(builder, "StationId", study.Equipment.StationId);
        AppendText(builder, "CameraId", study.Equipment.CameraId);
        AppendText(builder, "CameraModel", study.Equipment.CameraModel);
        AppendText(builder, "LensModel", study.Equipment.LensModel);
        AppendText(builder, "CalibrationId", study.Equipment.CalibrationId);
        AppendText(builder, "CalibrationVersion", study.Equipment.CalibrationVersion?.ToString(Invariant));
        AppendText(builder, "CalibrationStatus", study.Equipment.CalibrationStatus);
        AppendText(builder, "JobId", study.Equipment.JobId);
        AppendText(builder, "RecipeVersion", study.Equipment.RecipeVersion?.ToString(Invariant));
        AppendText(builder, "WorkflowHash", study.Equipment.WorkflowHash);
        AppendText(builder, "AlgorithmBackend", study.Equipment.AlgorithmBackend);
        AppendText(builder, "AlgorithmVersion", study.Equipment.AlgorithmVersion);
        AppendText(builder, "SoftwareVersion", study.Equipment.SoftwareVersion);
        builder.AppendLine();

        builder.AppendLine("## 样本明细");
        builder.AppendLine("| Index | Value | Reference | Appraiser | Part | Trial | Load | CaptureId |");
        builder.AppendLine("|---:|---:|---:|---|---|---:|---|---|");
        foreach (var sample in study.Samples)
        {
            builder.Append("| ").Append(sample.Index.ToString(Invariant))
                .Append(" | ").Append(Format(sample.Value))
                .Append(" | ").Append(Format(sample.Reference))
                .Append(" | ").Append(sample.Appraiser ?? "")
                .Append(" | ").Append(sample.Part ?? "")
                .Append(" | ").Append(sample.Trial?.ToString(Invariant) ?? "")
                .Append(" | ").Append(sample.Load ?? "")
                .Append(" | ").Append(sample.CaptureId ?? "")
                .AppendLine(" |");
        }
        if (!string.IsNullOrWhiteSpace(study.Notes))
            builder.AppendLine().Append("Notes: ").AppendLine(study.Notes);
        return builder.ToString();
    }

    public static string BuildHtml(MetrologyStudy study)
    {
        ArgumentNullException.ThrowIfNull(study);
        static string H(string? value) => WebUtility.HtmlEncode(value ?? "未提供");

        var builder = new StringBuilder();
        builder.AppendLine("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        builder.Append("<title>").Append(H(study.Name)).AppendLine("</title>");
        builder.AppendLine("""
<style>
:root{color:#111827;font-family:"Microsoft YaHei","Segoe UI",Arial,sans-serif}
body{margin:0;padding:24px;background:#fff;font-size:12px;line-height:1.5}
h1{font-size:20px;margin:0 0 4px}
h2{font-size:14px;margin:20px 0 8px;border-left:4px solid #2563eb;padding-left:8px}
.meta{color:#4b5563;margin-bottom:16px}
.badge{display:inline-block;padding:2px 10px;border-radius:999px;font-weight:600}
.pass{background:#dcfce7;color:#166534}.fail{background:#fee2e2;color:#991b1b}
.uncertain{background:#fef3c7;color:#92400e}.invalid{background:#ede9fe;color:#5b21b6}
table{border-collapse:collapse;width:100%;margin:6px 0 12px}
th,td{border:1px solid #d1d5db;padding:5px 7px;text-align:left;vertical-align:top}
th{background:#f3f4f6;font-weight:600}
td.num{text-align:right;font-variant-numeric:tabular-nums}
.note{background:#f9fafb;border:1px solid #e5e7eb;padding:10px;margin:12px 0}
.small{color:#6b7280;font-size:11px}
@page{size:A4;margin:14mm}
@media print{body{padding:0}.no-print{display:none}}
</style>
""");
        builder.AppendLine("</head><body>");
        builder.Append("<h1>").Append(H(study.Name)).AppendLine("</h1>");
        builder.Append("<div class=\"meta\">检测中心计量验收报告 · StudyId ").Append(H(study.Id))
            .Append(" · ").Append(H(study.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", Invariant))).AppendLine("</div>");

        builder.Append("<p>结论：<span class=\"badge ").Append(CssGrade(study.QualityGrade)).Append("\">")
            .Append(H(Qualify(study.QualityGrade))).Append("</span>　原因代码：<strong>").Append(H(study.ReasonCode))
            .Append("</strong>　精度声明：<strong>").Append(H(study.AccuracyClaim)).AppendLine("</strong></p>");
        builder.Append("<div class=\"note\">").Append(H(study.AccuracyClaim == "Assessed"
                ? "已按客户约定精度要求评估，精度指标仅对本次设备状态、镜头、标定与测量方案有效。"
                : "未提供客户精度要求：本报告只报告统计事实，不承诺绝对精度。设备验收指标必须由客户公差、设备条件与测量方案共同约定。"))
            .AppendLine("</div>");

        builder.AppendLine("<h2>采集证据</h2><table><tr><th>项目</th><th>内容</th></tr>");
        AppendHtmlRow(builder, "采集模式", study.AcquisitionMode == MetrologyAcquisitionMode.LiveReacquire
            ? "真实重新采集（LiveReacquire）" : "固定图像重复计算（FixedImageRepeat）");
        AppendHtmlRow(builder, "证据状态", study.Evidence.Status);
        AppendHtmlRow(builder, "唯一采集编号", $"{study.Evidence.DistinctCaptureIds} / 样本 {study.SampleCount}");
        AppendHtmlRow(builder, "说明", study.Evidence.Message);
        builder.AppendLine("</table>");

        builder.AppendLine("<h2>统计结果</h2><table><tr><th>指标</th><th>数值</th></tr>");
        AppendHtmlMetric(builder, "SampleCount", study.Statistics.SampleCount.ToString(Invariant));
        AppendHtmlMetric(builder, "Mean", Format(study.Statistics.Mean));
        AppendHtmlMetric(builder, "StandardDeviation", Format(study.Statistics.StandardDeviation));
        AppendHtmlMetric(builder, "Minimum", Format(study.Statistics.Minimum));
        AppendHtmlMetric(builder, "Maximum", Format(study.Statistics.Maximum));
        AppendHtmlMetric(builder, "Range", Format(study.Statistics.Range));
        AppendHtmlMetric(builder, "Bias", Format(study.Statistics.Bias));
        AppendHtmlMetric(builder, "BiasPercent", Format(study.Statistics.BiasPercent));
        AppendHtmlMetric(builder, "RepeatabilityStdDev", Format(study.Statistics.RepeatabilityStdDev));
        AppendHtmlMetric(builder, "ExpandedUncertainty", Format(study.Statistics.ExpandedUncertainty));
        AppendHtmlMetric(builder, "TotalError", Format(study.Statistics.TotalError));
        AppendHtmlMetric(builder, "PercentTolerance", Format(study.Statistics.PercentTolerance));
        AppendHtmlMetric(builder, "Grr", Format(study.Statistics.Grr));
        AppendHtmlMetric(builder, "PercentGrr", Format(study.Statistics.PercentGrr));
        AppendHtmlMetric(builder, "Reproducibility", Format(study.Statistics.Reproducibility));
        AppendHtmlMetric(builder, "DistinctCategories", Format(study.Statistics.DistinctCategories));
        AppendHtmlMetric(builder, "Slope", Format(study.Statistics.Slope));
        AppendHtmlMetric(builder, "RSquared", Format(study.Statistics.RSquared));
        AppendHtmlMetric(builder, "OutOfControlSubgroups", Format(study.Statistics.OutOfControlSubgroups));
        if (!string.IsNullOrWhiteSpace(study.Statistics.Detail))
            AppendHtmlRow(builder, "Detail", study.Statistics.Detail);
        builder.AppendLine("</table>");

        builder.AppendLine("<h2>设备与配方上下文</h2><table><tr><th>项目</th><th>内容</th></tr>");
        // AppendHtmlRow 内部统一 HtmlEncode；这里传原始值，避免 & 等字符被二次编码。
        AppendHtmlRow(builder, "StationId", study.Equipment.StationId ?? "未提供");
        AppendHtmlRow(builder, "CameraId", study.Equipment.CameraId ?? "未提供");
        AppendHtmlRow(builder, "CameraModel", study.Equipment.CameraModel ?? "未提供");
        AppendHtmlRow(builder, "LensModel", study.Equipment.LensModel ?? "未提供");
        AppendHtmlRow(builder, "CalibrationId", study.Equipment.CalibrationId ?? "未提供");
        AppendHtmlRow(builder, "CalibrationVersion", study.Equipment.CalibrationVersion?.ToString(Invariant) ?? "未提供");
        AppendHtmlRow(builder, "CalibrationStatus", study.Equipment.CalibrationStatus ?? "未提供");
        AppendHtmlRow(builder, "JobId", study.Equipment.JobId ?? "未提供");
        AppendHtmlRow(builder, "RecipeVersion", study.Equipment.RecipeVersion?.ToString(Invariant) ?? "未提供");
        AppendHtmlRow(builder, "WorkflowHash", study.Equipment.WorkflowHash ?? "未提供");
        AppendHtmlRow(builder, "AlgorithmBackend", study.Equipment.AlgorithmBackend ?? "未提供");
        AppendHtmlRow(builder, "AlgorithmVersion", study.Equipment.AlgorithmVersion ?? "未提供");
        AppendHtmlRow(builder, "SoftwareVersion", study.Equipment.SoftwareVersion ?? "未提供");
        builder.AppendLine("</table>");

        builder.AppendLine("<h2>样本明细</h2><table><tr><th>Index</th><th>Value</th><th>Reference</th><th>Appraiser</th><th>Part</th><th>Trial</th><th>Load</th><th>CaptureId</th></tr>");
        foreach (var sample in study.Samples)
        {
            builder.Append("<tr><td class=\"num\">").Append(sample.Index.ToString(Invariant))
                .Append("</td><td class=\"num\">").Append(H(Format(sample.Value)))
                .Append("</td><td class=\"num\">").Append(H(Format(sample.Reference)))
                .Append("</td><td>").Append(H(sample.Appraiser))
                .Append("</td><td>").Append(H(sample.Part))
                .Append("</td><td class=\"num\">").Append(sample.Trial?.ToString(Invariant) ?? "")
                .Append("</td><td>").Append(H(sample.Load))
                .Append("</td><td>").Append(H(sample.CaptureId))
                .AppendLine("</td></tr>");
        }
        builder.AppendLine("</table>");
        if (!string.IsNullOrWhiteSpace(study.Notes))
            builder.Append("<div class=\"note\">").Append(H(study.Notes)).AppendLine("</div>");
        builder.AppendLine("<p class=\"small\">本报告由 VisionStudio 计量中心自动生成。精度结论以客户约定为准，不构成对所有设备的统一精度承诺。</p>");
        builder.AppendLine("</body></html>");
        return builder.ToString();
    }

    private static void AppendMetric(StringBuilder builder, string name, double value)
        => builder.Append("- ").Append(name).Append(": ").AppendLine(Format(value));

    private static void AppendMetric(StringBuilder builder, string name, double? value)
        => builder.Append("- ").Append(name).Append(": ").AppendLine(Format(value));

    private static void AppendMetric(StringBuilder builder, string name, int value)
        => builder.Append("- ").Append(name).Append(": ").AppendLine(value.ToString(Invariant));

    private static void AppendMetric(StringBuilder builder, string name, int? value)
        => builder.Append("- ").Append(name).Append(": ").AppendLine(value?.ToString(Invariant) ?? "—");

    private static void AppendText(StringBuilder builder, string name, string? value)
        => builder.Append("- ").Append(name).Append(": ").AppendLine(string.IsNullOrWhiteSpace(value) ? "未提供" : value);

    private static void AppendHtmlRow(StringBuilder builder, string name, string value)
        => builder.Append("<tr><td>").Append(WebUtility.HtmlEncode(name)).Append("</td><td>")
            .Append(WebUtility.HtmlEncode(value)).AppendLine("</td></tr>");

    private static void AppendHtmlMetric(StringBuilder builder, string name, string value)
        => builder.Append("<tr><td>").Append(WebUtility.HtmlEncode(name)).Append("</td><td class=\"num\">")
            .Append(WebUtility.HtmlEncode(value)).AppendLine("</td></tr>");

    private static string Format(double value)
        => double.IsFinite(value) ? value.ToString("0.######", Invariant) : "—";

    private static string Format(double? value) => value is { } number ? Format(number) : "—";

    private static string Qualify(string grade) => grade switch
    {
        "Pass" => "合格（Pass）",
        "Fail" => "不合格（Fail）",
        "Uncertain" => "需复检（Uncertain）",
        "Invalid" => "无效（Invalid）",
        "Error" => "异常（Error）",
        "Skipped" => "未执行（Skipped）",
        _ => grade
    };

    private static string CssGrade(string grade) => grade switch
    {
        "Pass" => "pass",
        "Fail" => "fail",
        "Uncertain" => "uncertain",
        _ => "invalid"
    };
}