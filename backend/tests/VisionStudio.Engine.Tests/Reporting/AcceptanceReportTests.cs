using System.IO.Compression;
using VisionStudio.Engine.Reporting;

namespace VisionStudio.Engine.Tests.Reporting;

public sealed class AcceptanceReportTests
{
    [Fact]
    public void ComputeTaktPercentiles_AndEvaluateConclusion_WorkCorrectly()
    {
        var durations = Enumerable.Range(1, 100).Select(i => (double)i).ToArray();
        var takt = AcceptanceReportBuilder.ComputeTaktPercentiles(durations, targetTaktMs: 120);

        Assert.Equal(100, takt.SampleCount);
        Assert.InRange(takt.P50Ms, 49.0, 52.0);
        Assert.InRange(takt.P95Ms, 94.0, 97.0);
        Assert.InRange(takt.P99Ms, 98.0, 100.0);
        Assert.True(takt.MeetsTakt);

        var quality = new AcceptanceQualityRates(5000, 5, 0.001, 0, 0.0, 0.999);
        var stability = new AcceptanceStabilityInfo(500, 500, 0, 100.0, 500, 0);
        var signOff = AcceptanceReportBuilder.EvaluateConclusion(quality, takt, stability, "客户代表", "交付代表");
        Assert.Equal("PASS", signOff.Conclusion);

        var badQuality = new AcceptanceQualityRates(5000, 5, 0.001, 100, 0.02, 0.979);
        var failSignOff = AcceptanceReportBuilder.EvaluateConclusion(badQuality, takt, stability, "客户代表", "交付代表");
        Assert.Equal("FAIL", failSignOff.Conclusion);
    }

    [Fact]
    public void AcceptanceExcelExporter_AndHtmlBuilder_ProduceValidArtifacts()
    {
        var report = new AcceptanceReport(
            Project: new AcceptanceProjectInfo("FAT-001", "焊缝检测", "ACME", "EQ-1", "ST-1", "L1", "engineer", DateTimeOffset.UtcNow),
            Hardware: new AcceptanceHardwareConfig(
                [new AcceptanceCameraSpec("cam-1", "Basler 5MP", "Basler", 5000, 2, "Mono8")],
                [new AcceptanceLightSpec("light-1", "4CH LED", 4, "CH1:180, CH2:120")],
                new AcceptanceOpticsSpec("focus-1", 22.5, true, "pol-1", "Crossed", 90)),
            Versions: new AcceptanceVersionInfo("0.63.0", "Windows", "job-1", "焊缝工单", 3, "wf-1", "abc", "def"),
            Calibrations: [new AcceptanceCalibrationItem("cal-1", "Planar", "1", "0.02 mm/px", "Published")],
            DefectCategories: [new AcceptanceDefectCategoryStat("划痕", 5000, 4950, 50)],
            QualityRates: new AcceptanceQualityRates(5000, 5, 0.001, 0, 0.0, 0.999),
            Repeatability: new AcceptanceRepeatabilityInfo("st-1", "GRR", "mm", 10.0, 0.005, 1.67, "A", "GRR < 10%"),
            Takt: new AcceptanceTaktStats(500, 42, 65, 78, 45, 90, 500, true),
            Stability: new AcceptanceStabilityInfo(500, 500, 0, 100.0, 500, 0),
            FailureSamples: [new AcceptanceFailureSample("run-1", DateTimeOffset.UtcNow, "NG", "划痕检测", "阈值边界", "minLength 12->16")],
            SignOff: new AcceptanceSignOff("PASS", "验收通过", [], "张三", "李四", "2026-12-23"));

        var xlsxBytes = AcceptanceExcelExporter.Build(report);
        Assert.True(xlsxBytes.Length > 500);
        using (var ms = new MemoryStream(xlsxBytes))
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            Assert.NotNull(zip.GetEntry("xl/workbook.xml"));
            Assert.NotNull(zip.GetEntry("xl/worksheets/sheet1.xml"));
            Assert.NotNull(zip.GetEntry("xl/worksheets/sheet5.xml"));
        }

        var html = AcceptanceHtmlReportBuilder.Build(report);
        Assert.Contains("客户验收结论与签字页", html);
        Assert.Contains("FAT-001", html);
        Assert.Contains("PASS", html);
    }
}
