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

        var matrix = new QualityConfusionMatrix(
            ExpectedOkTotal: 1000, ExpectedNgTotal: 100,
            TrueOk: 1000, TrueNg: 100);
        var quality = new AcceptanceQualityRates(1100, 0, 0.0, 0, 0.0, 1.0, matrix);
        var stability = new AcceptanceStabilityInfo(500, 500, 0, 100.0, 500, 0);
        var repeatability = ValidRepeatability();
        var signOff = AcceptanceReportBuilder.EvaluateConclusion(
            quality, takt, stability, "客户代表", "交付代表", repeatability);
        Assert.Equal("PASS", signOff.Conclusion);

        var badMatrix = matrix with { FalseOk = 2 };
        var badQuality = new AcceptanceQualityRates(1100, 0, 0.0, 2, 0.02, 0.998, badMatrix);
        var failSignOff = AcceptanceReportBuilder.EvaluateConclusion(
            badQuality, takt, stability, "客户代表", "交付代表", repeatability);
        Assert.Equal("FAIL", failSignOff.Conclusion);
    }

    [Fact]
    public void EvaluateConclusion_RejectsMissingSamples_AndRequiresValidRepeatabilityForPass()
    {
        var emptyTakt = AcceptanceReportBuilder.ComputeTaktPercentiles([], 120);
        Assert.Equal(0, emptyTakt.SampleCount);
        Assert.False(emptyTakt.MeetsTakt);
        Assert.Equal("无样本", AcceptanceReportFormat.Percent(null));
        Assert.Equal("无样本", AcceptanceReportFormat.PercentValue(null));

        var quality = new AcceptanceQualityRates(0, 0, null, 0, null, null, new QualityConfusionMatrix());
        var stability = new AcceptanceStabilityInfo(0, 0, 0, null, 0, 0);
        var fail = AcceptanceReportBuilder.EvaluateConclusion(
            quality, emptyTakt, stability, "客户", "交付", ValidRepeatability(), ["无有效时间窗证据"]);
        Assert.Equal("FAIL", fail.Conclusion);
        Assert.Contains("无有效时间窗证据", fail.Summary);
        Assert.Contains("没有已判定的数据集验证样本", fail.Summary);

        var durations = Enumerable.Range(1, 20).Select(i => (double)i).ToArray();
        var takt = AcceptanceReportBuilder.ComputeTaktPercentiles(durations, 120);
        var validQuality = new AcceptanceQualityRates(100, 0, 0, 0, 0, 1,
            new QualityConfusionMatrix(ExpectedOkTotal: 100, TrueOk: 100));
        var validStability = new AcceptanceStabilityInfo(20, 20, 0, 100, 20, 0);

        var withoutRepeatability = AcceptanceReportBuilder.EvaluateConclusion(
            validQuality, takt, validStability, "客户", "交付");
        Assert.Equal("CONDITIONAL_PASS", withoutRepeatability.Conclusion);
        Assert.Contains(withoutRepeatability.Conditions,
            item => item.Contains("无真 NG", StringComparison.Ordinal));

        var requiredButInvalid = AcceptanceReportBuilder.EvaluateConclusion(
            validQuality, takt, validStability, "客户", "交付",
            new AcceptanceRepeatabilityInfo("st-1", "GRR", "mm", 1, 0.1, 0.5, "Fail", "NotAssessed",
                Status: "Completed", ReasonCode: "notPass", Required: true, Matched: true, Valid: false, Issue: "failed"));
        Assert.Equal("FAIL", requiredButInvalid.Conclusion);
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
            QualityRates: new AcceptanceQualityRates(5000, 0, null, 0, 0.0, 1.0,
                new QualityConfusionMatrix(ExpectedNgTotal: 5000, UnlabeledTotal: 12, TrueNg: 5000)),
            Repeatability: new AcceptanceRepeatabilityInfo("st-1", "GRR", "mm", 10.0, 0.005, 1.67, "Pass", "Assessed",
                Status: "Completed", ReasonCode: "pass", Required: true, Matched: true, Valid: true),
            Takt: new AcceptanceTaktStats(500, 42, 65, 78, 45, 90, 500, true),
            Stability: new AcceptanceStabilityInfo(500, 500, 0, 100.0, 500, 0),
            FailureSamples: [new AcceptanceFailureSample("run-1", DateTimeOffset.UtcNow, "NG", "划痕检测", "阈值边界", "minLength 12->16")],
            SignOff: new AcceptanceSignOff("PASS", "验收通过", [], "张三", "李四", "2026-12-23"),
            Evidence: new AcceptanceEvidenceBinding("ST-1", "ProductionRuntime", 500, "job-1", 3, "abc", "def",
                "ds-1", "vr-1", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, "st-1", true, true,
                ["旧摘要已按混淆矩阵重新归一化。"], []));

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
        Assert.Contains("自动判定覆盖率", html);
        Assert.Contains("未标注", html);
        Assert.Contains("无样本", html);
        Assert.Contains("旧摘要已按混淆矩阵重新归一化", html);
    }

    [Fact]
    public void Exporters_RenderEvidenceBlockers()
    {
        var report = new AcceptanceReport(
            Project: new AcceptanceProjectInfo("FAT-002", "焊缝检测", "ACME", "EQ-1", "ST-1", "L1", "engineer", DateTimeOffset.UtcNow),
            Hardware: new AcceptanceHardwareConfig([], [], new AcceptanceOpticsSpec(null, null, false, null, null, null)),
            Versions: new AcceptanceVersionInfo("0.63.0", "Windows", null, null, null, null, null, null),
            Calibrations: [],
            DefectCategories: [],
            QualityRates: new AcceptanceQualityRates(0, 0, null, 0, null, null, new QualityConfusionMatrix()),
            Repeatability: new AcceptanceRepeatabilityInfo(null, null, "mm", null, null, null, "NotProvided", "NotAssessed",
                Status: "NotProvided", ReasonCode: "studyMissing", Required: true, Matched: false, Valid: false, Issue: "未提供"),
            Takt: new AcceptanceTaktStats(0, 0, 0, 0, 0, 0, 500, false),
            Stability: new AcceptanceStabilityInfo(0, 0, 0, null, 0, 0),
            FailureSamples: [],
            SignOff: new AcceptanceSignOff("FAIL", "证据不足", ["整改后复测"], "", "", "2026-12-23"),
            Evidence: new AcceptanceEvidenceBinding("ST-1", null, 0, null, null, null, null, null, null, null, null,
                null, true, false, ["提示项"], ["缺少验收时间窗", "未绑定验证运行"]));

        var html = AcceptanceHtmlReportBuilder.Build(report);
        Assert.Contains("验收阻塞项", html);
        Assert.Contains("缺少验收时间窗", html);
        Assert.Contains("未绑定验证运行", html);
        Assert.Contains("提示项", html);

        var xlsx = AcceptanceExcelExporter.Build(report);
        using var ms = new MemoryStream(xlsx);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = reader.ReadToEnd();
        Assert.Contains("缺少验收时间窗", xml);
        Assert.Contains("未绑定验证运行", xml);
        Assert.Contains("无样本", xml);
    }

    private static AcceptanceRepeatabilityInfo ValidRepeatability()
        => new("st-1", "GRR", "mm", 10.0, 0.005, 1.67, "Pass", "Assessed",
            Status: "Completed", ReasonCode: "pass", Required: true, Matched: true, Valid: true);
}
