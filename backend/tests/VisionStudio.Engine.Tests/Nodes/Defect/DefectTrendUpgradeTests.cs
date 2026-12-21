using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.trend 契约升级（2026-12-18）：分组、缺陷率、P/NP/C/U 控制图、
/// 均值/σ/移动极差、报警原因、连升趋势、异常点规则、换线换批、设备/材料/工艺归因。
/// </summary>
public sealed class DefectTrendUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        IReadOnlyList<double> series, string parametersJson = "{}",
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["series"] = VisionValue.NumberList(series)
        };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;

        var node = new NodeDefinition("t", "defect.trend", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new DefectTrendNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    [Fact]
    public async Task EmitsMovingRangeAndAlarms()
    {
        // 稳定期 8 点估限，最后一点冲高 → 超限报警
        var series = new double[] { 1, 2, 1, 2, 1, 2, 1, 2, 1, 50 };
        var result = await Run(series,
            """{"minSamples":5,"sigmaK":3,"baselineSamples":8,"batchId":"B1","deviceId":"D1","productModel":"M1"}""");

        Assert.True(result.Outputs.ContainsKey("movingRange"));
        Assert.True(result.Outputs.ContainsKey("alarmReasons"));
        Assert.True(result.Outputs.ContainsKey("alarmCount"));
        Assert.True(result.Outputs.ContainsKey("groupSummary"));
        Assert.True(result.Outputs.ContainsKey("cl"));
        Assert.True(result.Outputs.ContainsKey("chartType"));
        Assert.True(result.Outputs["outOfControl"].Require<bool>("outOfControl"));
        Assert.True(result.Outputs["alarmCount"].Require<long>("alarmCount") >= 1);

        var group = JsonDocument.Parse(result.Outputs["groupSummary"].Require<string>("groupSummary")).RootElement;
        Assert.Equal("B1", group.GetProperty("batchId").GetString());
        Assert.Equal("D1", group.GetProperty("deviceId").GetString());
        Assert.Equal("M1", group.GetProperty("productModel").GetString());
    }

    [Fact]
    public async Task RisingTrend_IsDetected()
    {
        // 连续递增
        var series = new double[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var result = await Run(series,
            """{"minSamples":5,"risingRunLength":6,"negativePolicy":"allow"}""");

        Assert.True(result.Outputs["risingTrend"].Require<bool>("risingTrend"));
        Assert.True(result.Outputs["risingRun"].Require<long>("risingRun") >= 5);
    }

    [Fact]
    public async Task PChart_UsesSampleSizes()
    {
        var defects = new double[] { 1, 2, 1, 3, 2, 1, 2, 1 };
        var sizes = new double[] { 50, 50, 50, 50, 50, 50, 50, 50 };
        var result = await Run(defects,
            """{"chartType":"p","minSamples":5,"sigmaK":3}""",
            new() { ["sampleSizes"] = VisionValue.NumberList(sizes) });

        Assert.Equal("p", result.Outputs["chartType"].Require<string>("chartType"));
        // p 图限在 [0,1] 附近
        Assert.True(result.Outputs["ucl"].Require<double>("ucl") > result.Outputs["cl"].Require<double>("cl"));
        Assert.True(result.Outputs["lcl"].Require<double>("lcl") >= 0);
    }

    [Fact]
    public async Task CChart_EmitsCountLimits()
    {
        var series = new double[] { 2, 3, 2, 4, 3, 2, 3, 2 };
        var result = await Run(series,
            """{"chartType":"c","minSamples":5}""");

        Assert.Equal("c", result.Outputs["chartType"].Require<string>("chartType"));
        Assert.True(result.Outputs["ucl"].Require<double>("ucl") > result.Outputs["cl"].Require<double>("cl"));
    }

    [Fact]
    public async Task Changeover_AlarmsAreEmitted()
    {
        var series = new double[] { 1, 1, 1, 1, 1, 2, 2, 2 };
        var result = await Run(series,
            """{"minSamples":5,"changeoverJson":"[{\"index\":5,\"type\":\"batch\",\"label\":\"B2\"}]"}""");

        var alarms = JsonDocument.Parse(result.Outputs["alarmReasons"].Require<string>("alarmReasons")).RootElement;
        var hasChangeover = false;
        for (var i = 0; i < alarms.GetArrayLength(); i++)
        {
            if (alarms[i].GetProperty("rule").GetString() == "changeover")
            {
                hasChangeover = true;
                Assert.Equal(5, alarms[i].GetProperty("index").GetInt32());
            }
        }
        Assert.True(hasChangeover, "应包含换批标记报警");
    }

    [Fact]
    public async Task AlarmReasons_IncludeCategory()
    {
        var series = new double[] { 1, 2, 1, 2, 1, 2, 1, 2, 1, 50 };
        var result = await Run(series, """{"minSamples":5,"baselineSamples":8}""");

        var alarms = JsonDocument.Parse(result.Outputs["alarmReasons"].Require<string>("alarmReasons")).RootElement;
        Assert.True(alarms.GetArrayLength() >= 1);
        Assert.True(alarms[0].TryGetProperty("category", out _));
        Assert.True(alarms[0].TryGetProperty("reason", out _));
    }

    [Fact]
    public async Task BackwardCompatible_KeepsMeanSlopeOutofControl()
    {
        var series = new double[] { 1, 2, 1, 2, 1, 2, 1, 2, 1, 2 };
        var result = await Run(series, """{"minSamples":5}""");

        Assert.True(result.Outputs.ContainsKey("mean"));
        Assert.True(result.Outputs.ContainsKey("sigma"));
        Assert.True(result.Outputs.ContainsKey("slope"));
        Assert.True(result.Outputs.ContainsKey("direction"));
        Assert.True(result.Outputs.ContainsKey("outOfControl"));
        Assert.True(result.Outputs.ContainsKey("movingAverage"));
    }

    [Fact]
    public async Task NpChart_CenterLineIsAverageDefectCount_NotScaledBySampleSize()
    {
        // 每批 100 件，不合格品数 3,4,2,5,3,4,2,3，平均 3.25 件。
        // 正确：CL = 平均不合格品数 = 3.25（旧实现误乘样本量 → 325）。
        var counts = new double[] { 3, 4, 2, 5, 3, 4, 2, 3 };
        var result = await Run(counts, """{"chartType":"np","sampleSize":100,"minSamples":5}""");

        Assert.Equal(3.25, result.Outputs["cl"].Require<double>("cl"), 6);
        Assert.Equal(3.25, result.Outputs["mean"].Require<double>("mean"), 6);
        Assert.Equal(0d, result.Outputs["lcl"].Require<double>("lcl"), 6);
        // UCL = 3.25 + 3*sqrt(3.25*(1-0.0325)) ≈ 8.5697
        Assert.Equal(8.5697, result.Outputs["ucl"].Require<double>("ucl"), 2);
    }

    [Fact]
    public async Task PChart_UsesPerBatchSampleSizeForWeightedCenterAndDynamicLimits()
    {
        // 加权中心线 p̄ = Σcount/Σsize = 21/850；末批 n=100 的动态限。
        var counts = new double[] { 3, 4, 2, 5, 3, 4 };
        var sizes = new double[] { 100, 200, 150, 120, 180, 100 };
        var result = await Run(counts, """{"chartType":"p","minSamples":5}""",
            new() { ["sampleSizes"] = VisionValue.NumberList(sizes) });

        Assert.Equal(21d / 850d, result.Outputs["cl"].Require<double>("cl"), 6);
        Assert.Equal(0.071273, result.Outputs["ucl"].Require<double>("ucl"), 4);
        Assert.Equal(0d, result.Outputs["lcl"].Require<double>("lcl"), 6);
        // 逐批样本量：n=200 的限应比 n=100 更窄。
        var uclSeries = (IReadOnlyList<double>)result.Outputs["uclSeries"].Value!;
        Assert.Equal(counts.Length, uclSeries.Count);
        Assert.True(uclSeries[1] < uclSeries[0], $"ucl(n=200)={uclSeries[1]} should be < ucl(n=100)={uclSeries[0]}");
    }

    [Fact]
    public async Task UChart_UsesPerBatchSampleSizeForWeightedCenterAndDynamicLimits()
    {
        // ū = Σcount/Σsize = 30/820；末批 n=150。
        var counts = new double[] { 4, 6, 3, 8, 5, 4 };
        var sizes = new double[] { 100, 150, 120, 200, 100, 150 };
        var result = await Run(counts, """{"chartType":"u","minSamples":5}""",
            new() { ["sampleSizes"] = VisionValue.NumberList(sizes) });

        Assert.Equal(30d / 820d, result.Outputs["cl"].Require<double>("cl"), 6);
        Assert.Equal(0.083438, result.Outputs["ucl"].Require<double>("ucl"), 4);
        var uclSeries = (IReadOnlyList<double>)result.Outputs["uclSeries"].Value!;
        Assert.True(uclSeries[3] < uclSeries[0], "n=200 limit should be tighter than n=100");
    }

    [Fact]
    public async Task CChart_ControlLimitsMatchManualCalculation()
    {
        // c̄ = 21/8 = 2.625；UCL = c̄ + 3√c̄ ≈ 7.4856。
        var counts = new double[] { 2, 3, 2, 4, 3, 2, 3, 2 };
        var result = await Run(counts, """{"chartType":"c","minSamples":5}""");

        Assert.Equal(2.625, result.Outputs["cl"].Require<double>("cl"), 6);
        Assert.Equal(7.4856, result.Outputs["ucl"].Require<double>("ucl"), 3);
        Assert.Equal(0d, result.Outputs["lcl"].Require<double>("lcl"), 6);
    }

    [Fact]
    public async Task EqualSeries_DoesNotTriggerRisingTrend()
    {
        // 完全相等序列不得被判为上升趋势。
        var series = new double[] { 2, 2, 2, 2, 2, 2, 2, 2 };
        var result = await Run(series, """{"minSamples":5,"risingRunLength":6}""");

        Assert.False(result.Outputs["risingTrend"].Require<bool>("risingTrend"));
        Assert.Equal(0L, result.Outputs["risingRun"].Require<long>("risingRun"));
        Assert.Equal("flat", result.Outputs["direction"].Require<string>("direction"));
    }

    [Fact]
    public async Task TrendMode_And_MinTrendChange_DistinguishStrictFromNonDecreasing()
    {
        var withPlateaus = new double[] { 1, 1, 2, 2, 3, 3, 4, 4 };
        var strict = await Run(withPlateaus, """{"minSamples":5,"risingRunLength":6,"trendMode":"strict"}""");
        var nonDecreasing = await Run(withPlateaus, """{"minSamples":5,"risingRunLength":6,"trendMode":"nondecreasing"}""");
        Assert.False(strict.Outputs["risingTrend"].Require<bool>("risingTrend"), "严格递增模式忽略相等点");
        Assert.True(nonDecreasing.Outputs["risingTrend"].Require<bool>("risingTrend"), "非递减模式允许相等点");

        var tiny = new double[] { 1, 1.001, 1.002, 1.003, 1.004, 1.005, 1.006 };
        var withinTolerance = await Run(tiny, """{"minSamples":5,"risingRunLength":6,"minTrendChange":0.01}""");
        var beyondTolerance = await Run(tiny, """{"minSamples":5,"risingRunLength":6,"minTrendChange":0}""");
        Assert.False(withinTolerance.Outputs["risingTrend"].Require<bool>("risingTrend"), "步进 0.001 < 最小变化量 0.01");
        Assert.True(beyondTolerance.Outputs["risingTrend"].Require<bool>("risingTrend"));
    }

    [Fact]
    public async Task SampleSizes_ValidationRejectsInvalidInput()
    {
        var counts = new double[] { 3, 4, 2, 5, 3, 4 };

        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(counts,
            """{"chartType":"p","minSamples":5}""",
            new() { ["sampleSizes"] = VisionValue.NumberList(new double[] { 100, 100, 100 }) }));
        Assert.Contains("must equal series length", mismatch.Message);

        var invalidSize = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(counts,
            """{"chartType":"p","minSamples":5}""",
            new() { ["sampleSizes"] = VisionValue.NumberList(new double[] { 100, 0, 100, 100, 100, 100 }) }));
        Assert.Contains("stage=sample-size-invalid", invalidSize.Message);

        var npNonConstant = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(counts,
            """{"chartType":"np","minSamples":5}""",
            new() { ["sampleSizes"] = VisionValue.NumberList(new double[] { 100, 100, 100, 100, 100, 120 }) }));
        Assert.Contains("constant sample size", npNonConstant.Message);
    }
}
