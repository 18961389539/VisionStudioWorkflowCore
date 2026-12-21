using System.Text.Json;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.circleSpacing 增强回归：圆心距/边缘距/节距、多圆批量、最近邻与指定索引、
/// 方向角、阵列节距统计、最大最小间距、排序策略与圆数量不足明确错误。
/// </summary>
public sealed class CircleSpacingImprovementTests
{
    private static NodeDefinition Def(string json = "{}") => new("test", "measure.circleSpacing", null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs, string json = "{}")
        => await new CircleSpacingNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);

    private static Dictionary<string, VisionValue> FromJson(string circlesJson)
        => new() { ["circlesJson"] = VisionValue.String(circlesJson) };

    [Fact]
    public async Task PairCompatibility_ExposesEdgeDistancePitchAndDirection()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["circleA"] = VisionValue.Circle(new VisionCircle(0, 0, 2)),
            ["circleB"] = VisionValue.Circle(new VisionCircle(6, 8, 3))
        };
        var result = await Run(inputs);
        Assert.Equal(10, result.Outputs["centerDistance"].Require<double>("centerDistance"), 9);
        Assert.Equal(5, result.Outputs["edgeDistance"].Require<double>("edgeDistance"), 9);
        Assert.Equal(10, result.Outputs["centerPitch"].Require<double>("centerPitch"), 9);
        Assert.Equal(5, result.Outputs["edgePitch"].Require<double>("edgePitch"), 9);
        Assert.Equal(5, result.Outputs["gap"].Require<double>("gap"), 9);
        Assert.True(result.Outputs["gapValid"].Require<bool>("gapValid"));
        Assert.Equal("separate", result.Outputs["relation"].Require<string>("relation"));
        Assert.Equal(53.130102354, result.Outputs["directionAngleDeg"].Require<double>("directionAngleDeg"), 6);
        Assert.Equal(53.130102354, result.Outputs["directionDeg360"].Require<double>("directionDeg360"), 6);
        Assert.Equal(0.6, result.Outputs["directionUnitX"].Require<double>("directionUnitX"), 9);
        Assert.Equal(0.8, result.Outputs["directionUnitY"].Require<double>("directionUnitY"), 9);
        Assert.True(result.Outputs["directionDefined"].Require<bool>("directionDefined"));
        Assert.Equal("pair", result.Outputs["spacingMode"].Require<string>("spacingMode"));
        Assert.Equal(2, result.Outputs["circleCount"].Require<long>("circleCount"));
        Assert.Equal(1, result.Outputs["pairCount"].Require<long>("pairCount"));
        Assert.Equal(0, result.Outputs["indexA"].Require<long>("indexA"));
        Assert.Equal(1, result.Outputs["indexB"].Require<long>("indexB"));

        var one = new Dictionary<string, VisionValue> { ["circleA"] = VisionValue.Circle(new VisionCircle(0, 0, 2)) };
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(one));
        Assert.Contains("at least 2 circles", missing.Message);
        var negative = new Dictionary<string, VisionValue>
        {
            ["circleA"] = VisionValue.Circle(new VisionCircle(0, 0, -1)),
            ["circleB"] = VisionValue.Circle(new VisionCircle(1, 0, 1))
        };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(negative));
    }

    [Fact]
    public async Task MultiCircleBatch_ComputesAllPairsMinMaxNearestAndNearestNeighbors()
    {
        var input = FromJson("""[{"x":0,"y":0,"r":5},{"x":30,"y":0,"r":5},{"x":55,"y":0,"r":5},{"x":100,"y":0,"r":5}]""");
        var result = await Run(input);

        Assert.Equal(4, result.Outputs["circleCount"].Require<long>("circleCount"));
        Assert.Equal(6, result.Outputs["pairCount"].Require<long>("pairCount"));
        Assert.Equal("nearest", result.Outputs["spacingMode"].Require<string>("spacingMode"));
        Assert.Equal(1, result.Outputs["indexA"].Require<long>("indexA"));
        Assert.Equal(2, result.Outputs["indexB"].Require<long>("indexB"));
        Assert.Equal(1, result.Outputs["inputIndexA"].Require<long>("inputIndexA"));
        Assert.Equal(2, result.Outputs["inputIndexB"].Require<long>("inputIndexB"));
        Assert.Equal(25, result.Outputs["centerDistance"].Require<double>("centerDistance"), 9);
        Assert.Equal(15, result.Outputs["edgeDistance"].Require<double>("edgeDistance"), 9);
        Assert.Equal(15, result.Outputs["gap"].Require<double>("gap"), 9);
        Assert.Equal(0, result.Outputs["directionAngleDeg"].Require<double>("directionAngleDeg"), 9);
        Assert.Equal("nearest-center-distance", result.Outputs["selectionRule"].Require<string>("selectionRule"));

        Assert.Equal(25, result.Outputs["minPairCenterDistance"].Require<double>("minPairCenterDistance"), 9);
        Assert.Equal(100, result.Outputs["maxPairCenterDistance"].Require<double>("maxPairCenterDistance"), 9);
        Assert.Equal(25, result.Outputs["minSpacing"].Require<double>("minSpacing"), 9);
        Assert.Equal(100, result.Outputs["maxSpacing"].Require<double>("maxSpacing"), 9);
        Assert.Equal(15, result.Outputs["minPairEdgeDistance"].Require<double>("minPairEdgeDistance"), 9);
        Assert.Equal(90, result.Outputs["maxPairEdgeDistance"].Require<double>("maxPairEdgeDistance"), 9);
        Assert.Equal(6, result.Outputs["validGapPairCount"].Require<long>("validGapPairCount"));
        Assert.Equal(15, result.Outputs["minPairGap"].Require<double>("minPairGap"), 9);
        Assert.Equal(90, result.Outputs["maxPairGap"].Require<double>("maxPairGap"), 9);

        using (var pairs = JsonDocument.Parse(result.Outputs["pairsJson"].Require<string>("pairsJson")))
        {
            var rows = pairs.RootElement.EnumerateArray().ToArray();
            Assert.Equal(6, rows.Length);
            Assert.Equal(new[] { "indexA", "indexB", "inputIndexA", "inputIndexB", "centerDistance", "edgeDistance", "gap", "gapValid", "relation", "directionAngleDeg", "directionDeg360" },
                rows[0].EnumerateObject().Select(property => property.Name).ToArray());
        }
        using (var neighbors = JsonDocument.Parse(result.Outputs["nearestNeighborsJson"].Require<string>("nearestNeighborsJson")))
        {
            var rows = neighbors.RootElement.EnumerateArray().ToArray();
            Assert.Equal(4, rows.Length);
            Assert.Equal(1, rows[0].GetProperty("nearestIndex").GetInt32());
            Assert.Equal(30, rows[0].GetProperty("centerDistance").GetDouble(), 6);
            Assert.Equal(2, rows[1].GetProperty("nearestIndex").GetInt32());
            Assert.Equal(1, rows[2].GetProperty("nearestIndex").GetInt32());
            Assert.Equal(2, rows[3].GetProperty("nearestIndex").GetInt32());
        }
        using (var sorted = JsonDocument.Parse(result.Outputs["sortedIndicesJson"].Require<string>("sortedIndicesJson")))
            Assert.Equal(new[] { 0, 1, 2, 3 }, sorted.RootElement.EnumerateArray().Select(item => item.GetInt32()).ToArray());

        // 指定索引：0 -> 3，方向 +X，距离 100。
        var indexed = await Run(input, """{"spacingMode":"index","indexA":0,"indexB":3}""");
        Assert.Equal("index", indexed.Outputs["spacingMode"].Require<string>("spacingMode"));
        Assert.Equal("specified-index", indexed.Outputs["selectionRule"].Require<string>("selectionRule"));
        Assert.Equal(0, indexed.Outputs["inputIndexA"].Require<long>("inputIndexA"));
        Assert.Equal(3, indexed.Outputs["inputIndexB"].Require<long>("inputIndexB"));
        Assert.Equal(100, indexed.Outputs["centerDistance"].Require<double>("centerDistance"), 9);

        var outOfRange = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(input, """{"spacingMode":"index","indexA":0,"indexB":9}"""));
        Assert.Contains("out of range", outOfRange.Message);
        var duplicate = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(input, """{"spacingMode":"index","indexA":1,"indexB":1}"""));
        Assert.Contains("distinct", duplicate.Message);
        var adjacentOut = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(input, """{"spacingMode":"adjacent","indexA":3}"""));
        Assert.Contains("adjacent mode", adjacentOut.Message);
    }

    [Fact]
    public async Task ArrayPitchStatistics_SortStrategiesAndAngledDirection()
    {
        var input = FromJson("""[{"x":60,"y":0,"r":5},{"x":0,"y":0,"r":5},{"x":30,"y":0,"r":5},{"x":90,"y":0,"r":5}]""");
        var result = await Run(input, """{"sortBy":"x","spacingMode":"adjacent","indexA":0}""");
        Assert.Equal("adjacent", result.Outputs["spacingMode"].Require<string>("spacingMode"));
        Assert.Equal("x", result.Outputs["sortBy"].Require<string>("sortBy"));
        using (var sorted = JsonDocument.Parse(result.Outputs["sortedIndicesJson"].Require<string>("sortedIndicesJson")))
            Assert.Equal(new[] { 1, 2, 0, 3 }, sorted.RootElement.EnumerateArray().Select(item => item.GetInt32()).ToArray());
        Assert.Equal(3, result.Outputs["arrayPitchCount"].Require<long>("arrayPitchCount"));
        Assert.Equal(30, result.Outputs["arrayPitchMean"].Require<double>("arrayPitchMean"), 9);
        Assert.Equal(30, result.Outputs["arrayPitchMin"].Require<double>("arrayPitchMin"), 9);
        Assert.Equal(30, result.Outputs["arrayPitchMax"].Require<double>("arrayPitchMax"), 9);
        Assert.Equal(0, result.Outputs["arrayPitchStdDev"].Require<double>("arrayPitchStdDev"), 9);
        Assert.Equal(0, result.Outputs["arrayPitchRange"].Require<double>("arrayPitchRange"), 9);
        Assert.Equal(20, result.Outputs["arrayEdgePitchMean"].Require<double>("arrayEdgePitchMean"), 9);
        Assert.Equal(20, result.Outputs["arrayEdgePitchMin"].Require<double>("arrayEdgePitchMin"), 9);
        Assert.Equal(20, result.Outputs["arrayEdgePitchMax"].Require<double>("arrayEdgePitchMax"), 9);
        Assert.Equal(0, result.Outputs["arrayEdgePitchStdDev"].Require<double>("arrayEdgePitchStdDev"), 9);
        Assert.Equal(0, result.Outputs["arrayPitchCoefficientOfVariation"].Require<double>("arrayPitchCoefficientOfVariation"), 9);
        Assert.True(result.Outputs["arrayDirectionDefined"].Require<bool>("arrayDirectionDefined"));
        Assert.Equal(0, result.Outputs["arrayDirectionDeg"].Require<double>("arrayDirectionDeg"), 6);
        Assert.Equal(1, result.Outputs["arrayDirectionCoherence"].Require<double>("arrayDirectionCoherence"), 9);

        var descending = await Run(input, """{"sortBy":"x","sortDescending":true}""");
        using (var sorted = JsonDocument.Parse(descending.Outputs["sortedIndicesJson"].Require<string>("sortedIndicesJson")))
            Assert.Equal(new[] { 3, 0, 2, 1 }, sorted.RootElement.EnumerateArray().Select(item => item.GetInt32()).ToArray());
        Assert.Equal(180, descending.Outputs["arrayDirectionDeg"].Require<double>("arrayDirectionDeg"), 6);

        // 非均匀间距：20、30、55，验证均值/极值/标准差/变异系数与边缘节距。
        var uneven = FromJson("""[{"x":0,"y":0,"r":2.5},{"x":20,"y":0,"r":2.5},{"x":50,"y":0,"r":2.5},{"x":105,"y":0,"r":2.5}]""");
        var stats = await Run(uneven, """{"sortBy":"x","spacingMode":"adjacent","indexA":1}""");
        var expectedStd = Math.Sqrt((15 * 15 + 5 * 5 + 20 * 20) / 3d);
        Assert.Equal(35, stats.Outputs["arrayPitchMean"].Require<double>("arrayPitchMean"), 9);
        Assert.Equal(20, stats.Outputs["arrayPitchMin"].Require<double>("arrayPitchMin"), 9);
        Assert.Equal(55, stats.Outputs["arrayPitchMax"].Require<double>("arrayPitchMax"), 9);
        Assert.Equal(expectedStd, stats.Outputs["arrayPitchStdDev"].Require<double>("arrayPitchStdDev"), 9);
        Assert.Equal(35, stats.Outputs["arrayPitchRange"].Require<double>("arrayPitchRange"), 9);
        Assert.Equal(expectedStd / 35, stats.Outputs["arrayPitchCoefficientOfVariation"].Require<double>("arrayPitchCoefficientOfVariation"), 9);
        Assert.Equal(30, stats.Outputs["arrayEdgePitchMean"].Require<double>("arrayEdgePitchMean"), 9);
        Assert.Equal(15, stats.Outputs["arrayEdgePitchMin"].Require<double>("arrayEdgePitchMin"), 9);
        Assert.Equal(50, stats.Outputs["arrayEdgePitchMax"].Require<double>("arrayEdgePitchMax"), 9);
        Assert.Equal(30, stats.Outputs["centerDistance"].Require<double>("centerDistance"), 9);

        // 30° 倾斜阵列：sortBy=axis 沿 30° 排序，节距与方向角保持 30°。
        var angled = FromJson("""[{"x":51.961524,"y":30,"r":3},{"x":0,"y":0,"r":3},{"x":17.320508,"y":10,"r":3},{"x":34.641016,"y":20,"r":3}]""");
        var rotated = await Run(angled, """{"sortBy":"axis","arrayDirectionDeg":30,"spacingMode":"adjacent","indexA":0}""");
        Assert.Equal(20, rotated.Outputs["arrayPitchMean"].Require<double>("arrayPitchMean"), 2);
        Assert.Equal(30, rotated.Outputs["arrayDirectionDeg"].Require<double>("arrayDirectionDeg"), 1);
        Assert.InRange(rotated.Outputs["directionAngleDeg"].Require<double>("directionAngleDeg"), 29.9, 30.1);
        Assert.True(rotated.Outputs["arrayDirectionCoherence"].Require<double>("arrayDirectionCoherence") > 0.9999);
        Assert.Equal(14, rotated.Outputs["edgeDistance"].Require<double>("edgeDistance"), 2);

        // radius 排序策略。
        var byRadius = FromJson("""[{"x":0,"y":0,"r":5},{"x":10,"y":0,"r":8},{"x":5,"y":0,"r":2}]""");
        var radiusSorted = await Run(byRadius, """{"sortBy":"radius","spacingMode":"nearest"}""");
        using (var sorted = JsonDocument.Parse(radiusSorted.Outputs["sortedIndicesJson"].Require<string>("sortedIndicesJson")))
            Assert.Equal(new[] { 2, 0, 1 }, sorted.RootElement.EnumerateArray().Select(item => item.GetInt32()).ToArray());
    }

    [Fact]
    public async Task InvalidCircleInputs_ProduceExplicitErrors()
    {
        var empty = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(new Dictionary<string, VisionValue>()));
        Assert.Contains("at least 2 circles", empty.Message);

        var none = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(FromJson("[]")));
        Assert.Contains("at least 2 circles", none.Message);
        var single = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(FromJson("""[{"x":0,"y":0,"r":1}]""")));
        Assert.Contains("at least 2 circles", single.Message);
        var badJson = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(FromJson("not-json")));
        Assert.Contains("valid JSON", badJson.Message);
        var notArray = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(FromJson("""{"x":0}""")));
        Assert.Contains("JSON array", notArray.Message);
        var negative = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(FromJson("""[[0,0,1],[5,0,-2]]""")));
        Assert.Contains("radii", negative.Message);
        var missingRadius = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(FromJson("""[{"x":0,"y":0},{"x":5,"y":0,"r":1}]""")));
        Assert.Contains("r/radius", missingRadius.Message);
        var badMode = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(FromJson("""[[0,0,1],[5,0,1]]"""), """{"spacingMode":"bogus"}"""));
        Assert.Contains("spacingMode", badMode.Message);
        var badSort = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(FromJson("""[[0,0,1],[5,0,1]]"""), """{"sortBy":"bogus"}"""));
        Assert.Contains("sortBy", badSort.Message);
    }
}
