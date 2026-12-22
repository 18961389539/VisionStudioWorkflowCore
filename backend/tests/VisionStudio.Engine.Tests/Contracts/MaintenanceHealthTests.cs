using VisionStudio.Engine.Maintenance;
using Xunit;

namespace VisionStudio.Engine.Tests;

/// <summary>标定到期巡检：有效期/临近到期/过期/未生效/无期限 + 看板报告。</summary>
public sealed class CalibrationExpiryInspectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ClassifiesAllValidityStates()
    {
        var records = new[]
        {
            new CalibrationExpiryRecord("cam-valid", "v1", ValidUntil: Now.AddDays(90)),
            new CalibrationExpiryRecord("cam-soon", "v2", ValidUntil: Now.AddDays(10)),
            new CalibrationExpiryRecord("cam-expired", "v3", ValidUntil: Now.AddDays(-5)),
            new CalibrationExpiryRecord("cam-future", "v4", ValidFrom: Now.AddDays(3), ValidUntil: Now.AddDays(90)),
            new CalibrationExpiryRecord("cam-open", "v5")
        };
        var report = CalibrationExpiryInspector.Inspect(records, Now, warningDays: 30);

        Assert.Equal(1, report.ValidCount);
        Assert.Equal(1, report.ExpiringSoonCount);
        Assert.Equal(1, report.ExpiredCount);
        Assert.Equal(1, report.NotYetValidCount);
        Assert.Equal(1, report.NoExpiryCount);
        Assert.Equal("cam-expired", report.Items[0].CalibrationId); // 最严重排最前
        Assert.Equal(CalibrationExpiryStatus.Expired, report.Items[0].Status);
    }

    [Fact]
    public void ReportRendersMarkdownTable()
    {
        var report = CalibrationExpiryInspector.Inspect(
            [new CalibrationExpiryRecord("cam", "v1", ValidUntil: Now.AddDays(5))], Now);
        var markdown = CalibrationExpiryInspector.RenderMarkdown(report);
        Assert.Contains("标定到期巡检", markdown);
        Assert.Contains("临近到期", markdown);
        Assert.Contains("5", markdown);
    }
}

/// <summary>光源衰减分析：基线/当前/衰减百分比/斜率/预警分级 + 按光源分组。</summary>
public sealed class IlluminationDecayAnalyzerTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>前一半为稳定基线、后一半为衰减后的稳定值（更贴近真实“基线期→衰减期”采样）。</summary>
    private static IReadOnlyList<IlluminationSample> Series(double initial, double final, int count = 10, string? lamp = null)
    {
        var samples = new List<IlluminationSample>();
        var half = count / 2;
        for (var i = 0; i < count; i += 1)
        {
            var value = i < half ? initial : final;
            samples.Add(new IlluminationSample(Start.AddDays(i), value, LampId: lamp));
        }
        return samples;
    }

    [Fact]
    public void WarnsAtTenPercentDecay()
    {
        var report = IlluminationDecayAnalyzer.Analyze(Series(100, 88), new IlluminationDecayOptions(BaselineSamples: 5));
        Assert.Equal(IlluminationRisk.Warning, report.Risk);
        Assert.True(report.DecayPercent > 10 && report.DecayPercent < 20);
    }

    [Fact]
    public void CriticalAtTwentyPercentDecay()
    {
        var report = IlluminationDecayAnalyzer.Analyze(Series(100, 75), new IlluminationDecayOptions(BaselineSamples: 5));
        Assert.Equal(IlluminationRisk.Critical, report.Risk);
        Assert.True(report.DecayPercent >= 20);
        Assert.True(report.SlopePerDay < 0); // 亮度随时间下降
    }

    [Fact]
    public void StableLampIsNormal()
    {
        var report = IlluminationDecayAnalyzer.Analyze(Series(100, 100));
        Assert.Equal(IlluminationRisk.Normal, report.Risk);
        Assert.Equal(0, report.DecayPercent, 3);
    }

    [Fact]
    public void InsufficientSamplesIsReported()
    {
        var report = IlluminationDecayAnalyzer.Analyze([new IlluminationSample(Start, 100)]);
        Assert.Equal(IlluminationRisk.InsufficientData, report.Risk);
    }

    [Fact]
    public void GroupsByLampAndRendersDashboard()
    {
        var samples = Series(100, 85, lamp: "L1").Concat(Series(100, 100, lamp: "L2")).ToArray();
        var reports = IlluminationDecayAnalyzer.AnalyzeByLamp(samples);
        Assert.Equal(2, reports.Count);
        var markdown = IlluminationDecayAnalyzer.RenderMarkdown(reports);
        Assert.Contains("光源衰减看板", markdown);
        Assert.Contains("L1", markdown);
        Assert.Contains("预警", markdown);
    }
}