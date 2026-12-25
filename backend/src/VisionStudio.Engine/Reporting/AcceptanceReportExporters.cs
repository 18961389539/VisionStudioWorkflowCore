using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security;
using System.Text;

namespace VisionStudio.Engine.Reporting;

/// <summary>无第三方依赖的 OpenXML (.xlsx) 客户验收报告导出器。</summary>
public static class AcceptanceExcelExporter
{
    public static byte[] Build(AcceptanceReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var matrix = report.QualityRates.ConfusionMatrix;
        var evidence = report.Evidence;

        var summary = new List<object[]>
        {
            new object[] { "类别", "项目", "值" },
            new object[] { "项目信息", "报告类型", report.Project.ReportType },
            new object[] { "项目信息", "报告编号", report.Project.ReportId },
            new object[] { "项目信息", "项目名称", report.Project.ProjectName },
            new object[] { "项目信息", "客户名称", report.Project.CustomerName },
            new object[] { "项目信息", "设备编号", report.Project.EquipmentCode },
            new object[] { "项目信息", "工位/产线", $"{report.Project.StationId} / {report.Project.LineName}" },
            new object[] { "项目信息", "生成时间", report.Project.GeneratedAt.ToString("u", CultureInfo.InvariantCulture) },
            new object[] { "版本信息", "软件版本", report.Versions.SoftwareVersion },
            new object[] { "版本信息", "工单 / 配方版本", $"{report.Versions.JobId ?? "-"} v{report.Versions.RecipeVersion?.ToString() ?? "-"}" },
            new object[] { "版本信息", "工作流哈希", report.Versions.WorkflowHash ?? "-" },
            new object[] { "版本信息", "依赖清单哈希", report.Versions.DependencyManifestHash ?? "-" },
            new object[] { "证据绑定", "工位 / 追溯来源", $"{report.Project.StationId} / {evidence?.TraceSource ?? "-"}" },
            new object[] { "证据绑定", "追溯时间窗", $"{evidence?.From?.ToString("u", CultureInfo.InvariantCulture) ?? "-"} ~ {evidence?.To?.ToString("u", CultureInfo.InvariantCulture) ?? "-"} ({evidence?.TraceCount ?? 0} 条)" },
            new object[] { "证据绑定", "数据集 / 验证运行", $"{evidence?.DatasetId ?? "-"} / {evidence?.ValidationRunId ?? "-"}" },
            new object[] { "证据绑定", "计量研究", $"{evidence?.MetrologyStudyId ?? "-"} (必需={evidence?.MetrologyRequired ?? false}, 匹配={evidence?.MetrologyMatched ?? false})" },
            new object[] { "质量指标", "真 OK / 真 NG / 未标注", matrix is null ? "-" : $"{matrix.ExpectedOkTotal} / {matrix.ExpectedNgTotal} / {matrix.UnlabeledTotal}" },
            new object[] { "质量指标", "验证完成样本数", report.QualityRates.TotalValidated },
            new object[] { "质量指标", "误检数 / 误检率", $"{report.QualityRates.FalsePositiveCount} ({AcceptanceReportFormat.Percent(report.QualityRates.FalsePositiveRate)})" },
            new object[] { "质量指标", "漏放数 / 漏放率", $"{report.QualityRates.FalseNegativeCount} ({AcceptanceReportFormat.Percent(report.QualityRates.FalseNegativeRate)})" },
            new object[] { "质量指标", "已判定准确率", AcceptanceReportFormat.Percent(matrix?.JudgedAccuracy ?? report.QualityRates.DetectionAccuracy) },
            new object[] { "质量指标", "自动判定覆盖率", AcceptanceReportFormat.Percent(matrix?.AutomaticCoverage) },
            new object[] { "混淆矩阵", "TRUE_OK / TRUE_NG", matrix is null ? "-" : $"{matrix.TrueOk} / {matrix.TrueNg}" },
            new object[] { "混淆矩阵", "FALSE_OK(漏放) / FALSE_NG(误检)", matrix is null ? "-" : $"{matrix.FalseOk} / {matrix.FalseNg}" },
            new object[] { "混淆矩阵", "REVIEW / ERROR / UNKNOWN", matrix is null ? "-" : $"{matrix.Review} / {matrix.Error} / {matrix.Unknown}" },
            new object[] { "混淆矩阵", "SKIPPED / CANCELLED", matrix is null ? "-" : $"{matrix.Skipped} / {matrix.Cancelled}" },
            new object[] { "真 NG 分桶", "漏放 / 复核 / 异常占真 NG", matrix is null ? "-" : $"{AcceptanceReportFormat.Percent(matrix.FalseNegativeRate)} / {AcceptanceReportFormat.Percent(matrix.ExpectedNgReviewRate)} / {AcceptanceReportFormat.Percent(matrix.ExpectedNgErrorRate)}" },
            new object[] { "节拍指标", "P50 / P95 / P99 (ms)", $"{report.Takt.P50Ms:F1} / {report.Takt.P95Ms:F1} / {report.Takt.P99Ms:F1}" },
            new object[] { "节拍指标", "目标节拍 (ms)", report.Takt.TargetTaktMs },
            new object[] { "稳定性", "运行总次数 / 成功率", $"{report.Stability.TotalRuns} / {AcceptanceReportFormat.PercentValue(report.Stability.UptimePercent)}" },
            new object[] { "重复精度", "状态 / 等级 / 精度声明", $"{report.Repeatability.Status ?? "-"} / {report.Repeatability.QualityGrade} ({report.Repeatability.AccuracyClaim})" },
            new object[] { "重复精度", "必需 / 匹配 / 有效", $"{report.Repeatability.Required} / {report.Repeatability.Matched} / {report.Repeatability.Valid}" },
            new object[] { "重复精度", "原因码 / 说明", $"{report.Repeatability.ReasonCode ?? "-"} / {report.Repeatability.Issue ?? "-"}" },
            new object[] { "验收结论", "结论", report.SignOff.Conclusion },
            new object[] { "验收结论", "说明", report.SignOff.Summary },
        };
        if (evidence is not null)
        {
            foreach (var issue in evidence.Issues)
                summary.Add(["证据绑定", "提示", issue]);
            foreach (var blocker in evidence.Blockers)
                summary.Add(["证据绑定", "阻塞项", blocker]);
        }

        var hardware = new List<object[]>
        {
            new object[] { "类型", "ID", "名称", "关键配置" },
        };
        foreach (var c in report.Hardware.Cameras)
            hardware.Add(["Camera", c.Id, c.Name, $"{c.Driver} | Exp={c.ExposureUs}us | Gain={c.GainDb}dB | {c.PixelFormat}"]);
        foreach (var l in report.Hardware.Lights)
            hardware.Add(["Light", l.Id, l.Name, $"{l.ChannelCount}CH | {l.ChannelSummary}"]);
        hardware.Add(["Optics", report.Hardware.Optics.FocusActuatorId ?? "-", "Focus/Polarizer",
            $"Focus={report.Hardware.Optics.FocusPositionMm?.ToString("F2") ?? "-"}mm | Polarizer={report.Hardware.Optics.PolarizerMode ?? "-"} ({report.Hardware.Optics.PolarizerAngleDeg?.ToString("F0") ?? "-"}°)"]);
        foreach (var cal in report.Calibrations)
            hardware.Add(["Calibration", cal.AssetId, cal.Kind, $"v{cal.Version ?? "-"} | {cal.AccuracySummary} | {cal.Status}"]);

        var defects = new List<object[]>
        {
            new object[] { "缺陷类别", "样本总数", "OK", "NG" }
        };
        foreach (var d in report.DefectCategories)
            defects.Add([d.Category, d.SampleCount, d.OkCount, d.NgCount]);

        var failures = new List<object[]>
        {
            new object[] { "RunId", "时间", "复判结果", "首错节点", "失败原因", "根因备注" }
        };
        foreach (var f in report.FailureSamples)
            failures.Add([f.RunId, f.Timestamp.ToString("u", CultureInfo.InvariantCulture), f.Disposition, f.FailingNode ?? "-", f.Reason, f.RootCauseNote ?? "-"]);

        var signOff = new List<object[]>
        {
            new object[] { "签字项", "内容" },
            new object[] { "验收结论", report.SignOff.Conclusion },
            new object[] { "结论说明", report.SignOff.Summary },
            new object[] { "客户代表签字", report.SignOff.CustomerRepresentative },
            new object[] { "供应商代表签字", report.SignOff.SupplierRepresentative },
            new object[] { "验收日期", report.SignOff.AcceptanceDate }
        };

        var nodesSheet = new List<object[]> { new object[] { "节点 ID", "名称", "类型", "参数数" } };
        foreach (var n in report.NodeInventory ?? [])
            nodesSheet.Add([n.NodeId, n.Name, n.Type, n.ParameterCount]);

        var paramsSheet = new List<object[]> { new object[] { "参数目标", "值", "来源" } };
        foreach (var p in report.ParameterInventory ?? [])
            paramsSheet.Add([p.Target, p.ValueSummary, p.Source]);

        var samplesSheet = new List<object[]> { new object[] { "样本 ID", "来源", "预期", "实测", "耗时 (ms)", "备注" } };
        foreach (var s in report.TestSamples ?? [])
            samplesSheet.Add([s.SampleId, s.Source, s.ExpectedDisposition ?? "-", s.ActualDisposition, s.DurationMs, s.Note ?? "-"]);

        var measSheet = new List<object[]> { new object[] { "测量项", "单位", "名义值", "下公差", "上公差", "均值", "标准差", "Cpk", "等级" } };
        foreach (var m in report.MeasurementResults ?? [])
            measSheet.Add([m.MetricName, m.Unit, m.Nominal?.ToString("F4") ?? "-", m.LowerTol?.ToString("F4") ?? "-", m.UpperTol?.ToString("F4") ?? "-", m.Mean?.ToString("F4") ?? "-", m.StdDev?.ToString("F4") ?? "-", m.Cpk?.ToString("F2") ?? "-", m.Grade]);

        var excSheet = new List<object[]> { new object[] { "来源", "代码", "级别", "消息", "时间", "状态" } };
        foreach (var e in report.ExceptionRecords ?? [])
            excSheet.Add([e.Source, e.Code, e.Severity, e.Message, e.OccurredAt.ToString("u", CultureInfo.InvariantCulture), e.Status]);

        return BuildWorkbook([
            ("Summary", summary),
            ("Hardware_Cal", hardware),
            ("Nodes", nodesSheet),
            ("Parameters", paramsSheet),
            ("TestSamples", samplesSheet),
            ("Measurements", measSheet),
            ("Defects", defects),
            ("Failures", failures),
            ("Exceptions", excSheet),
            ("SignOff", signOff)
        ]);
    }

    private static byte[] BuildWorkbook(IReadOnlyList<(string Name, List<object[]> Rows)> sheets)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "[Content_Types].xml", BuildContentTypes(sheets.Count));
            WriteEntry(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                "</Relationships>");
            WriteEntry(zip, "xl/workbook.xml", BuildWorkbookXml(sheets));
            WriteEntry(zip, "xl/_rels/workbook.xml.rels", BuildWorkbookRels(sheets.Count));

            for (int i = 0; i < sheets.Count; i++)
                WriteEntry(zip, $"xl/worksheets/sheet{i + 1}.xml", BuildSheetXml(sheets[i].Rows));
        }
        return ms.ToArray();
    }

    private static string BuildContentTypes(int count)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
        sb.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
        sb.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        sb.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-package.spreadsheetml.sheet.main+xml\"/>");
        for (int i = 1; i <= count; i++)
            sb.Append($"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        sb.Append("</Types>");
        return sb.ToString();
    }

    private static string BuildWorkbookXml(IReadOnlyList<(string Name, List<object[]> Rows)> sheets)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
        for (int i = 0; i < sheets.Count; i++)
            sb.Append($"<sheet name=\"{SecurityElement.Escape(sheets[i].Name)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>");
        sb.Append("</sheets></workbook>");
        return sb.ToString();
    }

    private static string BuildWorkbookRels(int count)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        for (int i = 1; i <= count; i++)
            sb.Append($"<Relationship Id=\"rId{i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i}.xml\"/>");
        sb.Append("</Relationships>");
        return sb.ToString();
    }

    private static string BuildSheetXml(IReadOnlyList<object[]> rows)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        for (int r = 0; r < rows.Count; r++)
        {
            sb.Append($"<row r=\"{r + 1}\">");
            var row = rows[r];
            for (int c = 0; c < row.Length; c++)
            {
                var cellRef = $"{(char)('A' + c)}{r + 1}";
                var val = row[c];
                if (val is int or long or double or float or decimal)
                {
                    sb.Append($"<c r=\"{cellRef}\"><v>{Convert.ToString(val, CultureInfo.InvariantCulture)}</v></c>");
                }
                else
                {
                    var text = SecurityElement.Escape(val?.ToString() ?? string.Empty);
                    sb.Append($"<c r=\"{cellRef}\" t=\"inlineStr\"><is><t>{text}</t></is></c>");
                }
            }
            sb.Append("</row>");
        }
        sb.Append("</sheetData></worksheet>");
        return sb.ToString();
    }

    private static void WriteEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}

/// <summary>生成打印就绪 A4 HTML 客户验收报告（含正式签字页，供浏览器预览或 Chromium 无头打印为 PDF）。</summary>
public static class AcceptanceHtmlReportBuilder
{
    public static string Build(AcceptanceReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        static string H(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);
        var matrix = report.QualityRates.ConfusionMatrix;
        var evidence = report.Evidence;

        var sb = new StringBuilder();
        sb.Append("""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<title>客户验收报告</title>
<style>
  @page { size: A4; margin: 16mm; }
  body { font-family: "Microsoft YaHei", "PingFang SC", sans-serif; color: #1f2937; font-size: 12px; line-height: 1.5; }
  h1 { font-size: 20px; border-bottom: 2px solid #1677ff; padding-bottom: 6px; margin-bottom: 12px; }
  h2 { font-size: 14px; color: #1677ff; margin: 16px 0 6px; border-left: 3px solid #1677ff; padding-left: 8px; }
  table { width: 100%; border-collapse: collapse; margin-bottom: 10px; }
  th, td { border: 1px solid #d1d5db; padding: 5px 8px; text-align: left; }
  th { background: #f3f4f6; font-weight: 600; }
  .badge { display: inline-block; padding: 2px 8px; border-radius: 4px; font-weight: 600; }
  .PASS { background: #dcfce7; color: #166534; }
  .CONDITIONAL_PASS { background: #fef9c3; color: #854d0e; }
  .FAIL { background: #fee2e2; color: #991b1b; }
  .sign-page { page-break-before: always; padding-top: 24px; }
  .sign-box { display: grid; grid-template-columns: 1fr 1fr; gap: 24px; margin-top: 32px; }
  .sign-card { border: 1px solid #d1d5db; padding: 16px; min-height: 120px; }
</style>
</head>
<body>
""");
        sb.Append($"<h1>VisionStudio 工业视觉系统客户验收报告</h1>");
        sb.Append($"<p>报告编号：<strong>{H(report.Project.ReportId)}</strong> &nbsp;|&nbsp; 生成时间：{report.Project.GeneratedAt:yyyy-MM-dd HH:mm}</p>");

        sb.Append("<h2>1. 项目信息与设备编号</h2><table><tbody>");
        sb.Append($"<tr><th>项目名称</th><td>{H(report.Project.ProjectName)}</td><th>客户名称</th><td>{H(report.Project.CustomerName)}</td></tr>");
        sb.Append($"<tr><th>设备编号</th><td>{H(report.Project.EquipmentCode)}</td><th>产线 / 工位</th><td>{H(report.Project.LineName)} / {H(report.Project.StationId)}</td></tr>");
        sb.Append($"<tr><th>软件版本</th><td>{H(report.Versions.SoftwareVersion)}</td><th>配方版本</th><td>{H(report.Versions.JobId)} v{report.Versions.RecipeVersion}</td></tr>");
        sb.Append($"<tr><th>工作流哈希</th><td>{H(report.Versions.WorkflowHash ?? "-")}</td><th>依赖清单哈希</th><td>{H(report.Versions.DependencyManifestHash ?? "-")}</td></tr>");
        sb.Append($"<tr><th>验收时间窗</th><td>{H(evidence?.From?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-")} ~ {H(evidence?.To?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-")}</td><th>追溯来源 / 条数</th><td>{H(evidence?.TraceSource ?? "-")} / {evidence?.TraceCount ?? 0}</td></tr>");
        sb.Append($"<tr><th>数据集 / 验证运行</th><td>{H(evidence?.DatasetId ?? "-")} / {H(evidence?.ValidationRunId ?? "-")}</td><th>计量研究</th><td>{H(evidence?.MetrologyStudyId ?? "-")}（必需={evidence?.MetrologyRequired ?? false}，匹配={evidence?.MetrologyMatched ?? false}）</td></tr>");
        sb.Append("</tbody></table>");

        sb.Append("<h2>2. 相机、镜头与光源配置</h2><table><thead><tr><th>类型</th><th>编号</th><th>名称</th><th>配置参数</th></tr></thead><tbody>");
        foreach (var c in report.Hardware.Cameras)
            sb.Append($"<tr><td>相机</td><td>{H(c.Id)}</td><td>{H(c.Name)}</td><td>{H(c.Driver)} / 曝光 {c.ExposureUs}us / 增益 {c.GainDb}dB</td></tr>");
        foreach (var l in report.Hardware.Lights)
            sb.Append($"<tr><td>光源</td><td>{H(l.Id)}</td><td>{H(l.Name)}</td><td>{l.ChannelCount} 通道 / {H(l.ChannelSummary)}</td></tr>");
        sb.Append($"<tr><td>镜头/偏振</td><td>{H(report.Hardware.Optics.FocusActuatorId ?? "-")}</td><td>光学附件</td><td>对焦 {report.Hardware.Optics.FocusPositionMm?.ToString("F2") ?? "-"}mm / 偏振 {H(report.Hardware.Optics.PolarizerMode ?? "-")}</td></tr>");
        sb.Append("</tbody></table>");

        sb.Append("<h2>3. 标定结果</h2><table><thead><tr><th>资产 ID</th><th>类型</th><th>版本</th><th>精度摘要</th><th>状态</th></tr></thead><tbody>");
        foreach (var cal in report.Calibrations)
            sb.Append($"<tr><td>{H(cal.AssetId)}</td><td>{H(cal.Kind)}</td><td>{H(cal.Version ?? "-")}</td><td>{H(cal.AccuracySummary)}</td><td>{H(cal.Status)}</td></tr>");
        if (report.Calibrations.Count == 0)
            sb.Append("<tr><td colspan=\"5\">暂无绑定标定资产</td></tr>");
        sb.Append("</tbody></table>");

        sb.Append("<h2>4. 缺陷类别、混淆矩阵与自动覆盖率</h2>");
        if (report.DefectCategories.Count > 0)
        {
            sb.Append("<table><thead><tr><th>类别</th><th>样本总数</th><th>OK</th><th>NG</th><th>未标注</th></tr></thead><tbody>");
            foreach (var category in report.DefectCategories)
                sb.Append($"<tr><td>{H(category.Category)}</td><td>{category.SampleCount}</td><td>{category.OkCount}</td><td>{category.NgCount}</td><td>{category.UnlabeledCount}</td></tr>");
            sb.Append("</tbody></table>");
        }
        sb.Append("<table><tbody>");
        sb.Append($"<tr><th>真 OK / 真 NG / 未标注</th><td>{(matrix is null ? "-" : $"{matrix.ExpectedOkTotal} / {matrix.ExpectedNgTotal} / {matrix.UnlabeledTotal}")}</td><th>验证完成样本数</th><td>{report.QualityRates.TotalValidated}</td></tr>");
        sb.Append($"<tr><th>误检数 / 误检率（真 OK 判 NG）</th><td>{report.QualityRates.FalsePositiveCount} / {H(AcceptanceReportFormat.Percent(report.QualityRates.FalsePositiveRate))}</td><th>漏放数 / 漏放率（真 NG 判 OK）</th><td>{report.QualityRates.FalseNegativeCount} / {H(AcceptanceReportFormat.Percent(report.QualityRates.FalseNegativeRate))}</td></tr>");
        sb.Append($"<tr><th>已判定准确率</th><td>{H(AcceptanceReportFormat.Percent(matrix?.JudgedAccuracy ?? report.QualityRates.DetectionAccuracy))}</td><th>自动判定覆盖率</th><td>{H(AcceptanceReportFormat.Percent(matrix?.AutomaticCoverage))}</td></tr>");
        sb.Append($"<tr><th>TRUE_OK / TRUE_NG</th><td>{(matrix is null ? "-" : $"{matrix.TrueOk} / {matrix.TrueNg}")}</td><th>FALSE_OK / FALSE_NG</th><td>{(matrix is null ? "-" : $"{matrix.FalseOk} / {matrix.FalseNg}")}</td></tr>");
        sb.Append($"<tr><th>REVIEW / ERROR / UNKNOWN</th><td>{(matrix is null ? "-" : $"{matrix.Review} / {matrix.Error} / {matrix.Unknown}")}</td><th>SKIPPED / CANCELLED</th><td>{(matrix is null ? "-" : $"{matrix.Skipped} / {matrix.Cancelled}")}</td></tr>");
        sb.Append($"<tr><th>真 NG 漏放 / 复核 / 异常占比</th><td colspan=\"3\">{(matrix is null ? "-" : $"{AcceptanceReportFormat.Percent(matrix.FalseNegativeRate)} / {AcceptanceReportFormat.Percent(matrix.ExpectedNgReviewRate)} / {AcceptanceReportFormat.Percent(matrix.ExpectedNgErrorRate)}")}</td></tr>");
        sb.Append("</tbody></table>");

        sb.Append("<h2>5. 重复测量精度、节拍与连续运行稳定性</h2><table><tbody>");
        sb.Append($"<tr><th>重复性状态 / 结论 / 精度声明</th><td>{H(report.Repeatability.Status ?? "-")} / {H(report.Repeatability.QualityGrade)} / {H(report.Repeatability.AccuracyClaim)}</td><th>节拍 (P50 / P95 / P99)</th><td>{report.Takt.P50Ms:F1} / {report.Takt.P95Ms:F1} / {report.Takt.P99Ms:F1} ms (目标 {report.Takt.TargetTaktMs:F0} ms)</td></tr>");
        sb.Append($"<tr><th>重复性必需 / 匹配 / 有效</th><td>{report.Repeatability.Required} / {report.Repeatability.Matched} / {report.Repeatability.Valid}</td><th>原因码 / 说明</th><td>{H(report.Repeatability.ReasonCode ?? "-")} / {H(report.Repeatability.Issue ?? "-")}</td></tr>");
        sb.Append($"<tr><th>运行总次数 / 稳定率</th><td>{report.Stability.TotalRuns} 次 / {H(AcceptanceReportFormat.PercentValue(report.Stability.UptimePercent))}</td><th>最长连续成功 / 丢帧</th><td>{report.Stability.LongestSuccessStreak} 次 / {report.Stability.DroppedFrames} 帧</td></tr>");
        sb.Append("</tbody></table>");

        sb.Append("<h2>6. 失败样本及原因</h2><table><thead><tr><th>RunId</th><th>判定</th><th>首错节点</th><th>原因</th></tr></thead><tbody>");
        foreach (var f in report.FailureSamples.Take(20))
            sb.Append($"<tr><td>{H(f.RunId)}</td><td>{H(f.Disposition)}</td><td>{H(f.FailingNode ?? "-")}</td><td>{H(f.Reason)}</td></tr>");
        if (report.FailureSamples.Count == 0)
            sb.Append("<tr><td colspan=\"4\">无失败样本记录</td></tr>");
        sb.Append("</tbody></table>");

        if (report.NodeInventory is { Count: > 0 })
        {
            sb.Append("<h2>7. 节点清单</h2><table><thead><tr><th>节点 ID</th><th>名称</th><th>类型</th><th>参数数量</th></tr></thead><tbody>");
            foreach (var n in report.NodeInventory)
                sb.Append($"<tr><td>{H(n.NodeId)}</td><td>{H(n.Name)}</td><td>{H(n.Type)}</td><td>{n.ParameterCount}</td></tr>");
            sb.Append("</tbody></table>");
        }

        if (report.ParameterInventory is { Count: > 0 })
        {
            sb.Append("<h2>8. 参数清单</h2><table><thead><tr><th>参数目标</th><th>参数值</th><th>来源</th></tr></thead><tbody>");
            foreach (var p in report.ParameterInventory.Take(100))
                sb.Append($"<tr><td>{H(p.Target)}</td><td>{H(p.ValueSummary)}</td><td>{H(p.Source)}</td></tr>");
            sb.Append("</tbody></table>");
        }

        if (report.TestSamples is { Count: > 0 } || report.MeasurementResults is { Count: > 0 })
        {
            sb.Append("<h2>9. 测试样本与测量结果</h2>");
            if (report.MeasurementResults is { Count: > 0 })
            {
                sb.Append("<table><thead><tr><th>测量项</th><th>单位</th><th>名义值</th><th>公差</th><th>均值</th><th>标准差</th><th>Cpk</th><th>等级</th></tr></thead><tbody>");
                foreach (var m in report.MeasurementResults)
                    sb.Append($"<tr><td>{H(m.MetricName)}</td><td>{H(m.Unit)}</td><td>{m.Nominal?.ToString("F4") ?? "-"}</td><td>[{m.LowerTol?.ToString("F4") ?? "-"}, {m.UpperTol?.ToString("F4") ?? "-"}]</td><td>{m.Mean?.ToString("F4") ?? "-"}</td><td>{m.StdDev?.ToString("F4") ?? "-"}</td><td>{m.Cpk?.ToString("F2") ?? "-"}</td><td>{H(m.Grade)}</td></tr>");
                sb.Append("</tbody></table>");
            }
            if (report.TestSamples is { Count: > 0 })
            {
                sb.Append("<table><thead><tr><th>样本 ID</th><th>来源</th><th>实测判定</th><th>耗时 (ms)</th><th>备注</th></tr></thead><tbody>");
                foreach (var s in report.TestSamples.Take(30))
                    sb.Append($"<tr><td>{H(s.SampleId)}</td><td>{H(s.Source)}</td><td>{H(s.ActualDisposition)}</td><td>{s.DurationMs:F1}</td><td>{H(s.Note ?? "-")}</td></tr>");
                sb.Append("</tbody></table>");
            }
        }

        if (report.ExceptionRecords is { Count: > 0 })
        {
            sb.Append("<h2>10. 异常与告警记录</h2><table><thead><tr><th>来源</th><th>代码</th><th>级别</th><th>消息</th><th>时间</th><th>状态</th></tr></thead><tbody>");
            foreach (var e in report.ExceptionRecords.Take(30))
                sb.Append($"<tr><td>{H(e.Source)}</td><td>{H(e.Code)}</td><td>{H(e.Severity)}</td><td>{H(e.Message)}</td><td>{e.OccurredAt:yyyy-MM-dd HH:mm:ss}</td><td>{H(e.Status)}</td></tr>");
            sb.Append("</tbody></table>");
        }

        sb.Append("<div class=\"sign-page\">");
        sb.Append("<h1>客户验收结论与签字页</h1>");
        sb.Append($"<p>验收结论：<span class=\"badge {H(report.SignOff.Conclusion)}\">{H(report.SignOff.Conclusion)}</span></p>");
        sb.Append($"<p>{H(report.SignOff.Summary)}</p>");
        if (evidence?.Blockers.Count > 0)
        {
            sb.Append("<h2>验收阻塞项</h2><ul>");
            foreach (var blocker in evidence.Blockers)
                sb.Append($"<li>{H(blocker)}</li>");
            sb.Append("</ul>");
        }
        if (evidence?.Issues.Count > 0)
        {
            sb.Append("<h2>证据提示</h2><ul>");
            foreach (var issue in evidence.Issues)
                sb.Append($"<li>{H(issue)}</li>");
            sb.Append("</ul>");
        }
        if (report.SignOff.Conditions.Count > 0)
        {
            sb.Append("<ul>");
            foreach (var cond in report.SignOff.Conditions)
                sb.Append($"<li>{H(cond)}</li>");
            sb.Append("</ul>");
        }
        sb.Append("<div class=\"sign-box\">");
        sb.Append($"<div class=\"sign-card\"><strong>客户方代表（Customer）：</strong><p>{H(report.SignOff.CustomerRepresentative)}</p><p>签字：______________________</p><p>日期：{H(report.SignOff.AcceptanceDate)}</p></div>");
        sb.Append($"<div class=\"sign-card\"><strong>交付方代表（Supplier）：</strong><p>{H(report.SignOff.SupplierRepresentative)}</p><p>签字：______________________</p><p>日期：{H(report.SignOff.AcceptanceDate)}</p></div>");
        sb.Append("</div></div></body></html>");
        return sb.ToString();
    }
}
