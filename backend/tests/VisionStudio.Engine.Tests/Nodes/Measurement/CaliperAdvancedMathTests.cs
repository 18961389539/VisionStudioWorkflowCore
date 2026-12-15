using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Tests;

public sealed class CaliperAdvancedMathTests
{
    [Fact]
    public void EsfRefinement_ReturnsFiniteSubpixelPosition()
    {
        var profile = Enumerable.Range(0, 41).Select(i =>
        {
            var x = i - 20.35;
            return 20 + 180 / (1 + Math.Exp(-x / 1.2));
        }).ToArray();
        var refined = CaliperAdvancedMath.RefineEsf(profile, 20.5);
        Assert.True(double.IsFinite(refined));
        Assert.InRange(refined, 19, 22);
    }

    [Fact]
    public void RobustLineFit_RejectsSingleLargeOutlierAndUsesHuberRefinement()
    {
        var points = Enumerable.Range(0, 20)
            .Select(i => new VisionPoint2D(i, 2 * i + 3 + (i % 2 == 0 ? 0.03 : -0.03)))
            .Append(new VisionPoint2D(10, 90)).ToArray();
        var fit = CaliperAdvancedMath.FitLineRansacHuber(points, 0.25, maxOutliers: 2);
        Assert.NotNull(fit);
        Assert.Contains(20, fit!.IgnoredIndices);
        var dx = fit.Line.End.X - fit.Line.Start.X;
        var dy = fit.Line.End.Y - fit.Line.Start.Y;
        Assert.InRange(Math.Abs(dy / dx), 1.99, 2.01);
        Assert.True(fit.Rmse < 0.1);
    }

    [Fact]
    public void EdgeQuality_ReportsBoundedScoreAndPositiveUncertainty()
    {
        var profile = Enumerable.Range(0, 31).Select(i => i < 15 ? 20d : 220d).ToArray();
        var quality = CaliperAdvancedMath.EvaluateEdgeQuality(profile, 14.5, 200);
        Assert.InRange(quality.Score, 0, 1);
        Assert.True(double.IsFinite(quality.SignalToNoise));
        Assert.True(quality.PositionUncertaintyPx > 0);
    }

    [Fact]
    public void Float32Profile_PreservesUInt16SubByteIntensityDifferences()
    {
        using var source = new Mat(1, 2, MatType.CV_16UC1);
        source.Set(0, 0, (ushort)30000);
        source.Set(0, 1, (ushort)30001);
        using var gray = PreprocessImageHelpers.ToGrayFloat32(source, out _, out var owned, 16);
        Assert.NotNull(owned);
        Assert.True(gray.At<float>(0, 1) > gray.At<float>(0, 0));
        Assert.InRange(gray.At<float>(0, 1) - gray.At<float>(0, 0), 0.003, 0.005);
        owned!.Dispose();
    }
}
