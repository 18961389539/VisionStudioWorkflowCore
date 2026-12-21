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
}
