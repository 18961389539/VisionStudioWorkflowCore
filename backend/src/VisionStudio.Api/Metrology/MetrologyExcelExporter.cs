using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace VisionStudio.Api.Metrology;

/// <summary>
/// 无第三方依赖的最小 OpenXML 导出器：写出可被 Excel/WPS 直接打开的 .xlsx。
/// 报告含 Summary（结论/统计/设备上下文）与 Samples（逐样本）两个工作表。
/// </summary>
public static class MetrologyExcelExporter
{
    public static byte[] Build(MetrologyStudy study)
    {
        ArgumentNullException.ThrowIfNull(study);
        var summary = BuildSummaryRows(study);
        var samples = BuildSampleRows(study);
        return BuildWorkbook([("Summary", summary), ("Samples", samples)]);
    }

    private static List<object[]> BuildSummaryRows(MetrologyStudy study)
    {
        var rows = new List<object[]>
        {
            new object[] { "Field", "Value" },
            new object[] { "Name", study.Name },
            new object[] { "StudyId", study.Id },
            new object[] { "StudyType", study.StudyType.ToString() },
            new object[] { "AcquisitionMode", study.AcquisitionMode.ToString() },
            new object[] { "Status", study.Status.ToString() },
            new object[] { "QualityGrade", study.QualityGrade },
            new object[] { "ReasonCode", study.ReasonCode },
            new object[] { "AccuracyClaim", study.AccuracyClaim },
            new object[] { "GeneratedAtUtc", study.CompletedAt.ToString("u", CultureInfo.InvariantCulture) },
            new object[] { "SampleCount", study.SampleCount },
            new object[] { "EvidenceStatus", study.Evidence.Status },
            new object[] { "DistinctCaptureIds", study.Evidence.DistinctCaptureIds },
            new object[] { "EvidenceMessage", study.Evidence.Message },
            Array.Empty<object>(),
            new object[] { "Metric", "Value" },
            Metric("Mean", study.Statistics.Mean),
            Metric("StandardDeviation", study.Statistics.StandardDeviation),
            Metric("Minimum", study.Statistics.Minimum),
            Metric("Maximum", study.Statistics.Maximum),
            Metric("Range", study.Statistics.Range),
            Metric("Bias", study.Statistics.Bias),
            Metric("BiasPercent", study.Statistics.BiasPercent),
            Metric("RepeatabilityStdDev", study.Statistics.RepeatabilityStdDev),
            Metric("ExpandedUncertainty", study.Statistics.ExpandedUncertainty),
            Metric("TotalError", study.Statistics.TotalError),
            Metric("PercentTolerance", study.Statistics.PercentTolerance),
            Metric("Grr", study.Statistics.Grr),
            Metric("PercentGrr", study.Statistics.PercentGrr),
            Metric("Reproducibility", study.Statistics.Reproducibility),
            Metric("DistinctCategories", study.Statistics.DistinctCategories),
            Metric("Slope", study.Statistics.Slope),
            Metric("RSquared", study.Statistics.RSquared),
            Metric("OutOfControlSubgroups", study.Statistics.OutOfControlSubgroups),
            Array.Empty<object>(),
            new object[] { "EquipmentField", "Value" },
            Text("StationId", study.Equipment.StationId),
            Text("CameraId", study.Equipment.CameraId),
            Text("CameraModel", study.Equipment.CameraModel),
            Text("LensModel", study.Equipment.LensModel),
            Text("CalibrationId", study.Equipment.CalibrationId),
            Text("CalibrationVersion", study.Equipment.CalibrationVersion?.ToString(CultureInfo.InvariantCulture)),
            Text("CalibrationStatus", study.Equipment.CalibrationStatus),
            Text("JobId", study.Equipment.JobId),
            Text("RecipeVersion", study.Equipment.RecipeVersion?.ToString(CultureInfo.InvariantCulture)),
            Text("WorkflowHash", study.Equipment.WorkflowHash),
            Text("AlgorithmBackend", study.Equipment.AlgorithmBackend),
            Text("AlgorithmVersion", study.Equipment.AlgorithmVersion),
            Text("SoftwareVersion", study.Equipment.SoftwareVersion),
            Array.Empty<object>(),
            new object[] { "Notes", study.Notes ?? string.Empty },
            new object[] { "AccuracyNotice", "精度指标以客户公差、设备条件与测量方案约定为准；未约定时不承诺绝对精度。" }
        };
        return rows;
    }

    private static List<object[]> BuildSampleRows(MetrologyStudy study)
    {
        var rows = new List<object[]>
        {
            new object[] { "Index", "Value", "Reference", "Appraiser", "Part", "Trial", "Load", "CaptureId", "ImageHash", "MeasuredAt" }
        };
        foreach (var sample in study.Samples)
        {
            rows.Add(new object[]
            {
                sample.Index,
                sample.Value,
                sample.Reference is { } reference ? reference : string.Empty,
                sample.Appraiser ?? string.Empty,
                sample.Part ?? string.Empty,
                sample.Trial is { } trial ? trial : string.Empty,
                sample.Load ?? string.Empty,
                sample.CaptureId ?? string.Empty,
                sample.ImageHash ?? string.Empty,
                sample.MeasuredAt?.ToString("u", CultureInfo.InvariantCulture) ?? string.Empty
            });
        }
        return rows;
    }

    private static object[] Metric(string name, double value) => new object[] { name, value };
    private static object[] Metric(string name, double? value) => new object[] { name, value is { } number ? number : string.Empty };
    private static object[] Metric(string name, int? value) => new object[] { name, value is { } number ? number : string.Empty };
    private static object[] Text(string name, string? value) => new object[] { name, value ?? "未提供" };

    private static byte[] BuildWorkbook(IReadOnlyList<(string Name, List<object[]> Rows)> sheets)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "[Content_Types].xml", ContentTypes(sheets.Count));
            WriteEntry(archive, "_rels/.rels", RootRelationships());
            WriteEntry(archive, "xl/workbook.xml", WorkbookXml(sheets.Select(sheet => sheet.Name).ToArray()));
            WriteEntry(archive, "xl/_rels/workbook.xml.rels", WorkbookRelationships(sheets.Count));
            WriteEntry(archive, "xl/styles.xml", StylesXml());
            for (var i = 0; i < sheets.Count; i++)
                WriteEntry(archive, $"xl/worksheets/sheet{i + 1}.xml", SheetXml(sheets[i].Rows));
        }
        return stream.ToArray();
    }

    private static string ContentTypes(int sheetCount)
    {
        var builder = new StringBuilder("""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
<Default Extension="xml" ContentType="application/xml"/>
<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
""");
        for (var i = 0; i < sheetCount; i++)
            builder.Append("<Override PartName=\"/xl/worksheets/sheet").Append(i + 1)
                .AppendLine(".xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        builder.AppendLine("</Types>");
        return builder.ToString();
    }

    private static string RootRelationships() => """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
</Relationships>
""";

    private static string WorkbookXml(IReadOnlyList<string> sheetNames)
    {
        var builder = new StringBuilder("""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
<sheets>
""");
        for (var i = 0; i < sheetNames.Count; i++)
            builder.Append("<sheet name=\"").Append(Escape(sheetNames[i])).Append("\" sheetId=\"")
                .Append(i + 1).Append("\" r:id=\"rId").Append(i + 1).AppendLine("\"/>");
        builder.AppendLine("</sheets></workbook>");
        return builder.ToString();
    }

    private static string WorkbookRelationships(int sheetCount)
    {
        var builder = new StringBuilder("""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
""");
        for (var i = 0; i < sheetCount; i++)
            builder.Append("<Relationship Id=\"rId").Append(i + 1)
                .Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet")
                .Append(i + 1).AppendLine(".xml\"/>");
        builder.Append("<Relationship Id=\"rId").Append(sheetCount + 1)
            .AppendLine("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
        builder.AppendLine("</Relationships>");
        return builder.ToString();
    }

    private static string StylesXml() => """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
<fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts>
<fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
<borders count="1"><border/></borders>
<cellStyleXfs count="1"><xf/></cellStyleXfs>
<cellXfs count="2"><xf xfId="0"/><xf fontId="1" xfId="0" applyFont="1"/></cellXfs>
</styleSheet>
""";

    private static string SheetXml(IReadOnlyList<object[]> rows)
    {
        var builder = new StringBuilder("""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>
""");
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            builder.Append("<row r=\"").Append(rowIndex + 1).AppendLine("\">");
            var cells = rows[rowIndex];
            for (var columnIndex = 0; columnIndex < cells.Length; columnIndex++)
            {
                var value = cells[columnIndex];
                var reference = ColumnName(columnIndex) + (rowIndex + 1).ToString(CultureInfo.InvariantCulture);
                // 首行按表头样式加粗。
                var style = rowIndex == 0 ? " s=\"1\"" : string.Empty;
                if (value is double number)
                {
                    builder.Append("<c r=\"").Append(reference).Append('"').Append(style)
                        .Append("><v>").Append(number.ToString("0.######", CultureInfo.InvariantCulture)).AppendLine("</v></c>");
                }
                else if (value is int integer)
                {
                    builder.Append("<c r=\"").Append(reference).Append('"').Append(style)
                        .Append("><v>").Append(integer.ToString(CultureInfo.InvariantCulture)).AppendLine("</v></c>");
                }
                else
                {
                    var text = value?.ToString() ?? string.Empty;
                    if (text.Length == 0) continue;
                    builder.Append("<c r=\"").Append(reference).Append('"').Append(style)
                        .Append(" t=\"inlineStr\"><is><t xml:space=\"preserve\">").Append(Escape(text))
                        .AppendLine("</t></is></c>");
                }
            }
            builder.AppendLine("</row>");
        }
        builder.AppendLine("</sheetData></worksheet>");
        return builder.ToString();
    }

    private static string ColumnName(int index)
    {
        var builder = new StringBuilder();
        var value = index + 1;
        while (value > 0)
        {
            value--;
            builder.Insert(0, (char)('A' + value % 26));
            value /= 26;
        }
        return builder.ToString();
    }

    private static string Escape(string value) => SecurityElement.Escape(value) ?? string.Empty;

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}