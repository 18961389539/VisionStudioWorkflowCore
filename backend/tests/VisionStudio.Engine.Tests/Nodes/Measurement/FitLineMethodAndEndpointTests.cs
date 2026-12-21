using System.Text.Json;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.fitLine 改进回归：普通最小二乘（含水平/垂直线稳定）、离群比例、近重合点检查、
/// 线段端点输出与既有不确定度输出并存。
/// </summary>
public sealed class FitLineMethodAndEndpointTests
{
    [Fact]
    public async Task OlsFitsHorizontalVerticalAndDiagonalLinesStably()
    {
        var horizontal = await Run([new(0, 5), new(10, 5.1), new(20, 4.9), new(30, 5)],
            """{"fitMethod":"ols"}""");
        Assert.True(horizontal.Outputs["found"].Require<bool>("found"));
        Assert.Equal("ols", horizontal.Outputs["fitMethod"].Require<string>("fitMethod"));
        var horizontalAngle = horizontal.Outputs["angleMod180"].Require<double>("angleMod180");
        Assert.True(Math.Min(horizontalAngle, 180 - horizontalAngle) <= 0.2, $"horizontal angle={horizontalAngle}");
        Assert.True(horizontal.Outputs["rmsError"].Require<double>("rmsError") < 0.1);

        var vertical = await Run([new(5, 0), new(5.1, 10), new(4.9, 20), new(5, 30)],
            """{"fitMethod":"ols"}""");
        Assert.InRange(vertical.Outputs["angleMod180"].Require<double>("angleMod180"), 89.8, 90.2);
        Assert.InRange(vertical.Outputs["supportSpan"].Require<double>("supportSpan"), 29.9, 30.1);

        var diagonal = await Run([new(0, 0), new(10, 10), new(20, 20), new(30, 30)],
            """{"fitMethod":"ols"}""");
        Assert.InRange(diagonal.Outputs["angleMod180"].Require<double>("angleMod180"), 44.9, 45.1);

        var alias = await Run([new(0, 0), new(10, 0), new(20, 0)],
            """{"fitMethod":"ordinary"}""");
        Assert.Equal("ols", alias.Outputs["fitMethod"].Require<string>("fitMethod"));
    }

    [Fact]
    public async Task OutlierRatioAndSegmentEndpointsAreExplicit()
    {
        var points = new List<VisionPoint2D>();
        for (var i = 0; i <= 8; i++) points.Add(new VisionPoint2D(i * 10, i * 2));
        points.Add(new VisionPoint2D(40, 200));
        points.Add(new VisionPoint2D(90, -150));
        var result = await Run(points.ToArray(),
            """{"fitMethod":"ransac","seedInlierThreshold":1,"randomSeed":7}""");

        var outlierCount = result.Outputs["outlierCount"].Require<long>("outlierCount");
        var fitPointCount = result.Outputs["fitPointCount"].Require<long>("fitPointCount");
        Assert.Equal(outlierCount / (double)fitPointCount,
            result.Outputs["outlierRatio"].Require<double>("outlierRatio"), 9);
        Assert.True(result.Outputs["outlierRatio"].Require<double>("outlierRatio") > 0);

        var start = result.Outputs["startPoint"].Require<VisionPoint2D>("startPoint");
        var end = result.Outputs["endPoint"].Require<VisionPoint2D>("endPoint");
        var distance = Math.Sqrt((end.X - start.X) * (end.X - start.X) + (end.Y - start.Y) * (end.Y - start.Y));
        Assert.Equal(result.Outputs["length"].Require<double>("length"), distance, 9);
        Assert.Equal("inlier-projection-extent", result.Outputs["endpointSource"].Require<string>("endpointSource"));
        Assert.InRange(distance, 79, 82);
    }

    [Fact]
    public async Task NearCoincidentPointsAreDetectedAndToleranceZeroDisablesPairCount()
    {
        var points = new[] { new VisionPoint2D(0, 0), new(0.0005, 0), new(10, 0), new(20, 0), new(30, 0) };

        var flagged = await Run(points, """{"fitMethod":"tls","nearCoincidentTolerance":0.001}""");
        Assert.True(flagged.Outputs["nearCoincident"].Require<bool>("nearCoincident"));
        Assert.Equal(1L, flagged.Outputs["nearCoincidentPairCount"].Require<long>("nearCoincidentPairCount"));
        Assert.Equal(2L, flagged.Outputs["nearCoincidentPointCount"].Require<long>("nearCoincidentPointCount"));
        Assert.InRange(flagged.Outputs["minPointSeparation"].Require<double>("minPointSeparation"), 0.00049, 0.00051);

        var disabled = await Run(points, """{"fitMethod":"tls","nearCoincidentTolerance":0}""");
        Assert.False(disabled.Outputs["nearCoincident"].Require<bool>("nearCoincident"));
        Assert.Equal(0L, disabled.Outputs["nearCoincidentPairCount"].Require<long>("nearCoincidentPairCount"));
        Assert.InRange(disabled.Outputs["minPointSeparation"].Require<double>("minPointSeparation"), 0.00049, 0.00051);

        var distinct = await Run([new(0, 0), new(10, 0), new(20, 0)], "{}");
        Assert.False(distinct.Outputs["nearCoincident"].Require<bool>("nearCoincident"));
        Assert.InRange(distinct.Outputs["minPointSeparation"].Require<double>("minPointSeparation"), 9.99, 10.01);
    }

    [Fact]
    public async Task UncertaintyOutputsRemainAvailableAlongsideEndpointOutputs()
    {
        var points = Enumerable.Range(0, 10).Select(i => new VisionPoint2D(i * 10, 0.1 * Math.Sin(i))).ToArray();
        var result = await Run(points, """{"fitMethod":"huber","seedInlierThreshold":1}""");
        Assert.True(result.Outputs["angleStdDev"].Require<double>("angleStdDev") >= 0);
        Assert.True(result.Outputs["lineOffsetStdDev"].Require<double>("lineOffsetStdDev") >= 0);
        Assert.True(result.Outputs["positionStdDev"].Require<double>("positionStdDev") >= 0);
        Assert.True(result.Outputs.ContainsKey("endpointSource"));
        Assert.True(result.Outputs.ContainsKey("outlierRatio"));
    }

    private static async Task<NodeExecutorResult> Run(IReadOnlyList<VisionPoint2D> points, string json)
    {
        var inputs = new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(points) };
        var node = new NodeDefinition("n1", "measure.fitLine", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await new FitLineNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }
}
