using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.cluster 契约升级（2026-12-18）：多特征（位置/面积/颜色/纹理/形状）、
/// connected/DBSCAN/hierarchical 三算法、簇边界/簇内数量/簇间距、
/// 聚类前后数量变化、minClusterSize、防误合并门限。
/// </summary>
public sealed class DefectClusterUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        IReadOnlyList<VisionDetection> detections, string parametersJson = "{}",
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections)
        };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;

        var node = new NodeDefinition("t", "defect.cluster", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new DefectClusterNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static VisionDetection Det(int index, double x, double y, double w = 10, double h = 10, double area = 100, int? classId = null)
        => new(index, x, y, w, h, area, 2 * (w + h), 0.5,
            new VisionCircle(x + w / 2, y + h / 2, Math.Max(w, h) / 2),
            new VisionRectangle2D(x, y, w, h), Confidence: 0.8, ClassId: classId);

    [Fact]
    public async Task Connected_MergesNearbyAndReportsCountChange()
    {
        // 两个挨在一起的斑点 → 1 簇；数量 2→1。
        var result = await Run(
            [Det(0, 10, 10), Det(1, 18, 10)],
            """{"linkDistancePx":5}""");

        Assert.Equal(2L, result.Outputs["inputCount"].Require<long>("inputCount"));
        Assert.Equal(1L, result.Outputs["outputCount"].Require<long>("outputCount"));
        Assert.Equal(1L, result.Outputs["mergedCount"].Require<long>("mergedCount"));
        Assert.True(result.Outputs["countChanged"].Require<bool>("countChanged"));
        // 簇内缺陷数量：1 个簇共 2 个成员。
        Assert.Equal(2L, result.Outputs["memberCount"].Require<long>("memberCount"));
        Assert.Equal(2L, result.Outputs["maxMemberCount"].Require<long>("maxMemberCount"));
        Assert.True(result.Outputs.ContainsKey("clusterBoundsJson"));
        Assert.True(result.Outputs.ContainsKey("interClusterDistancesJson"));
    }

    [Fact]
    public async Task FarApart_DefsStaysSeparate()
    {
        var result = await Run(
            [Det(0, 0, 0), Det(1, 100, 100)],
            """{"linkDistancePx":5}""");

        Assert.Equal(2L, result.Outputs["outputCount"].Require<long>("outputCount"));
        Assert.Equal(0L, result.Outputs["mergedCount"].Require<long>("mergedCount"));
        Assert.False(result.Outputs["countChanged"].Require<bool>("countChanged"));
    }

    [Fact]
    public async Task MinClusterSize_SplitsUndersizedBackToSingletons()
    {
        // 2 个点的簇，minClusterSize=3 → 拆回 2 个单例：输出仍是 2，不再并簇。
        var result = await Run(
            [Det(0, 10, 10), Det(1, 18, 10)],
            """{"linkDistancePx":5,"minClusterSize":3}""");

        Assert.Equal(2L, result.Outputs["outputCount"].Require<long>("outputCount"));
        // 拆回单例后输入=输出，数量减少为 0。
        Assert.Equal(0L, result.Outputs["mergedCount"].Require<long>("mergedCount"));
        Assert.False(result.Outputs["countChanged"].Require<bool>("countChanged"));
    }

    [Fact]
    public async Task AreaRatioGuard_PreventsWrongMerge()
    {
        // 相邻但面积差 20 倍：maxAreaRatio=5 拒绝合并。
        var result = await Run(
            [Det(0, 10, 10, w: 10, h: 10, area: 100), Det(1, 18, 10, w: 4, h: 4, area: 2000)],
            """{"linkDistancePx":20,"maxAreaRatio":5}""");

        Assert.Equal(2L, result.Outputs["outputCount"].Require<long>("outputCount"));
    }

    [Fact]
    public async Task RequireSameClass_PreventsCrossTypeMerge()
    {
        var result = await Run(
            [Det(0, 10, 10, classId: 1), Det(1, 18, 10, classId: 2)],
            """{"linkDistancePx":20,"requireSameClass":true}""");

        Assert.Equal(2L, result.Outputs["outputCount"].Require<long>("outputCount"));
    }

    [Fact]
    public async Task Dbscan_EmitsClustersAndNoiseSingletons()
    {
        // 三个点组成一簇，远处一个点是噪声 → 单例。
        var detections = new List<VisionDetection>
        {
            Det(0, 10, 10), Det(1, 18, 10), Det(2, 14, 18), Det(3, 200, 200)
        };
        var result = await Run(detections,
            """{"clusterMode":"dbscan","mergeDistancePx":20,"minPts":2}""");

        Assert.True(result.Outputs["outputCount"].Require<long>("outputCount") >= 2);
        Assert.Equal(4L, result.Outputs["inputCount"].Require<long>("inputCount"));
    }

    [Fact]
    public async Task Hierarchical_MergesClosestFirst()
    {
        var result = await Run(
            [Det(0, 0, 0), Det(1, 10, 0), Det(2, 20, 0), Det(3, 200, 0)],
            """{"clusterMode":"hierarchical","mergeDistancePx":15,"linkage":"single"}""");

        // 前三个应并成一簇（相邻间隙 0），远处单独。
        Assert.Equal(2L, result.Outputs["outputCount"].Require<long>("outputCount"));
    }

    [Fact]
    public async Task ClusterBoundsAndInterDistances_AreEmitted()
    {
        var result = await Run(
            [Det(0, 0, 0), Det(1, 10, 0), Det(2, 100, 0)],
            """{"linkDistancePx":5}""");

        var bounds = JsonDocument.Parse(result.Outputs["clusterBoundsJson"].Require<string>("clusterBoundsJson")).RootElement;
        Assert.Equal(2, bounds.GetArrayLength());
        Assert.True(bounds[0].TryGetProperty("width", out _));

        var distances = JsonDocument.Parse(result.Outputs["interClusterDistancesJson"].Require<string>("interClusterDistancesJson")).RootElement;
        Assert.True(distances.GetProperty("pairCount").GetInt32() >= 1);
        Assert.True(distances.GetProperty("minGap").GetDouble() > 0);

        var members = JsonDocument.Parse(result.Outputs["memberCountsJson"].Require<string>("memberCountsJson")).RootElement;
        Assert.Equal(2, members.GetArrayLength());
        Assert.Equal(2, members[0].GetInt32()); // 第一簇 2 个成员
    }

    [Fact]
    public async Task FeatureGuard_ShapeTolerance_SplitsElongatedFromRound()
    {
        // 长条 vs 圆点：shapeTolerance 拒绝合并。
        var result = await Run(
            [
                Det(0, 10, 10, w: 40, h: 5, area: 200),
                Det(1, 18, 10, w: 8, h: 8, area: 64)
            ],
            """{"linkDistancePx":20,"shapeTolerance":0.2}""");

        Assert.Equal(2L, result.Outputs["outputCount"].Require<long>("outputCount"));
    }

    [Fact]
    public async Task BackwardCompatible_DefaultConnectedKeepsHistoricalBehaviour()
    {
        // 默认参数：紧邻两框合并，远离不合并——与旧口径一致。
        var near = await Run([Det(0, 10, 10), Det(1, 18, 10)]);
        Assert.Equal(1L, near.Outputs["outputCount"].Require<long>("outputCount"));

        var far = await Run([Det(0, 0, 0), Det(1, 50, 50)]);
        Assert.Equal(2L, far.Outputs["outputCount"].Require<long>("outputCount"));
    }
}
