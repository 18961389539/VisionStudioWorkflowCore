using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>measure.fitEllipse contract: robust fit, arc diagnostics, uncertainty, overlays and stable reasons.</summary>
public sealed class EllipseFitNodeTests
{
    [Fact]
    public async Task FullEllipse_ExposesStableSemanticsArcAndUncertainty()
    {
        var result = await Run(Ellipse(200, 150, 60, 25, 30, 96), "{}");

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("ok", result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("ellipse", result.Outputs["shape"].Require<string>("shape"));
        Assert.True(result.Outputs["angleValid"].Require<bool>("angleValid"));
        Assert.False(result.Outputs["isNearCircle"].Require<bool>("isNearCircle"));
        Assert.InRange(result.Outputs["width"].Require<double>("width"), 118, 122);
        Assert.InRange(result.Outputs["height"].Require<double>("height"), 48, 52);
        Assert.InRange(result.Outputs["angleMod180"].Require<double>("angleMod180"), 29, 31);
        Assert.InRange(result.Outputs["axisRatio"].Require<double>("axisRatio"), 2.3, 2.5);
        Assert.InRange(result.Outputs["coverageDeg"].Require<double>("coverageDeg"), 350, 360);
        Assert.InRange(result.Outputs["maxAngularGapDeg"].Require<double>("maxAngularGapDeg"), 0, 10);
        Assert.InRange(result.Outputs["confidence"].Require<double>("confidence"), 0, 1);
        Assert.True(result.Outputs["centerStdDevX"].Require<double>("centerStdDevX") > 0);
        Assert.True(result.Outputs["majorAxisStdDev"].Require<double>("majorAxisStdDev") > 0);
        Assert.Contains("measure.fitEllipse", result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal("newton-nearest-ellipse-distance",
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(result.Outputs["diagnostics"].Require<string>("diagnostics"))!["residualDefinition"].GetString());
    }

    [Fact]
    public async Task NearCircle_DoesNotExposeAPreciseAngle()
    {
        var result = await Run(Ellipse(200, 150, 50, 49.8, 77, 96), "{}");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["isNearCircle"].Require<bool>("isNearCircle"));
        Assert.False(result.Outputs["angleValid"].Require<bool>("angleValid"));
        Assert.Equal("circle-like", result.Outputs["shape"].Require<string>("shape"));
        Assert.Equal("undefined-near-circle", result.Outputs["angleUncertainty"].Require<string>("angleUncertainty"));
        Assert.Equal(90, result.Outputs["angleStdDev"].Require<double>("angleStdDev"));
        Assert.Contains("angle invalid", result.Overlays!.Single(o => o.Id == "fit-ellipse-angle").Label);
    }

    [Fact]
    public async Task CoverageAndGapGates_ReportDistinctReasonsAndKeepGeometry()
    {
        var arc = Ellipse(200, 150, 60, 25, 20, 72, 0, 90);
        var coverage = await Run(arc, """{"minCoverageDeg":200}""");
        Assert.False(coverage.Outputs["found"].Require<bool>("found"));
        Assert.Equal("insufficient-coverage", coverage.Outputs["reason"].Require<string>("reason"));
        Assert.InRange(coverage.Outputs["width"].Require<double>("width"), 115, 125);

        var gap = await Run(arc, """{"maxAngularGapDeg":120}""");
        Assert.False(gap.Outputs["found"].Require<bool>("found"));
        Assert.Equal("max-angular-gap-exceeded", gap.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task AxisGates_UseMajorMinorSemantics()
    {
        var ellipse = Ellipse(200, 150, 60, 25, 10, 72);
        var major = await Run(ellipse, """{"minMajorAxis":140}""");
        Assert.Equal("major-axis-below-minimum", major.Outputs["reason"].Require<string>("reason"));
        var ratio = await Run(ellipse, """{"maxAxisRatio":2}""");
        Assert.Equal("axis-ratio-out-of-range", ratio.Outputs["reason"].Require<string>("reason"));
        // Failing gates retain the fit for review.
        Assert.InRange(ratio.Outputs["width"].Require<double>("width"), 118, 122);
    }

    [Fact]
    public async Task Outliers_AreMarkedAndOverlayed()
    {
        var points = Ellipse(200, 150, 60, 25, 20, 72, 0, 360).ToList();
        points.Add(new VisionPoint2D(550, 400));
        var result = await Run(points, """{"outlierThreshold":3}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1L, result.Outputs["outlierCount"].Require<long>("outlierCount"));
        Assert.Equal(72L, result.Outputs["supportPointCount"].Require<long>("supportPointCount"));
        Assert.Equal("[72]", result.Outputs["outlierPointIndicesJson"].Require<string>("outlierPointIndicesJson"));
        Assert.Contains(result.Overlays!, o => o.Id == "fit-ellipse-inlier-0" && o.Stroke == "#52c41a");
        Assert.Contains(result.Overlays!, o => o.Id == "fit-ellipse-outlier-72" && o.Stroke == "#f5222d");
        Assert.Contains(result.Overlays!, o => o.Id == "fit-ellipse-center");
        Assert.Contains(result.Overlays!, o => o.Id == "fit-ellipse-major-axis");
        Assert.Contains(result.Overlays!, o => o.Id == "fit-ellipse-minor-axis");
        Assert.Contains(result.Overlays!, o => o.Id == "fit-ellipse-support-arc");
        Assert.Contains(result.Overlays!, o => o.Id == "fit-ellipse-error-band");
        Assert.True(result.Outputs["maxRadialError"].Require<double>("maxRadialError") > 100);
    }

    [Fact]
    public async Task ReversedPointOrder_KeepsGeometryAndAngleMod180()
    {
        var forward = await Run(Ellipse(200, 150, 60, 25, 37, 48), "{}");
        var reversed = await Run(Ellipse(200, 150, 60, 25, 37, 48).Reverse().ToArray(), "{}");
        Assert.Equal(forward.Outputs["angleMod180"].Require<double>("angleMod180"),
            reversed.Outputs["angleMod180"].Require<double>("angleMod180"), 6);
        Assert.Equal(forward.Outputs["width"].Require<double>("width"), reversed.Outputs["width"].Require<double>("width"), 6);
        Assert.Equal(forward.Outputs["height"].Require<double>("height"), reversed.Outputs["height"].Require<double>("height"), 6);
    }

    [Fact]
    public async Task WeightSource_UsesPerPointQuality()
    {
        var points = Ellipse(200, 150, 60, 25, 20, 72, 0, 360).ToList();
        points[5] = new VisionPoint2D(600, 500);
        var weights = Enumerable.Range(0, points.Count).Select(i => i == 5 ? 1e-4 : 1).ToArray();
        var contour = new VisionContour(1, points, -1, false, 4000, 0, 0,
            new(0, 0, 1, 1), new(0, 0, 1))
        {
            Attributes = new Dictionary<string, IReadOnlyList<double>> { ["quality"] = weights }
        };
        var result = await Run(new[] { contour }, """{"weightSource":"quality"}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["reason"].Require<string>("reason"));
        Assert.InRange(result.Outputs["width"].Require<double>("width"), 118, 122);
    }

    [Fact]
    public async Task DegenerateInput_ReturnsStructuredFailure()
    {
        var result = await Run(new[] { new VisionContour(1, [new(0, 0), new(1, 0), new(1, 1), new(0, 1)],
            -1, false, 1, 4, 0.7, new(0, 0, 1, 1), new(0, 0, 1)) }, "{}");
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("insufficient-points", result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("fail", result.Outputs["evaluationState"].Require<string>("evaluationState"));
        Assert.True(result.Outputs.ContainsKey("rectangle"));
        Assert.True(result.Outputs.ContainsKey("diagnostics"));
    }

    private static Task<NodeExecutorResult> Run(IReadOnlyList<VisionPoint2D> points, string json)
        => Run(new[] { new VisionContour(1, points, -1, false, 4000, 0, 0, new(0, 0, 1, 1), new(0, 0, 1)) }, json);

    private static async Task<NodeExecutorResult> Run(IReadOnlyList<VisionContour> contours, string json)
    {
        var inputs = new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours(contours) };
        var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        var node = new NodeDefinition("n1", "measure.fitEllipse", null, null, parameters);
        return await new FitEllipseNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static VisionPoint2D[] Ellipse(double cx, double cy, double major, double minor,
        double angleDeg, int count, double fromDeg = 0, double toDeg = 360, double noise = 0.05)
    {
        var radians = angleDeg * Math.PI / 180;
        var cos = Math.Cos(radians); var sin = Math.Sin(radians);
        return Enumerable.Range(0, count).Select(index =>
        {
            var t = (fromDeg + (toDeg - fromDeg) * (count <= 1 ? 0 : index / (double)(count - 1))) * Math.PI / 180;
            var x = major * Math.Cos(t) + noise * Math.Sin(index * 1.7);
            var y = minor * Math.Sin(t) + noise * Math.Cos(index * 2.3);
            return new VisionPoint2D(cx + x * cos - y * sin, cy + x * sin + y * cos);
        }).ToArray();
    }
}
