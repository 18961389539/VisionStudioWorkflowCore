using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.curvature 增强回归：局部/平均曲率、平滑窗口、曲率符号、最大曲率位置、
/// 曲率半径、噪声/尖角鲁棒处理、曲率曲线以及采样间距和滤波参数输出。
/// </summary>
public sealed class ContourCurvatureImprovementTests
{
    private static NodeDefinition Def(string json = "{}") => new("test", "measure.curvature", null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Run(VisionPoint2D[] points, string json = "{}")
        => await new ContourCurvatureNode().ExecuteAsync(Ctx(new Dictionary<string, VisionValue>
        {
            ["contours"] = VisionValue.Contours([new VisionContour(0, points, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1))])
        }), Def(json), CancellationToken.None);

    private static VisionPoint2D[] Circle(double radius, int count = 72, double cx = 50, double cy = 50, int spikeIndex = -1, double spike = 0)
        => Enumerable.Range(0, count).Select(index =>
        {
            var angle = 2 * Math.PI * index / count;
            var r = radius + (index == spikeIndex ? spike : 0);
            return new VisionPoint2D(cx + r * Math.Cos(angle), cy + r * Math.Sin(angle));
        }).ToArray();

    [Fact]
    public async Task Curvature_ReportsLocalAndMeanCurvatureSignRadiusAndCurve()
    {
        var points = Circle(10, 72);
        var result = await Run(points, """{"fittingWindow":3,"closed":true}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.InRange(result.Outputs["minRadius"].Require<double>("minRadius"), 9.8, 10.2);
        Assert.InRange(result.Outputs["maxCurvature"].Require<double>("maxCurvature"), 0.098, 0.102);
        Assert.InRange(result.Outputs["meanCurvature"].Require<double>("meanCurvature"), 0.098, 0.102);
        Assert.InRange(result.Outputs["meanSignedCurvature"].Require<double>("meanSignedCurvature"), 0.098, 0.102);
        Assert.InRange(result.Outputs["meanAbsoluteCurvature"].Require<double>("meanAbsoluteCurvature"), 0.098, 0.102);
        Assert.InRange(result.Outputs["meanRadius"].Require<double>("meanRadius"), 9.8, 10.2);
        Assert.InRange(result.Outputs["maxRadius"].Require<double>("maxRadius"), 9.8, 10.2);
        Assert.InRange(result.Outputs["localCurvatureMax"].Require<double>("localCurvatureMax"), 0.098, 0.102);
        Assert.InRange(result.Outputs["localCurvatureMin"].Require<double>("localCurvatureMin"), 0.098, 0.102);
        Assert.InRange(result.Outputs["maxSignedCurvature"].Require<double>("maxSignedCurvature"), 0.098, 0.102);
        Assert.InRange(result.Outputs["minSignedCurvature"].Require<double>("minSignedCurvature"), 0.098, 0.102);
        Assert.Equal(1, result.Outputs["maxCurvatureSign"].Require<long>("maxCurvatureSign"));
        Assert.InRange(result.Outputs["maxCurvatureSigned"].Require<double>("maxCurvatureSigned"), 0.098, 0.102);
        Assert.InRange(result.Outputs["signedRadiusAtMaxCurvature"].Require<double>("signedRadiusAtMaxCurvature"), 9.8, 10.2);
        Assert.Contains("clockwise", result.Outputs["curvatureSignConvention"].Require<string>("curvatureSignConvention"));
        var maxPoint = result.Outputs["maxCurvaturePoint"].Require<VisionPoint2D>("maxCurvaturePoint");
        var minPoint = result.Outputs["minRadiusPoint"].Require<VisionPoint2D>("minRadiusPoint");
        Assert.Equal(minPoint.X, maxPoint.X, 9);
        Assert.Equal(minPoint.Y, maxPoint.Y, 9);
        var maxIndex = result.Outputs["maxCurvatureIndex"].Require<long>("maxCurvatureIndex");
        Assert.InRange(maxIndex, 0, 71);
        Assert.True(result.Outputs["maxCurvatureArcLength"].Require<double>("maxCurvatureArcLength") >= 0);

        var curve = result.Outputs["curvatureCurve"].Require<IReadOnlyList<VisionPoint2D>>("curvatureCurve");
        var radiusCurve = result.Outputs["radiusCurve"].Require<IReadOnlyList<VisionPoint2D>>("radiusCurve");
        Assert.Equal(72, curve.Count);
        Assert.Equal(72, radiusCurve.Count);
        Assert.Equal(72, result.Outputs["curvatureCurvePointCount"].Require<long>("curvatureCurvePointCount"));
        Assert.True(curve[1].X > curve[0].X);
        Assert.InRange(curve[0].Y, 0.098, 0.102);
        Assert.InRange(radiusCurve[0].Y, 9.8, 10.2);
        using (var json = JsonDocument.Parse(result.Outputs["curvatureCurveJson"].Require<string>("curvatureCurveJson")))
        {
            var rows = json.RootElement.EnumerateArray().ToArray();
            Assert.Equal(72, rows.Length);
            foreach (var property in new[] { "index", "x", "y", "arcLength", "valid", "radius", "signedRadius", "curvature", "signedCurvature", "cornerProtected" })
                Assert.True(rows[0].TryGetProperty(property, out _), property);
            Assert.True(rows[0].GetProperty("valid").GetBoolean());
        }

        // 反转轮廓方向：曲率符号翻转，半径与绝对曲率不变。
        var reversed = points.Reverse().ToArray();
        var reverseResult = await Run(reversed, """{"fittingWindow":3,"closed":true}""");
        Assert.Equal(-1, reverseResult.Outputs["maxCurvatureSign"].Require<long>("maxCurvatureSign"));
        Assert.InRange(reverseResult.Outputs["maxCurvatureSigned"].Require<double>("maxCurvatureSigned"), -0.102, -0.098);
        Assert.InRange(reverseResult.Outputs["meanSignedCurvature"].Require<double>("meanSignedCurvature"), -0.102, -0.098);
        Assert.InRange(reverseResult.Outputs["signedRadiusAtMaxCurvature"].Require<double>("signedRadiusAtMaxCurvature"), -10.2, -9.8);
        Assert.InRange(reverseResult.Outputs["minRadius"].Require<double>("minRadius"), 9.8, 10.2);
    }

    [Fact]
    public async Task RobustFiltering_SmoothingTrimmedMedianAndCornerProtection()
    {
        var spiked = Circle(20, 72, spikeIndex: 36, spike: 8);
        var raw = await Run(spiked, """{"fittingWindow":4,"closed":true}""");
        var trimmed = await Run(spiked, """{"fittingWindow":4,"closed":true,"robustMethod":"trimmed"}""");
        Assert.Equal("trimmed", trimmed.Outputs["robustMethod"].Require<string>("robustMethod"));
        Assert.True(Math.Abs(trimmed.Outputs["minRadius"].Require<double>("minRadius") - 20)
            < Math.Abs(raw.Outputs["minRadius"].Require<double>("minRadius") - 20));
        Assert.True(Math.Abs(trimmed.Outputs["maxCurvature"].Require<double>("maxCurvature") - 0.05)
            < Math.Abs(raw.Outputs["maxCurvature"].Require<double>("maxCurvature") - 0.05),
            $"trimmed maxCurvature={trimmed.Outputs["maxCurvature"]}, raw={raw.Outputs["maxCurvature"]}");

        var median = await Run(spiked, """{"fittingWindow":4,"closed":true,"medianWindow":5}""");
        Assert.True(median.Outputs["medianFilterApplied"].Require<bool>("medianFilterApplied"));
        Assert.Equal(5, median.Outputs["medianWindow"].Require<long>("medianWindow"));
        var medianCurve = median.Outputs["curvatureCurve"].Require<IReadOnlyList<VisionPoint2D>>("curvatureCurve");
        var rawCurve = raw.Outputs["curvatureCurve"].Require<IReadOnlyList<VisionPoint2D>>("curvatureCurve");
        double Range(IReadOnlyList<VisionPoint2D> curve) => curve.Max(point => point.Y) - curve.Min(point => point.Y);
        Assert.True(Range(medianCurve) < Range(rawCurve));

        var noisy = Enumerable.Range(0, 72).Select(index =>
        {
            var angle = 2 * Math.PI * index / 72;
            var r = 20 + (index % 2 == 0 ? 0.8 : -0.8);
            return new VisionPoint2D(50 + r * Math.Cos(angle), 50 + r * Math.Sin(angle));
        }).ToArray();
        var noisyRaw = await Run(noisy, """{"fittingWindow":3,"closed":true}""");
        var smoothed = await Run(noisy, """{"fittingWindow":3,"closed":true,"smoothingWindow":2,"smoothingPasses":2}""");
        Assert.True(smoothed.Outputs["smoothingApplied"].Require<bool>("smoothingApplied"));
        Assert.Equal("gaussian-moving-average", smoothed.Outputs["smoothingMethod"].Require<string>("smoothingMethod"));
        Assert.Equal(2, smoothed.Outputs["smoothingWindow"].Require<long>("smoothingWindow"));
        Assert.Equal(2, smoothed.Outputs["smoothingPasses"].Require<long>("smoothingPasses"));
        Assert.True(Range(smoothed.Outputs["curvatureCurve"].Require<IReadOnlyList<VisionPoint2D>>("curvatureCurve"))
            < Range(noisyRaw.Outputs["curvatureCurve"].Require<IReadOnlyList<VisionPoint2D>>("curvatureCurve")));

        // 90 度正方形：cornerProtection 将四个角标记为受保护，避免平滑/裁剪抹平尖角。
        var square = new List<VisionPoint2D>();
        for (var coordinate = 0; coordinate <= 100; coordinate += 2) square.Add(new VisionPoint2D(coordinate, 0));
        for (var coordinate = 2; coordinate <= 100; coordinate += 2) square.Add(new VisionPoint2D(100, coordinate));
        for (var coordinate = 98; coordinate >= 0; coordinate -= 2) square.Add(new VisionPoint2D(coordinate, 100));
        for (var coordinate = 98; coordinate >= 2; coordinate -= 2) square.Add(new VisionPoint2D(0, coordinate));
        var protectedCorners = await Run(square.ToArray(),
            """{"fittingWindow":2,"closed":true,"cornerRadius":15,"smoothingWindow":2,"cornerProtection":true,"cornerAngleDeg":45}""");
        Assert.True(protectedCorners.Outputs["cornerProtection"].Require<bool>("cornerProtection"));
        Assert.Equal(45, protectedCorners.Outputs["cornerAngleDeg"].Require<double>("cornerAngleDeg"), 9);
        Assert.True(protectedCorners.Outputs["cornerProtectedCount"].Require<long>("cornerProtectedCount") >= 4);
        using (var corners = JsonDocument.Parse(protectedCorners.Outputs["cornerJson"].Require<string>("cornerJson")))
        {
            Assert.True(corners.RootElement.GetArrayLength() >= 1);
            Assert.True(corners.RootElement[0].TryGetProperty("cornerProtected", out _));
        }
    }

    [Fact]
    public async Task SamplingSpacingAndFilterParameters_AreReported()
    {
        var points = Enumerable.Range(0, 120).Select(index =>
        {
            var t = index / 120d;
            var angle = 2 * Math.PI * t + 0.15 * Math.Sin(2 * Math.PI * t);
            return new VisionPoint2D(50 + 12 * Math.Cos(angle), 50 + 12 * Math.Sin(angle));
        }).ToArray();
        var result = await Run(points, """{"fittingWindow":3,"closed":true,"smoothingWindow":0,"robustMethod":"none","medianWindow":0}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(3, result.Outputs["fittingWindow"].Require<long>("fittingWindow"));
        Assert.Equal(120, result.Outputs["originalPointCount"].Require<long>("originalPointCount"));
        Assert.Equal(120, result.Outputs["sampleCount"].Require<long>("sampleCount"));
        Assert.False(result.Outputs["resamplingApplied"].Require<bool>("resamplingApplied"));
        Assert.Equal(0, result.Outputs["resampleStepPx"].Require<double>("resampleStepPx"), 9);
        Assert.Equal("points", result.Outputs["windowMode"].Require<string>("windowMode"));
        Assert.True(result.Outputs["meanSampleSpacing"].Require<double>("meanSampleSpacing") > 0);
        Assert.True(result.Outputs["maxSampleSpacing"].Require<double>("maxSampleSpacing") > result.Outputs["minSampleSpacing"].Require<double>("minSampleSpacing"));
        Assert.True(result.Outputs["sampleSpacingStdDev"].Require<double>("sampleSpacingStdDev") > 0);
        Assert.True(result.Outputs["totalArcLength"].Require<double>("totalArcLength") > 0);
        Assert.Equal("none", result.Outputs["robustMethod"].Require<string>("robustMethod"));
        Assert.Equal(0, result.Outputs["medianWindow"].Require<long>("medianWindow"));
        Assert.False(result.Outputs["medianFilterApplied"].Require<bool>("medianFilterApplied"));
        Assert.False(result.Outputs["smoothingApplied"].Require<bool>("smoothingApplied"));
        Assert.Equal(0, result.Outputs["smoothingWindow"].Require<long>("smoothingWindow"));
        Assert.False(result.Outputs["cornerProtection"].Require<bool>("cornerProtection"));

        // 弧长窗口模式：重采样后输出实际步距、采样间距和滤波参数。
        var arcPoints = Enumerable.Range(0, 121).Select(index =>
        {
            var angle = Math.PI * index / 120;
            return new VisionPoint2D(50 + 30 * Math.Cos(angle), 50 + 30 * Math.Sin(angle));
        }).ToArray();
        var resampled = await Run(arcPoints,
            """{"fittingWindow":4,"closed":false,"windowLength":20,"smoothingWindow":1,"smoothingPasses":1,"robustMethod":"trimmed","medianWindow":3}""");
        Assert.True(resampled.Outputs["found"].Require<bool>("found"), resampled.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(resampled.Outputs["resamplingApplied"].Require<bool>("resamplingApplied"));
        Assert.Equal("arcLength", resampled.Outputs["windowMode"].Require<string>("windowMode"));
        Assert.Equal(20, resampled.Outputs["windowLength"].Require<double>("windowLength"), 9);
        Assert.Equal(20.0 / 9, resampled.Outputs["resampleStepPx"].Require<double>("resampleStepPx"), 9);
        Assert.InRange(resampled.Outputs["meanSampleSpacing"].Require<double>("meanSampleSpacing"), 1.8, 2.6);
        Assert.True(resampled.Outputs["smoothingWindow"].Require<long>("smoothingWindow") == 1);
        Assert.True(resampled.Outputs["smoothingApplied"].Require<bool>("smoothingApplied"));
        Assert.Equal("trimmed", resampled.Outputs["robustMethod"].Require<string>("robustMethod"));
        Assert.Equal(3, resampled.Outputs["medianWindow"].Require<long>("medianWindow"));
        Assert.True(resampled.Outputs["medianFilterApplied"].Require<bool>("medianFilterApplied"));
        Assert.Contains("\"smoothingWindow\":1", resampled.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task NewParameters_AreValidated()
    {
        var points = Circle(10, 36);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(points, """{"medianWindow":2}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(points, """{"medianWindow":101}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(points, """{"smoothingWindow":2,"smoothingPasses":0}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(points, """{"robustMethod":"bogus"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(points, """{"cornerAngleDeg":200}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(points, """{"smoothingWindow":201}"""));
    }
}
