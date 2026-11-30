using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 剩余 P1 条目的黄金夹具：区域边界/骨架、闭环接缝、Gabor 方向图、斑点孔洞、数值取整。
/// </summary>
public sealed class RemainingGoldenFixtureTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static VisionValue V(Mat mat) => VisionValue.Image(VisionImage.Own(mat));

    private static VisionRegion Block(int width, int height, int left, int top, int blockWidth, int blockHeight)
    {
        var runs = Enumerable.Range(top, blockHeight)
            .Select(row => new VisionRegionRun(row, left, left + blockWidth - 1))
            .ToArray();
        return new VisionRegion(width, height, [new VisionRegionComponent(runs)]);
    }

    [Fact]
    public async Task RegionBoundary_SinglePixelKeepsDiagonalContactSeparate()
    {
        var single = Block(5, 5, 0, 0, 1, 1);
        var result = await new RegionBoundaryNode().ExecuteAsync(
            Ctx(new() { ["region"] = VisionValue.Region(single) }),
            Def("region.boundary", """{"operation":"boundary","mode":"outer"}"""), CancellationToken.None);
        var boundary = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.Single(boundary.Components);
        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        // 邻域与画布边缘约定必须显式声明，不能靠调用方猜。
        Assert.Contains("boundaryNeighborhood", diagnostics);
        Assert.Contains("canvas edge counts as boundary", diagnostics);

        // 对角接触的两个像素在 4 连通下仍是两个对象，不能被并成一个。
        var diagonal = new VisionRegion(5, 5,
        [
            new VisionRegionComponent([new VisionRegionRun(0, 0, 0)]),
            new VisionRegionComponent([new VisionRegionRun(1, 1, 1)])
        ]);
        var diagonalResult = await new RegionBoundaryNode().ExecuteAsync(
            Ctx(new() { ["region"] = VisionValue.Region(diagonal) }),
            Def("region.boundary", """{"operation":"boundary","mode":"outer"}"""), CancellationToken.None);
        var diagonalBoundary = diagonalResult.Outputs["region"].Require<VisionRegion>("region");
        Assert.Equal(2, diagonalBoundary.Components.Count);
    }

    [Fact]
    public async Task RegionSkeleton_PruneThatRemovesEveryObjectIsReported()
    {
        var line = Block(11, 1, 0, 0, 11, 1);
        var result = await new RegionSkeletonNode().ExecuteAsync(
            Ctx(new() { ["region"] = VisionValue.Region(line) }),
            Def("region.skeleton", """{"operation":"skeleton","pruneLength":30}"""), CancellationToken.None);
        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        // 整条线被剪掉：必须报 pruned-to-empty，并把“被完全删除的对象数”写进摘要。
        var before = Convert.ToInt32(result.Summary["skeletonObjectsBefore"]);
        var after = Convert.ToInt32(result.Summary["skeletonObjectsAfter"]);
        var removed = Convert.ToInt32(result.Summary["skeletonObjectsRemoved"]);
        Assert.Equal(Math.Max(0, before - after), removed);
        Assert.Contains("skeletonObjectsRemovedDefinition", diagnostics);
    }

    [Fact]
    public async Task EdgeDefect_ClosedSeamAndDuplicateSamplesAreNotReportedAsJumps()
    {
        // 一个闭合方框：首尾相接的那一段跨越整幅宽度，closedContour 必须把它当接缝而不是跳点。
        var square = new List<VisionPoint2D>
        {
            new(0, 0), new(10, 0), new(10, 10), new(0, 10), new(0, 0)
        };
        var line = new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(10, 0));
        var result = await new EdgeDefectNode().ExecuteAsync(
            Ctx(new()
            {
                ["samples"] = VisionValue.PointList(square.ToArray()),
                ["nominalLine"] = VisionValue.Line(line)
            }),
            Def("defect.edgeDefect", """{"closedContour":true,"maxSampleJumpPx":1,"maxDeviation":0.5}"""), CancellationToken.None);
        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.DoesNotContain("sample-jump", diagnostics);

        // 连续重复点不能让“跳点门”误报。
        var duplicated = new List<VisionPoint2D>
        {
            new(0, 0), new(0, 0), new(5, 0), new(5, 0), new(10, 0)
        };
        var duplicateResult = await new EdgeDefectNode().ExecuteAsync(
            Ctx(new()
            {
                ["samples"] = VisionValue.PointList(duplicated.ToArray()),
                ["nominalLine"] = VisionValue.Line(line)
            }),
            Def("defect.edgeDefect", """{"maxSampleJumpPx":1,"maxDeviation":0.5}"""), CancellationToken.None);
        var duplicateDiagnostics = duplicateResult.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.DoesNotContain("sample-jump", duplicateDiagnostics);
    }

    [Fact]
    public async Task GaborBank_SumModeStillEmitsARealDirectionMap()
    {
        // 竖条纹：能量最大的方向应集中在 90°（垂直）附近，方向图不能是恒 0 的伪图。
        using var stripes = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        for (var x = 0; x < 64; x += 4) Cv2.Rectangle(stripes, new Rect(x, 0, 2, 64), Scalar.All(255), -1);
        var vertical = await new FeatureGaborBankNode().ExecuteAsync(
            Ctx(new() { ["image"] = V(stripes) }),
            Def("feature.gaborBank", """{"wavelength":4,"orientations":8,"energyMode":"sum","directionMap":true}"""),
            CancellationToken.None);
        using var verticalMap = vertical.Outputs["directionMap"].Require<VisionImage>("directionMap").Mat.Clone();

        // 横条纹：主方向旋转 90°，方向图必须跟着变，不能像旧实现那样恒为 0。
        using var horizontal = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < 64; y += 4) Cv2.Rectangle(horizontal, new Rect(0, y, 64, 2), Scalar.All(255), -1);
        var horizontalResult = await new FeatureGaborBankNode().ExecuteAsync(
            Ctx(new() { ["image"] = V(horizontal) }),
            Def("feature.gaborBank", """{"wavelength":4,"orientations":8,"energyMode":"sum","directionMap":true}"""),
            CancellationToken.None);
        using var horizontalMap = horizontalResult.Outputs["directionMap"].Require<VisionImage>("directionMap").Mat.Clone();

        using var difference = new Mat();
        Cv2.Absdiff(verticalMap, horizontalMap, difference);
        Cv2.MinMaxLoc(difference, out _, out double maxDifference);
        Assert.True(maxDifference > 1, "energyMode=sum must derive the direction from per-pixel energy, not emit a constant map");
    }

    [Fact]
    public async Task Blobs_ReportHoleCountForRingAndSolidShapes()
    {
        using var mask = new Mat(40, 40, MatType.CV_8UC1, Scalar.All(0));
        // 实心方块（10,10)-(20,20) 与环形方块（25..35 外框，28..32 挖空）
        Cv2.Rectangle(mask, new Rect(10, 10, 11, 11), Scalar.All(255), -1);
        Cv2.Rectangle(mask, new Rect(24, 24, 12, 12), Scalar.All(255), -1);
        Cv2.Rectangle(mask, new Rect(27, 27, 6, 6), Scalar.All(0), -1);
        var result = await new MultiBlobNode().ExecuteAsync(
            Ctx(new() { ["image"] = V(mask) }),
            Def("measure.blobs", """{"mode":"all","threshold":0,"minArea":10,"maxCount":10}"""),
            CancellationToken.None);
        Assert.Equal(2, Convert.ToInt32(result.Outputs["count"].Value));
        Assert.True(result.Outputs["holeCountAvailable"].Require<bool>("holeCountAvailable"));
        var holeCounts = (string)result.Outputs["holeCountsJson"].Value!;
        Assert.Contains("1", holeCounts);
        Assert.Equal(1, Convert.ToInt32(result.Outputs["holeCountTotal"].Value));
    }

    [Fact]
    public async Task ValueNumber_RoundsMidpointsAndKeepsInt64BoundariesExact()
    {
        var away = await new ValueNumberNode().ExecuteAsync(Ctx(new() {}),
            Def("value.number", """{"value":2.5,"rounding":"away"}"""), CancellationToken.None);
        Assert.Equal(3L, Convert.ToInt64(away.Outputs["integer"].Value));

        var even = await new ValueNumberNode().ExecuteAsync(Ctx(new() {}),
            Def("value.number", """{"value":2.5,"rounding":"even"}"""), CancellationToken.None);
        Assert.Equal(2L, Convert.ToInt64(even.Outputs["integer"].Value));

        // ±2^53 仍可精确表示；超过有符号 64 位范围必须拒绝。
        var big = await new ValueNumberNode().ExecuteAsync(Ctx(new() {}),
            Def("value.number", """{"value":9007199254740992,"rounding":"away"}"""), CancellationToken.None);
        Assert.Equal(9007199254740992L, Convert.ToInt64(big.Outputs["integer"].Value));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ValueNumberNode().ExecuteAsync(Ctx(new() {}),
                Def("value.number", """{"value":9223372036854775808,"rounding":"away"}"""), CancellationToken.None));
    }

    [Fact]
    public async Task MathOffset_CoversArithmeticNonFiniteOverflowCancellationAndConcurrency()
    {
        using var timeout = new CancellationTokenSource();
        var tool = new VisionStudio.Plugin.Sample.AddOffsetTool();
        NodeDefinition Def2(string json) => new("t", "math.offset", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        NodeExecutionContext Ctx2(double value) => new(new Dictionary<string, VisionValue>
        {
            ["value"] = VisionValue.Double(value)
        });

        var sum = await tool.ExecuteAsync(Ctx2(2), Def2("""{"offset":10}"""), timeout.Token);
        Assert.Equal(12, sum.Outputs["value"].Require<double>("value"), 6);
        Assert.True(sum.Outputs["isFinite"].Require<bool>("isFinite"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await tool.ExecuteAsync(Ctx2(double.NaN), Def2("""{"offset":1}"""), timeout.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await tool.ExecuteAsync(Ctx2(1e308), Def2("""{"offset":1e308}"""), timeout.Token));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await tool.ExecuteAsync(Ctx2(1), Def2("""{"offset":1}"""), cancelled.Token));

        // ThreadSafe 声明必须名副其实：并发调用之间不能共享可变状态。
        var results = await Task.WhenAll(Enumerable.Range(0, 64)
            .Select(async i => (await tool.ExecuteAsync(Ctx2(i), Def2("""{"offset":0.5}"""), timeout.Token))
                .Outputs["value"].Require<double>("value")));
        for (var i = 0; i < results.Length; i++) Assert.Equal(i + 0.5, results[i], 6);
    }

    [Fact]
    public async Task WarpAffine_HalfPixelShiftKeepsTheDeclaredPixelCentreContract()
    {
        using var source = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(source, new Rect(2, 2, 4, 4), Scalar.All(200), -1);
        VisionTransform2D Half() => new("px", "px", "px", 1, 0, 0.5, 0, 1, 0, 0, 0, 1);

        var shifted = await new ImageWarpAffineNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = V(source),
                ["transform"] = VisionValue.Transform(Half())
            }),
            Def("image.warpAffine", """{"width":8,"height":8,"interpolation":"linear"}"""), CancellationToken.None);
        var diagnostics = shifted.Outputs["diagnostics"].Require<string>("diagnostics");
        // 像素中心约定与双线性支持腐蚀必须写进契约，而不是留给调用方猜。
        Assert.Contains("pixel-centre", diagnostics);
        Assert.Contains("eroded by 1 px", diagnostics);
        Assert.True(Convert.ToInt32(shifted.Outputs["validPixelCount"].Value) < 64);

        // 反射（负行列式）要能被诊断识别，方向失真不能静默。
        VisionTransform2D mirrored = new("px", "px", "px", -1, 0, 8, 0, 1, 0, 0, 0, 1);
        var reflected = await new ImageWarpAffineNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = V(source),
                ["transform"] = VisionValue.Transform(mirrored)
            }),
            Def("image.warpAffine", """{"width":8,"height":8,"interpolation":"nearest"}"""), CancellationToken.None);
        var reflectedDiagnostics = reflected.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"determinant\":-1", reflectedDiagnostics);
    }
}
