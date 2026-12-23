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
        builder.Append("- Unit: ").AppendLine(study.Statistics.Unit ?? "未指定");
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
            : study.AcquisitionMode == MetrologyAcquisitionMode.FixedImageRepeat
                ? "固定图像重复计算只反映算法重复性，不构成设备精度验收（AccuracyClaim=NotAssessed），不承诺绝对精度。"
                : "未提供客户精度要求，本报告不承诺绝对精度（不得对外宣称统一 0.01 mm）。");
        if (study.AcquisitionMode == MetrologyAcquisitionMode.FixedImageRepeat)
            builder.AppendLine("- 采集方式限制: 固定图像重复计算只能证明算法重复性，不包含重新采集、对焦、装夹与温漂变异，不能判定为完整设备精度验收或 GR&R 验收结论。");
        builder.AppendLine();

        builder.AppendLine("## 计算方法与判定条件");
        builder.Append("- 测量单位: ").AppendLine(study.Statistics.Unit ?? "未指定");
        builder.Append("- 计算方法: ").AppendLine(MethodDescription(study.StudyType));
        builder.Append("- 判定条件: ").AppendLine(CriteriaDescription(study));
        builder.Append("- 判定输入: ReferenceValue=").Append(Format(study.ReferenceValue))
            .Append("；Tolerance=").Append(Format(study.Tolerance))
            .Append("；AccuracyRequirement=").AppendLine(Format(study.AccuracyRequirement));
        builder.AppendLine();

        builder.AppendLine("## 样本来源与采集证据");
        builder.Append("- 样本来源: ").AppendLine(SourceSummary(study));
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
        AppendMetric(builder, "CoverageFactor", study.Statistics.CoverageFactor);
        AppendMetric(builder, "TotalError", study.Statistics.TotalError);
        AppendMetric(builder, "PercentTolerance", study.Statistics.PercentTolerance);
        AppendMetric(builder, "Grr", study.Statistics.Grr);
        AppendMetric(builder, "GrrStandardDeviation", study.Statistics.GrrStandardDeviation);
        AppendMetric(builder, "PercentGrr", study.Statistics.PercentGrr);
        AppendMetric(builder, "Reproducibility", study.Statistics.Reproducibility);
        AppendMetric(builder, "ReproducibilityStdDev", study.Statistics.ReproducibilityStdDev);
        AppendMetric(builder, "PercentEv", study.Statistics.PercentEv);
        AppendMetric(builder, "PercentAv", study.Statistics.PercentAv);
        AppendMetric(builder, "PercentPv", study.Statistics.PercentPv);
        AppendMetric(builder, "DistinctCategories", study.Statistics.DistinctCategories);
        AppendMetric(builder, "MeasurementResolution", study.Statistics.MeasurementResolution);
        AppendText(builder, "ResolutionAdequate", study.Statistics.ResolutionAdequate?.ToString() ?? "—");
        AppendText(builder, "ResolutionVerdict", study.Statistics.ResolutionVerdict);
        AppendMetric(builder, "Slope", study.Statistics.Slope);
        AppendMetric(builder, "Intercept", study.Statistics.Intercept);
        AppendMetric(builder, "RSquared", study.Statistics.RSquared);
        AppendMetric(builder, "SlopeStandardError", study.Statistics.SlopeStandardError);
        AppendMetric(builder, "SlopeCiLow", study.Statistics.SlopeCiLow);
        AppendMetric(builder, "SlopeCiHigh", study.Statistics.SlopeCiHigh);
        AppendMetric(builder, "ResidualStandardDeviation", study.Statistics.ResidualStandardDeviation);
        AppendMetric(builder, "MaxAbsResidual", study.Statistics.MaxAbsResidual);
        AppendMetric(builder, "MeanBias", study.Statistics.MeanBias);
        AppendMetric(builder, "ReferenceRange", study.Statistics.ReferenceRange);
        AppendMetric(builder, "DistinctReferences", study.Statistics.DistinctReferences);
        AppendMetric(builder, "MissingReferenceSamples", study.Statistics.MissingReferenceSamples);
        AppendMetric(builder, "MinReplicatesPerReference", study.Statistics.MinReplicatesPerReference);
        AppendMetric(builder, "OutOfControlSubgroups", study.Statistics.OutOfControlSubgroups);
        AppendMetric(builder, "Cg", study.Statistics.Cg);
        AppendMetric(builder, "Cgk", study.Statistics.Cgk);
        AppendMetric(builder, "Cp", study.Statistics.Cp);
        AppendMetric(builder, "Cpk", study.Statistics.Cpk);
        AppendMetric(builder, "Cpu", study.Statistics.Cpu);
        AppendMetric(builder, "Cpl", study.Statistics.Cpl);
        AppendMetric(builder, "CombinedUncertainty", study.Statistics.CombinedUncertainty);
        AppendMetric(builder, "EffectiveDegreesOfFreedom", study.Statistics.EffectiveDegreesOfFreedom);
        AppendMetric(builder, "TypeAVariancePercent", study.Statistics.TypeAVariancePercent);
        AppendMetric(builder, "TypeBVariancePercent", study.Statistics.TypeBVariancePercent);
        AppendMetric(builder, "AcceptanceLower", study.Statistics.AcceptanceLower);
        AppendMetric(builder, "AcceptanceUpper", study.Statistics.AcceptanceUpper);
        AppendMetric(builder, "RejectionLower", study.Statistics.RejectionLower);
        AppendMetric(builder, "RejectionUpper", study.Statistics.RejectionUpper);
        AppendMetric(builder, "GuardbandWidth", study.Statistics.GuardbandWidth);
        AppendMetric(builder, "Tur", study.Statistics.Tur);
        AppendText(builder, "GuardbandVerdict", study.Statistics.GuardbandVerdict);
        AppendMetric(builder, "ConformantCount", study.Statistics.ConformantCount);
        AppendMetric(builder, "ReviewCount", study.Statistics.ReviewCount);
        AppendMetric(builder, "NonConformantCount", study.Statistics.NonConformantCount);
        AppendText(builder, "OrderingBasis", study.Statistics.OrderingBasis);
        if (study.Statistics.PeriodOrder is { Count: > 0 } periods)
            builder.Append("- PeriodOrder: ").AppendLine(string.Join(" → ", periods));
        if (!string.IsNullOrWhiteSpace(study.Statistics.Detail))
            builder.Append("- Detail: ").AppendLine(study.Statistics.Detail);
        builder.AppendLine();

        AppendMarkdownCharts(builder, study);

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
.chart-grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:10px}
.msa-chart{width:100%;height:auto;border:1px solid #e5e7eb;border-radius:6px;margin:4px 0 8px}
.warn{background:#fffbeb;border:1px solid #f59e0b;padding:10px;margin:12px 0;color:#92400e}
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
                : study.AcquisitionMode == MetrologyAcquisitionMode.FixedImageRepeat
                    ? "固定图像重复计算只反映算法重复性，不构成设备精度验收（AccuracyClaim=NotAssessed），不承诺绝对精度。"
                    : "未提供客户精度要求：本报告只报告统计事实，不承诺绝对精度。设备验收指标必须由客户公差、设备条件与测量方案共同约定。"))
            .AppendLine("</div>");
        if (study.AcquisitionMode == MetrologyAcquisitionMode.FixedImageRepeat)
            builder.AppendLine("<div class=\"warn\">采集方式限制：固定图像重复计算只能证明算法重复性，不包含重新采集、对焦、装夹与温漂变异，<strong>不能判定为完整设备精度验收或 GR&amp;R 验收结论</strong>。</div>");

        builder.AppendLine("<h2>计算方法与判定条件</h2><table><tr><th>项目</th><th>内容</th></tr>");
        AppendHtmlRow(builder, "测量单位", study.Statistics.Unit ?? "未指定");
        AppendHtmlRow(builder, "计算方法", MethodDescription(study.StudyType));
        AppendHtmlRow(builder, "判定条件", CriteriaDescription(study));
        AppendHtmlRow(builder, "判定输入", $"ReferenceValue={Format(study.ReferenceValue)}；Tolerance={Format(study.Tolerance)}；AccuracyRequirement={Format(study.AccuracyRequirement)}");
        builder.AppendLine("</table>");

        builder.AppendLine("<h2>样本来源与采集证据</h2><table><tr><th>项目</th><th>内容</th></tr>");
        AppendHtmlRow(builder, "样本来源", SourceSummary(study));
        AppendHtmlRow(builder, "采集模式", study.AcquisitionMode == MetrologyAcquisitionMode.LiveReacquire
            ? "真实重新采集（LiveReacquire）" : "固定图像重复计算（FixedImageRepeat）");
        AppendHtmlRow(builder, "证据状态", study.Evidence.Status);
        AppendHtmlRow(builder, "唯一采集编号", $"{study.Evidence.DistinctCaptureIds} / 样本 {study.SampleCount}");
        AppendHtmlRow(builder, "唯一图像哈希", study.Evidence.DistinctImageHashes.ToString(Invariant));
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
        AppendHtmlMetric(builder, "CoverageFactor", Format(study.Statistics.CoverageFactor));
        AppendHtmlMetric(builder, "Grr", Format(study.Statistics.Grr));
        AppendHtmlMetric(builder, "GrrStandardDeviation", Format(study.Statistics.GrrStandardDeviation));
        AppendHtmlMetric(builder, "PercentGrr", Format(study.Statistics.PercentGrr));
        AppendHtmlMetric(builder, "Reproducibility", Format(study.Statistics.Reproducibility));
        AppendHtmlMetric(builder, "ReproducibilityStdDev", Format(study.Statistics.ReproducibilityStdDev));
        AppendHtmlMetric(builder, "PercentEv", Format(study.Statistics.PercentEv));
        AppendHtmlMetric(builder, "PercentAv", Format(study.Statistics.PercentAv));
        AppendHtmlMetric(builder, "PercentPv", Format(study.Statistics.PercentPv));
        AppendHtmlMetric(builder, "DistinctCategories", Format(study.Statistics.DistinctCategories));
        AppendHtmlMetric(builder, "MeasurementResolution", Format(study.Statistics.MeasurementResolution));
        AppendHtmlMetric(builder, "ResolutionAdequate", study.Statistics.ResolutionAdequate?.ToString() ?? "—");
        AppendHtmlMetric(builder, "ResolutionVerdict", study.Statistics.ResolutionVerdict ?? "—");
        AppendHtmlMetric(builder, "Slope", Format(study.Statistics.Slope));
        AppendHtmlMetric(builder, "Intercept", Format(study.Statistics.Intercept));
        AppendHtmlMetric(builder, "RSquared", Format(study.Statistics.RSquared));
        AppendHtmlMetric(builder, "SlopeStandardError", Format(study.Statistics.SlopeStandardError));
        AppendHtmlMetric(builder, "SlopeCiLow", Format(study.Statistics.SlopeCiLow));
        AppendHtmlMetric(builder, "SlopeCiHigh", Format(study.Statistics.SlopeCiHigh));
        AppendHtmlMetric(builder, "ResidualStandardDeviation", Format(study.Statistics.ResidualStandardDeviation));
        AppendHtmlMetric(builder, "MaxAbsResidual", Format(study.Statistics.MaxAbsResidual));
        AppendHtmlMetric(builder, "MeanBias", Format(study.Statistics.MeanBias));
        AppendHtmlMetric(builder, "ReferenceRange", Format(study.Statistics.ReferenceRange));
        AppendHtmlMetric(builder, "DistinctReferences", Format(study.Statistics.DistinctReferences));
        AppendHtmlMetric(builder, "MissingReferenceSamples", Format(study.Statistics.MissingReferenceSamples));
        AppendHtmlMetric(builder, "MinReplicatesPerReference", Format(study.Statistics.MinReplicatesPerReference));
        AppendHtmlMetric(builder, "OutOfControlSubgroups", Format(study.Statistics.OutOfControlSubgroups));
        AppendHtmlMetric(builder, "Cg", Format(study.Statistics.Cg));
        AppendHtmlMetric(builder, "Cgk", Format(study.Statistics.Cgk));
        AppendHtmlMetric(builder, "Cp", Format(study.Statistics.Cp));
        AppendHtmlMetric(builder, "Cpk", Format(study.Statistics.Cpk));
        AppendHtmlMetric(builder, "Cpu", Format(study.Statistics.Cpu));
        AppendHtmlMetric(builder, "Cpl", Format(study.Statistics.Cpl));
        AppendHtmlMetric(builder, "CombinedUncertainty", Format(study.Statistics.CombinedUncertainty));
        AppendHtmlMetric(builder, "EffectiveDegreesOfFreedom", Format(study.Statistics.EffectiveDegreesOfFreedom));
        AppendHtmlMetric(builder, "TypeAVariancePercent", Format(study.Statistics.TypeAVariancePercent));
        AppendHtmlMetric(builder, "TypeBVariancePercent", Format(study.Statistics.TypeBVariancePercent));
        AppendHtmlMetric(builder, "AcceptanceLower", Format(study.Statistics.AcceptanceLower));
        AppendHtmlMetric(builder, "AcceptanceUpper", Format(study.Statistics.AcceptanceUpper));
        AppendHtmlMetric(builder, "GuardbandWidth", Format(study.Statistics.GuardbandWidth));
        AppendHtmlMetric(builder, "Tur", Format(study.Statistics.Tur));
        AppendHtmlMetric(builder, "GuardbandVerdict", study.Statistics.GuardbandVerdict ?? "—");
        AppendHtmlMetric(builder, "OrderingBasis", study.Statistics.OrderingBasis ?? "—");
        AppendHtmlMetric(builder, "PeriodOrder", study.Statistics.PeriodOrder is { Count: > 0 } periods
            ? string.Join(" → ", periods) : "—");
        if (!string.IsNullOrWhiteSpace(study.Statistics.Detail))
            AppendHtmlRow(builder, "Detail", study.Statistics.Detail);
        builder.AppendLine("</table>");

        if (study.Statistics.Charts is { Count: > 0 } charts)
        {
            builder.AppendLine("<h2>可视化分析</h2><div class=\"chart-grid\">");
            foreach (var chart in charts)
            {
                builder.Append(MetrologyReportSvg.Render(chart));
            }
            builder.AppendLine("</div>");
        }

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

    internal static string MethodDescription(MetrologyStudyType studyType) => studyType switch
    {
        MetrologyStudyType.Repeatability =>
            "重复性：n 次连续测量的样本均值与样本标准差 s（分母 n−1）；扩展不确定度 U=k·s（k=3，约 99.7%）；总误差=|偏倚|+U（偏倚=均值−参考值）；公差占比=6s/公差×100%。",
        MetrologyStudyType.GageRr =>
            "GR&R（ANOVA 方差分量法）：EV=6σ_e，AV=6σ_a，GR&R 研究变差=6σ_GRR=√(EV²+AV²)，PV=6σ_p，TV=√(GR&R²+PV²)；%GRR=6σ_GRR/TV×100（研究变差占比）；公差占比=6σ_GRR/公差×100；GR&R 标准差 σ_GRR；扩展不确定度 U=k·σ_GRR（k=2，约 95%）；分辨能力 ndc=1.41·PV/GR&R，并按 10% 分辨率法则检查最小步进/公差。",
        MetrologyStudyType.Bias =>
            "偏倚：偏倚=实测均值−参考值；s 为样本标准差；95% 置信区间按正态近似 偏倚±1.96·s/√n；t=偏倚/(s/√n)；扩展不确定度 U=3s（k=3）；偏倚占比=|偏倚|/允许值×100（允许值取 Tolerance，否则 AccuracyRequirement）。",
        MetrologyStudyType.Linearity =>
            "线性：对 (参考值, 实测值) 做普通最小二乘（OLS）回归，得斜率/截距/R²；线性=|斜率−1|×参考量程；平均偏倚=实测均值−参考值；残差 r=实测值−(截距+斜率×参考值)，残差标准差=√(Σr²/(n−2))；斜率标准误=残差标准差/√Sxx，斜率 95% 置信区间=斜率±t(0.975,n−2)·SE。",
        MetrologyStudyType.Stability =>
            "稳定性：按周期子组计算均值（周期排序依据见 OrderingBasis/PeriodOrder）；对子组序号做最小二乘趋势斜率；控制带=子组总均值±3σ（σ 为全部样本的样本标准差）；越限子组数=子组均值超出控制带的数量。",
        MetrologyStudyType.LoadingRepeatability =>
            "重复装夹：装夹内标准差 s_w=√(SSW/df_w)，装夹间标准差 s_b=√(各次装夹均值的样本方差)，总标准差 s_total=√(s_w²+s_b²)；公差占比=6·s_total/允许值×100；扩展不确定度 U=3·s_total（k=3）。",
        MetrologyStudyType.GaugeCapability =>
            "Type 1 量具能力（Cg / Cgk）：默认按 20% 公差宽度与 6σ 跨度计算 Cg=(0.20·T)/(6s)，Cgk=(0.10·T−|偏倚|)/(3s)。",
        MetrologyStudyType.ProcessCapability =>
            "过程能力（Cp / Cpk）：Cp=(USL−LSL)/(6s)，Cpu=(USL−均值)/(3s)，Cpl=(均值−LSL)/(3s)，Cpk=min(Cpu, Cpl)。",
        MetrologyStudyType.UncertaintyBudget =>
            "GUM 测量不确定度预算：按分布折算 Type A / Type B 标准不确定度 u_i，合成 u_c=√Σu_i²，Welch-Satterthwaite 计算有效自由度 ν_eff 与包含因子 k，扩展不确定度 U=k·u_c。",
        MetrologyStudyType.Guardband =>
            "临界尺寸保护带判定（ISO 14253-1 / ASME B89.7.3.1 / ILAC-G8）：依据扩展不确定度 U 收紧合格接收限 [LSL+g, USL−g]，区分合格、保护带待复核与不合格。",
        _ => "未知试验类型。"
    };

    internal static string CriteriaDescription(MetrologyStudy study)
    {
        var criteria = study.StudyType switch
        {
            MetrologyStudyType.Repeatability =>
                "存在参考值与客户精度要求且 |偏倚|+3s ≤ AccuracyRequirement → Pass；否则 Fail；未提供参考值/精度要求 → Uncertain；公差占比 6s/Tolerance>30% 直接 Fail；固定图像模式永不判 Pass（降级 Uncertain/fixedImageOnly）且 AccuracyClaim=NotAssessed。",
            MetrologyStudyType.GageRr =>
                "%GRR 与公差占比（6σ_GRR/Tolerance）均 ≤10% 且 ndc≥5、分辨率检查合格 → Pass；%GRR 或公差占比 >30% → Fail（toleranceConsumed/grrExceeded）；10%~30%、ndc<5 或分辨率过粗 → Uncertain；未提供 Tolerance 时 AccuracyClaim=NotAssessed。",
            MetrologyStudyType.Bias =>
                "|偏倚|/允许值>10% → Fail；≤10% 且偏倚统计不显著 → Pass；≤10% 但偏倚显著 → Uncertain；无允许值 → Uncertain（accuracyRequirementMissing，不判定合格）；参考值缺失 → Invalid。",
            MetrologyStudyType.Linearity =>
                "回归判定 acceptable（线性≤1e-6 或 R²≥0.98）→ Pass，否则 Fail；参考值全相同或有效参考点不足 2 个 → Invalid（referenceDegenerate/referenceMissing）；每个参考值重复少于 2 次 → Uncertain（linearityReplicatesInsufficient）；提供 Tolerance 且参考量程小于 Tolerance → Uncertain（referenceCoverageInsufficient）。",
            MetrologyStudyType.Stability =>
                "越限子组数=0 → Pass，否则 Fail（stabilityOutOfControl）；子组少于 2 个 → Invalid；精度声明固定为 NotAssessed（稳定性不直接给出精度合格声明）。",
            MetrologyStudyType.LoadingRepeatability =>
                "6·s_total/允许值 ≤10% → Pass；10%~30% → Uncertain；>30% → Fail；无允许值 → Uncertain；装夹少于 2 次 → Invalid。",
            MetrologyStudyType.GaugeCapability =>
                "Cg≥1.33 且 Cgk≥1.33 → Pass；1.00~1.33 → Uncertain；<1.00 → Fail。",
            MetrologyStudyType.ProcessCapability =>
                "Cpk≥1.33 → Pass；1.00~1.33 → Uncertain；<1.00 → Fail。",
            MetrologyStudyType.UncertaintyBudget =>
                "若提供 AccuracyRequirement 则要求 U≤AccuracyRequirement；否则按 2U/Tolerance≤25%（TUR≥4:1）→ Pass，25%~33.3% → Uncertain，>33.3% → Fail。",
            MetrologyStudyType.Guardband =>
                "全部样本落入接收限 [LSL+g, USL−g] → Pass；落入保护带内 → Uncertain；超出拒收限 → Fail。",
            _ => "按试验类型判定。"
        };
        return criteria + FormattableString.Invariant(
            $" 判定输入：ReferenceValue={Format(study.ReferenceValue)}，Tolerance={Format(study.Tolerance)}，AccuracyRequirement={Format(study.AccuracyRequirement)}，Unit={study.Statistics.Unit ?? "未指定"}。");
    }

    private static string SourceSummary(MetrologyStudy study)
    {
        var timed = study.Samples.Where(sample => sample.MeasuredAt is not null)
            .Select(sample => sample.MeasuredAt!.Value).OrderBy(time => time).ToArray();
        var timeRange = timed.Length == 0
            ? "未提供采集时间（MeasuredAt）"
            : $"采集时间范围 {timed[0].ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", Invariant)} ~ {timed[^1].ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", Invariant)} UTC（{timed.Length}/{study.SampleCount} 条带时间）";
        var appraisers = study.Samples.Select(sample => sample.Appraiser).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().Count();
        var parts = study.Samples.Select(sample => sample.Part).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().Count();
        var loads = study.Samples.Select(sample => sample.Load).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().Count();
        var trials = study.Samples.Select(sample => sample.Trial).Where(value => value is not null).Distinct().Count();
        return $"请求提交的原始样本 {study.SampleCount} 条；采集方式 {(study.AcquisitionMode == MetrologyAcquisitionMode.LiveReacquire ? "真实重新采集 LiveReacquire" : "固定图像重复计算 FixedImageRepeat")}；唯一 captureId {study.Evidence.DistinctCaptureIds} 个，唯一图像哈希 {study.Evidence.DistinctImageHashes} 个；{timeRange}；分组字段：评价人 {appraisers} 个、工件 {parts} 个、周期/装夹 {loads} 个、重复序号 {trials} 个。";
    }

    private static void AppendMarkdownCharts(StringBuilder builder, MetrologyStudy study)
    {
        if (study.Statistics.Charts is not { Count: > 0 } charts) return;
        builder.AppendLine("## 可视化数据");
        builder.AppendLine("图表与界面、Excel 的 Charts 工作表使用同一份后端计算结果；HTML/PDF 报告含内联 SVG 图。");
        foreach (var chart in charts)
        {
            builder.Append("### ").AppendLine(chart.Title);
            if (!string.IsNullOrWhiteSpace(chart.Summary))
                builder.Append("- 说明: ").AppendLine(chart.Summary);
            builder.AppendLine("| 系列 | 标签 | X | Y | 下限 | 上限 |");
            builder.AppendLine("|---|---|---:|---:|---:|---:|");
            foreach (var series in chart.Series ?? [])
            {
                foreach (var point in series.Points.Take(60))
                {
                    builder.Append("| ").Append(series.Name)
                        .Append(" | ").Append(point.Label ?? "")
                        .Append(" | ").Append(Format(point.X))
                        .Append(" | ").Append(Format(point.Y))
                        .Append(" | ").Append(Format(point.Lower))
                        .Append(" | ").Append(Format(point.Upper))
                        .AppendLine(" |");
                }
            }
            if (chart.ReferenceLines is { Count: > 0 } lines)
                builder.Append("- 参考线: ").AppendLine(string.Join("；", lines.Select(line => $"{line.Name}={Format(line.Value)}")));
            builder.AppendLine();
        }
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