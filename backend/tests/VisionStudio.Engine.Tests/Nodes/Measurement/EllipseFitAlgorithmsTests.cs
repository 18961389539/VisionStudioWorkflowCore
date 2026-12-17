using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Tests;

/// <summary>Direct numerics regression for the robust ellipse fitter (no workflow node involved).</summary>
public sealed class EllipseFitAlgorithmsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(90)]
    [InlineData(137)]
    [InlineData(179)]
    public async Task FullEllipse_RecoversAxesAndAngle(double angleDeg)
    {
        var points = EllipsePoints(200, 150, 60, 25, angleDeg, 72, 0, 360);
        var result = await Task.Run(() => EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None));

        Assert.True(result.Fitted, result.Reason);
        Assert.InRange(result.Geometry!.CenterX, 199.9, 200.1);
        Assert.InRange(result.Geometry.CenterY, 149.9, 150.1);
        Assert.InRange(result.Geometry.SemiMajor, 59.9, 60.1);
        Assert.InRange(result.Geometry.SemiMinor, 24.9, 25.1);
        Assert.Equal(angleDeg, result.Geometry.AngleDeg, 1);
        Assert.False(result.IsNearCircle);
        Assert.True(result.AngleValid);
        Assert.InRange(result.Arc.CoverageDeg, 350, 360);
    }

    [Fact]
    public async Task ReversedOrder_IsDeterministic()
    {
        var points = EllipsePoints(200, 150, 60, 25, 37, 48, 0, 360);
        var forward = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None);
        var reversed = EllipseFitAlgorithms.Fit(points.Reverse().ToArray(), new EllipseFitOptions(), CancellationToken.None);

        Assert.True(forward.Fitted && reversed.Fitted);
        Assert.Equal(forward.Geometry!.CenterX, reversed.Geometry!.CenterX, 6);
        Assert.Equal(forward.Geometry.CenterY, reversed.Geometry!.CenterY, 6);
        Assert.Equal(forward.Geometry.SemiMajor, reversed.Geometry!.SemiMajor, 6);
        Assert.Equal(forward.Geometry.AngleDeg, reversed.Geometry.AngleDeg, 6);
    }

    [Theory]
    [InlineData(180)]
    [InlineData(120)]
    [InlineData(90)]
    [InlineData(45)]
    public async Task PartialArc_ReportsCoverageAndGap(double arcDeg)
    {
        var points = EllipsePoints(200, 150, 60, 25, 20, 72, 0, arcDeg);
        var result = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None);

        Assert.True(result.Fitted, result.Reason);
        Assert.InRange(result.Arc.CoverageDeg, arcDeg - 4, arcDeg + 5);
        Assert.InRange(result.Arc.MaxAngularGapDeg, 360 - arcDeg - 5, 360 - arcDeg + 4);
        Assert.InRange(result.Geometry!.SemiMajor, 55, 65);
    }

    [Fact]
    public async Task SingleOutlier_DoesNotDistortAxes()
    {
        var points = EllipsePoints(200, 150, 60, 25, 20, 72, 0, 360).ToList();
        points.Add(new VisionPoint2D(550, 400));
        var result = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None);

        Assert.True(result.Fitted, result.Reason);
        Assert.InRange(result.Geometry!.SemiMajor, 58, 62);
        Assert.InRange(result.Geometry.SemiMinor, 23, 27);
        Assert.Equal(72, result.Arc.SupportPointCount);
        Assert.Equal(1, result.InlierMask.Count(value => !value));
    }

    [Fact]
    public async Task NearCircle_MarksAngleInvalid()
    {
        var points = EllipsePoints(200, 150, 50, 49.75, 33, 72, 0, 360);
        var result = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None);

        Assert.True(result.Fitted, result.Reason);
        Assert.True(result.IsNearCircle);
        Assert.False(result.AngleValid);
        Assert.Equal("circle-like", result.Shape);
        Assert.Equal("undefined-near-circle", result.Uncertainty!.AngleUncertainty);
    }

    [Theory]
    [InlineData(4, "insufficient-points")]
    [InlineData(9, "duplicate-points")]
    public async Task DegenerateInputs_ReturnStableReasons(int count, string reason)
    {
        var points = count == 4
            ? Enumerable.Range(0, count).Select(i => new VisionPoint2D(i * 10, i * 5)).ToArray()
            : Enumerable.Repeat(new VisionPoint2D(100, 100), count).ToArray();
        var result = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None);
        Assert.False(result.Fitted);
        Assert.Equal(reason, result.Reason);
    }

    [Fact]
    public async Task NearCollinear_ReturnsStableReason()
    {
        var points = Enumerable.Range(0, 40)
            .Select(i => new VisionPoint2D(100 + i * 5, 100 + i * 5 + (i % 2) * 1e-4)).ToArray();
        var result = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None);
        Assert.False(result.Fitted);
        Assert.Equal("near-collinear", result.Reason);
    }

    [Fact]
    public async Task LargerCoordinateValues_AreHandled()
    {
        var points = EllipsePoints(5_000_000, 3_000_000, 60, 25, 71, 72, 0, 360);
        var result = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None);
        Assert.True(result.Fitted, result.Reason);
        Assert.InRange(result.Geometry!.SemiMajor, 59, 61);
        Assert.InRange(result.Geometry.SemiMinor, 24, 26);
    }

    [Fact]
    public async Task ExtremeAspectRatio_StillFits()
    {
        var points = EllipsePoints(200, 150, 120, 6, 15, 96, 0, 360);
        var result = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None);
        Assert.True(result.Fitted, result.Reason);
        Assert.InRange(result.Geometry!.SemiMajor, 115, 125);
        Assert.InRange(result.Geometry.SemiMinor, 5, 7);
    }

    [Fact]
    public async Task MorePoints_ReduceUncertainty()
    {
        var few = EllipseFitAlgorithms.Fit(NoisyEllipse(24), new EllipseFitOptions(), CancellationToken.None);
        var many = EllipseFitAlgorithms.Fit(NoisyEllipse(240), new EllipseFitOptions(), CancellationToken.None);
        Assert.True(few.Fitted && many.Fitted);
        Assert.True(few.Uncertainty!.CenterStdDevX > 0 && many.Uncertainty!.CenterStdDevX > 0);
        Assert.True(many.Uncertainty.CenterStdDevX < few.Uncertainty.CenterStdDevX,
            $"{many.Uncertainty.CenterStdDevX} vs {few.Uncertainty.CenterStdDevX}");
        Assert.True(many.Uncertainty.MajorAxisStdDev < few.Uncertainty.MajorAxisStdDev);
        Assert.Contains("[[", many.Uncertainty.CenterCovariance);
        Assert.Contains("[[", many.Uncertainty.AxisCovariance);
        Assert.InRange(many.Uncertainty.Confidence, 0, 1);
    }

    [Fact]
    public async Task WeightedFit_PrefersHighQualityPoints()
    {
        var points = NoisyEllipse(72).ToList();
        // Move a single low-weight point far off the arc; it must not pull the fit.
        points[10] = new VisionPoint2D(600, 500);
        var weights = Enumerable.Range(0, points.Count).Select(i => i == 10 ? 1e-4 : 1).ToArray();
        var result = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(Weights: weights), CancellationToken.None);
        Assert.True(result.Fitted, result.Reason);
        Assert.InRange(result.Geometry!.SemiMajor, 58, 62);
    }

    [Fact]
    public async Task MinInlierRatio_CanRejectOutlierHeavyInput()
    {
        var points = EllipsePoints(200, 150, 60, 25, 20, 20, 0, 360).ToList();
        for (var i = 0; i < 20; i++) points.Add(new VisionPoint2D(10 + i * 3, 10 + i * 5));
        var result = EllipseFitAlgorithms.Fit(points,
            new EllipseFitOptions(MinInlierRatio: 0.6), CancellationToken.None);
        Assert.False(result.Fitted);
        Assert.Equal("insufficient-points", result.Reason);
    }

    [Fact]
    public async Task NonFiniteInput_ReturnsStableReason()
    {
        var points = EllipsePoints(200, 150, 60, 25, 20, 20, 0, 360).ToList();
        points[3] = new VisionPoint2D(double.NaN, 150);
        var result = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(), CancellationToken.None);
        Assert.False(result.Fitted);
        Assert.Equal("non-finite-result", result.Reason);
    }

    private static VisionPoint2D[] NoisyEllipse(int count)
    {
        var points = EllipsePoints(200, 150, 60, 25, 20, count, 0, 360);
        return points.Select((point, index) => new VisionPoint2D(
            point.X + 0.12 * Math.Sin(index * 1.7), point.Y + 0.12 * Math.Cos(index * 2.3))).ToArray();
    }

    private static VisionPoint2D[] EllipsePoints(double cx, double cy, double major, double minor,
        double angleDeg, int count, double fromDeg, double toDeg)
    {
        var radians = angleDeg * Math.PI / 180;
        var cos = Math.Cos(radians); var sin = Math.Sin(radians);
        return Enumerable.Range(0, count).Select(index =>
        {
            var t = (fromDeg + (toDeg - fromDeg) * (count <= 1 ? 0 : index / (double)(count - 1))) * Math.PI / 180;
            var x = major * Math.Cos(t); var y = minor * Math.Sin(t);
            return new VisionPoint2D(cx + x * cos - y * sin, cy + x * sin + y * cos);
        }).ToArray();
    }
}
