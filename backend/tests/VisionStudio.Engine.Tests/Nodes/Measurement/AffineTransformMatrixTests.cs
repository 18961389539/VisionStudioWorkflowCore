using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// coordinate.transformAffine 扩展契约（2026-12-18）：
/// 2×3 / 3×3 齐次矩阵输入（显式行/列主序）、分量分解输出、行列式/条件数/残差、
/// 近奇异告警、逆变换、批量点、有效区域，以及行/列主序与图像/笛卡尔方向防混用。
/// </summary>
public sealed class AffineTransformMatrixTests
{
    private static NodeDefinition Def(string type, string json)
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Run(string parameters, Dictionary<string, VisionValue>? inputs = null)
        => await new AffineTransformNode().ExecuteAsync(Ctx(inputs ?? new()), Def("coordinate.transformAffine", parameters), CancellationToken.None);

    private static async Task<InvalidOperationException> Fail(string parameters, string expectedCode, Dictionary<string, VisionValue>? inputs = null)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(parameters, inputs));
        Assert.StartsWith($"coordinate.transformAffine errorCode={expectedCode}:", error.Message);
        return error;
    }

    private static double[] MatrixValues(NodeExecutorResult result)
    {
        using var document = JsonDocument.Parse(result.Outputs["matrixJson"].Require<string>("matrixJson"));
        Assert.Equal("rowMajor", document.RootElement.GetProperty("order").GetString());
        Assert.Equal(2, document.RootElement.GetProperty("rows").GetInt32());
        Assert.Equal(3, document.RootElement.GetProperty("cols").GetInt32());
        return document.RootElement.GetProperty("values").EnumerateArray().Select(value => value.GetDouble()).ToArray();
    }

    private static void AssertMatrix(double[] expected, double[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var index = 0; index < expected.Length; index++)
            Assert.Equal(expected[index], actual[index], 9);
    }

    [Fact]
    public async Task MatrixMode_2x3_RowAndColumnMajorProduceTheSameTransform()
    {
        var rowMajor = await Run("""{"matrixMode":"matrix","matrixJson":"[2,0,10,0,3,20]","matrixOrder":"rowMajor"}""");
        var columnMajor = await Run("""{"matrixMode":"matrix","matrixJson":"[2,0,0,3,10,20]","matrixOrder":"columnMajor"}""");

        var expected = new[] { 2d, 0d, 10d, 0d, 3d, 20d };
        AssertMatrix(expected, MatrixValues(rowMajor));
        AssertMatrix(expected, MatrixValues(columnMajor));

        var transform = rowMajor.Outputs["transform"].Require<VisionTransform2D>("transform");
        var mapped = transform.Apply(new VisionPoint2D(1, 1));
        Assert.Equal(12d, mapped.X, 9);
        Assert.Equal(23d, mapped.Y, 9);
        Assert.Equal(2d, rowMajor.Outputs["scaleX"].Require<double>("scaleX"), 9);
        Assert.Equal(3d, rowMajor.Outputs["scaleY"].Require<double>("scaleY"), 9);
        Assert.Equal(0d, rowMajor.Outputs["rotationDeg"].Require<double>("rotationDeg"), 9);
        Assert.Equal(10d, rowMajor.Outputs["translateX"].Require<double>("translateX"), 9);
        Assert.Equal(20d, rowMajor.Outputs["translateY"].Require<double>("translateY"), 9);
        Assert.Equal(0d, rowMajor.Outputs["shear"].Require<double>("shear"), 9);
        Assert.Equal(6d, rowMajor.Outputs["determinant"].Require<double>("determinant"), 9);
        Assert.True(rowMajor.Outputs["residual"].Require<double>("residual") < 1e-12);
        Assert.Equal("rowMajor", rowMajor.Outputs["matrixOrder"].Require<string>("matrixOrder"));
        Assert.Equal("columnMajor", columnMajor.Outputs["matrixOrder"].Require<string>("matrixOrder"));
        Assert.False(rowMajor.Outputs["inverted"].Require<bool>("inverted"));
        Assert.Equal("up", rowMajor.Outputs["yAxisDirection"].Require<string>("yAxisDirection"));
    }

    [Fact]
    public async Task MatrixMode_3x3Homogeneous_AcceptsBothOrdersAndDecomposesRotationShear()
    {
        // x' = 0*x + 1*y + 5 ; y' = -1*x + 0*y + 7  (90° rotation + translation) in row-major.
        var rowMajor = await Run("""{"matrixMode":"matrix","matrixJson":"[0,1,5,-1,0,7,0,0,1]","matrixOrder":"rowMajor"}""");
        var columnMajor = await Run("""{"matrixMode":"matrix","matrixJson":"[0,-1,0,1,0,0,5,7,1]","matrixOrder":"columnMajor"}""");

        foreach (var result in new[] { rowMajor, columnMajor })
        {
            AssertMatrix([0d, 1d, 5d, -1d, 0d, 7d], MatrixValues(result));
            Assert.Equal(1d, result.Outputs["scaleX"].Require<double>("scaleX"), 9);
            Assert.Equal(1d, result.Outputs["scaleY"].Require<double>("scaleY"), 9);
            Assert.Equal(-90d, result.Outputs["rotationDeg"].Require<double>("rotationDeg"), 9);
            Assert.True(result.Outputs["residual"].Require<double>("residual") < 1e-12);
        }

        var sheared = await Run("""{"matrixMode":"matrix","matrixJson":"[2,1.5,0,0,3,0]"}""");
        Assert.Equal(2d, sheared.Outputs["scaleX"].Require<double>("scaleX"), 9);
        Assert.Equal(3d, sheared.Outputs["scaleY"].Require<double>("scaleY"), 9);
        Assert.Equal(0.5d, sheared.Outputs["shear"].Require<double>("shear"), 9);
        Assert.Equal(6d, sheared.Outputs["determinant"].Require<double>("determinant"), 9);
        Assert.True(sheared.Outputs["residual"].Require<double>("residual") < 1e-12);
    }

    [Fact]
    public async Task MatrixOrderMismatch_RejectsHomogeneousRowOnlyUnderTheOppositeOrder()
    {
        // 列主序齐次矩阵被误标成 rowMajor：行主序下末行为 [10,20,1]。
        await Fail("""{"matrixMode":"matrix","matrixJson":"[2,0,0,0,3,0,10,20,1]","matrixOrder":"rowMajor"}""", "matrixOrderMismatch");
        // 行主序齐次矩阵被误标成 columnMajor：列主序下末行为 [10,20,1]。
        await Fail("""{"matrixMode":"matrix","matrixJson":"[2,0,10,0,3,20,0,0,1]","matrixOrder":"columnMajor"}""", "matrixOrderMismatch");
        // 末行本身就错的 3×3：不当成主序问题。
        await Fail("""{"matrixMode":"matrix","matrixJson":"[1,0,0,0,1,0,5,6,2]","matrixOrder":"rowMajor"}""", "invalidMatrix");
    }

    [Fact]
    public async Task MatrixInput_RejectsNestedBadShapeNonFiniteAndComponentMixups()
    {
        await Fail("""{"matrixMode":"matrix","matrixJson":"[[2,0,10],[0,3,20]]"}""", "invalidMatrix");
        await Fail("""{"matrixMode":"matrix","matrixJson":"[1,2,3,4,5,6,7,8]"}""", "invalidMatrix");
        await Fail("""{"matrixMode":"matrix","matrixJson":"[1,2,\"3\",4,5,6]"}""", "invalidMatrix");
        await Fail("""{"matrixMode":"matrix"}""", "invalidMatrix");
        await Fail("""{"matrixMode":"matrix","matrixJson":"[1,0,0,0,1,0]","scaleX":2}""", "conflictingInputs");
        await Fail("""{"matrixMode":"components","matrixJson":"[1,0,0,0,1,0]"}""", "conflictingInputs");
        await Fail("""{"matrixMode":"components","matrixOrder":"columnMajor"}""", "invalidParameter");
        await Fail("""{"matrixMode":"matrix","matrixJson":"[1,0,0,0,1,0]"}""", "conflictingInputs",
            new() { ["scaleX"] = VisionValue.Double(2) });
        // 奇异矩阵：行列式检查仍然拒绝。
        await Fail("""{"matrixMode":"matrix","matrixJson":"[1,2,0,2,4,0]"}""", "degenerateTransform");
    }

    [Fact]
    public async Task Invert_SwapsFramesUnitsAndReportsClosureResidual()
    {
        var forward = new VisionTransform2D("ImagePixel", "World", "mm", 2, 0, 10, 0, 4, 20, 0, 0, 1, "px");
        var result = await Run("""{"matrixMode":"matrix","matrixJson":"[2,0,10,0,4,20]","invert":true,"sourceFrame":"ImagePixel","targetFrame":"World","sourceUnit":"px","targetUnit":"mm"}""");
        var inverse = result.Outputs["transform"].Require<VisionTransform2D>("transform");
        Assert.Equal("World", inverse.SourceFrame);
        Assert.Equal("ImagePixel", inverse.TargetFrame);
        Assert.Equal("mm", inverse.SourceUnit);
        Assert.Equal("px", inverse.TargetUnit);
        Assert.Equal("World", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("ImagePixel", result.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.Equal("World -> ImagePixel", result.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Equal("px", result.Outputs["unit"].Require<string>("unit"));
        Assert.True(result.Outputs["inverted"].Require<bool>("inverted"));
        Assert.Equal(0.125d, result.Outputs["determinant"].Require<double>("determinant"), 9);
        Assert.Equal(CoordinateValidation.ConditionNumber(forward), result.Outputs["conditionNumber"].Require<double>("conditionNumber"), 9);
        Assert.True(result.Outputs["residual"].Require<double>("residual") < 1e-12);
        Assert.Equal(0.5d, result.Outputs["scaleX"].Require<double>("scaleX"), 9);
        Assert.Equal(0.25d, result.Outputs["scaleY"].Require<double>("scaleY"), 9);
        Assert.Equal(-5d, result.Outputs["translateX"].Require<double>("translateX"), 9);
        Assert.Equal(-5d, result.Outputs["translateY"].Require<double>("translateY"), 9);

        var roundTrip = inverse.Apply(forward.Apply(new VisionPoint2D(3, 5)));
        Assert.Equal(3d, roundTrip.X, 9);
        Assert.Equal(5d, roundTrip.Y, 9);

        // 分量模式也可求逆：x -> 2x+10 的逆为 (x-10)/2。
        var components = await Run("""{"scaleX":2,"translateX":10,"invert":true}""");
        var mapped = components.Outputs["transform"].Require<VisionTransform2D>("transform").Apply(new VisionPoint2D(12, 0));
        Assert.Equal(1d, mapped.X, 9);
    }

    [Fact]
    public async Task BatchPoints_TransformsInOrderAndReportsCount()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["points"] = VisionValue.PointList([new VisionPoint2D(0, 0), new VisionPoint2D(1, 2), new VisionPoint2D(-1, 0.5)])
        };
        var result = await Run("""{"matrixMode":"matrix","matrixJson":"[2,0,10,0,3,20]"}""", inputs);
        var mapped = result.Outputs["transformedPoints"].Require<IReadOnlyList<VisionPoint2D>>("transformedPoints");
        Assert.Equal(3, mapped.Count);
        Assert.Equal(3L, result.Outputs["pointCount"].Require<long>("pointCount"));
        Assert.Equal(10d, mapped[0].X, 9); Assert.Equal(20d, mapped[0].Y, 9);
        Assert.Equal(12d, mapped[1].X, 9); Assert.Equal(26d, mapped[1].Y, 9);
        Assert.Equal(8d, mapped[2].X, 9); Assert.Equal(21.5d, mapped[2].Y, 9);

        var noPoints = await Run("{}");
        Assert.Equal(0L, noPoints.Outputs["pointCount"].Require<long>("pointCount"));
        Assert.False(noPoints.Outputs.ContainsKey("transformedPoints"));
    }

    [Fact]
    public async Task ValidRegion_ReportsQuadBoundingBoxAreaAndMirroring()
    {
        var region = await Run("""{"matrixMode":"matrix","matrixJson":"[2,0,10,0,2,20]","sourceWidth":4,"sourceHeight":6}""");
        var rectangle = region.Outputs["validRegion"].Require<VisionRectangle2D>("validRegion");
        Assert.Equal(10d, rectangle.X, 9);
        Assert.Equal(20d, rectangle.Y, 9);
        Assert.Equal(8d, rectangle.Width, 9);
        Assert.Equal(12d, rectangle.Height, 9);
        Assert.Equal(96d, region.Outputs["validArea"].Require<double>("validArea"), 9);
        using (var document = JsonDocument.Parse(region.Outputs["validRegionJson"].Require<string>("validRegionJson")))
        {
            Assert.Equal(4, document.RootElement.GetProperty("quad").GetArrayLength());
            Assert.Equal(96d, document.RootElement.GetProperty("area").GetDouble(), 9);
            Assert.False(document.RootElement.GetProperty("mirrored").GetBoolean());
            Assert.Equal("forward", document.RootElement.GetProperty("direction").GetString());
        }

        // 镜像矩阵（det<0）标记 mirrored，面积仍为正。
        var mirrored = await Run("""{"matrixMode":"matrix","matrixJson":"[-1,0,0,0,1,0]","sourceWidth":4,"sourceHeight":6}""");
        Assert.Equal(24d, mirrored.Outputs["validArea"].Require<double>("validArea"), 9);
        using (var document = JsonDocument.Parse(mirrored.Outputs["validRegionJson"].Require<string>("validRegionJson")))
            Assert.True(document.RootElement.GetProperty("mirrored").GetBoolean());

        var absent = await Run("{}");
        Assert.False(absent.Outputs.ContainsKey("validRegion"));
        await Fail("""{"sourceWidth":4}""", "invalidParameter");
    }

    [Fact]
    public async Task NearSingular_WarnsAtThresholdButStillRejectsDegenerate()
    {
        var warned = await Run("""{"matrixMode":"matrix","matrixJson":"[1,0,0,0,0.01,0]","warnConditionNumber":50}""");
        Assert.Equal(101d, warned.Outputs["conditionNumber"].Require<double>("conditionNumber"), 6);
        var diagnosticsJson = warned.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson");
        Assert.Contains("near-singular-matrix", diagnosticsJson);
        Assert.True(warned.Outputs["warningCount"].Require<long>("warningCount") >= 1);

        var quiet = await Run("""{"matrixMode":"matrix","matrixJson":"[1,0,0,0,0.01,0]","warnConditionNumber":0}""");
        Assert.DoesNotContain("near-singular-matrix", quiet.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));

        await Fail("""{"matrixMode":"matrix","matrixJson":"[1,0,0,0,1e-13,0]"}""", "degenerateTransform");
    }

    [Fact]
    public async Task YAxisDirectionDown_FlipsRotationSenseAndRoundTripsThroughDecomposition()
    {
        var cartesian = await Run("""{"rotationDeg":90}""");
        var upPoint = cartesian.Outputs["transform"].Require<VisionTransform2D>("transform").Apply(new VisionPoint2D(1, 0));
        Assert.Equal(0d, upPoint.X, 9);
        Assert.Equal(1d, upPoint.Y, 9);

        var image = await Run("""{"rotationDeg":90,"yAxisDirection":"down"}""");
        var downPoint = image.Outputs["transform"].Require<VisionTransform2D>("transform").Apply(new VisionPoint2D(1, 0));
        Assert.Equal(0d, downPoint.X, 9);
        Assert.Equal(-1d, downPoint.Y, 9);
        Assert.Equal(90d, image.Outputs["rotationDeg"].Require<double>("rotationDeg"), 9);
        Assert.Equal("down", image.Outputs["yAxisDirection"].Require<string>("yAxisDirection"));
        Assert.Contains("clockwise-positive", image.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));

        // 同一图像坐标旋转矩阵在 down 约定下分解应回 90°（而不是 -90°），保证输出与重建口径一致。
        var decomposed = await Run("""{"matrixMode":"matrix","matrixJson":"[0,1,0,-1,0,0]","yAxisDirection":"down"}""");
        Assert.Equal(90d, decomposed.Outputs["rotationDeg"].Require<double>("rotationDeg"), 9);
        Assert.True(decomposed.Outputs["residual"].Require<double>("residual") < 1e-12);
    }

    [Fact]
    public async Task Diagnostics_RecordLayoutAxisConventionsAndSources()
    {
        var result = await Run("""{"matrixMode":"matrix","matrixJson":"[2,1,5,0.5,3,7]"}""");
        var diagnostics = result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson");
        Assert.Contains("\"matrixMode\":\"matrix\"", diagnostics);
        Assert.Contains("\"matrixOrder\":\"rowMajor\"", diagnostics);
        Assert.Contains("\"yAxisDirection\":\"up\"", diagnostics);
        Assert.Contains("\"sourceFrame\":\"Image\"", diagnostics);
        Assert.Contains("\"targetFrame\":\"World\"", diagnostics);
        Assert.Contains("\"sourceUnit\":\"px\"", diagnostics);
        Assert.Contains("\"targetUnit\":\"mm\"", diagnostics);
        Assert.Equal("Image -> World", result.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Equal("Image", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("World", result.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
    }
}
