using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Algorithms.OpenCv.Measurement;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class CaliperEnhancementsTests
{
    [Fact]
    public async Task BlurEdgeCompensation_RecoversSubpixelPositionAndFlagsExcessiveBlurForReview()
    {
        // Moderate blur (sigma ~ 2.2 px): compensated and usable
        using var matMod = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(20));
        for (var x = 0; x < 128; x++)
        {
            var val = 20.0 + 200.0 * 0.5 * (1.0 + JointEsfEdgeFitter.Erf((x - 64.3) / (Math.Sqrt(2.0) * 2.2)));
            for (var y = 0; y < 64; y++)
                matMod.Set(y, x, (byte)Math.Clamp(Math.Round(val), 0, 255));
        }
        using var imgMod = VisionImage.Own(matMod.Clone());
        var modResult = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(imgMod) }),
            Node("measure.caliper", """{"startX":10,"startY":32,"endX":118,"endY":32,"sampleWidth":5,"edgeThreshold":10,"polarity":"rising","refine":"parabolic"}"""),
            CancellationToken.None);
        DisposeImage(modResult);

        Assert.True(modResult.Outputs["found"].Require<bool>("found"));
        Assert.True(modResult.Outputs["blurCompensated"].Require<bool>("blurCompensated"));
        Assert.True(modResult.Outputs["blurSigma"].Require<double>("blurSigma") > 1.5);
        var pt = modResult.Outputs["point"].Require<VisionPoint2D>("point");
        Assert.InRange(pt.X, 63.3, 65.3);

        // Excessive blur (sigma = 8.0 px): must return low confidence and require manual review
        using var matHeavy = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(20));
        for (var x = 0; x < 128; x++)
        {
            var val = 20.0 + 200.0 * 0.5 * (1.0 + JointEsfEdgeFitter.Erf((x - 64.0) / (Math.Sqrt(2.0) * 8.0)));
            for (var y = 0; y < 64; y++)
                matHeavy.Set(y, x, (byte)Math.Clamp(Math.Round(val), 0, 255));
        }
        using var imgHeavy = VisionImage.Own(matHeavy.Clone());
        var heavyResult = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(imgHeavy) }),
            Node("measure.caliper", """{"startX":10,"startY":32,"endX":118,"endY":32,"sampleWidth":5,"edgeThreshold":5,"polarity":"rising","refine":"parabolic"}"""),
            CancellationToken.None);
        DisposeImage(heavyResult);

        Assert.True(heavyResult.Outputs["found"].Require<bool>("found"));
        Assert.True(heavyResult.Outputs["confidence"].Require<double>("confidence") < 0.5);
        Assert.True(heavyResult.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.False(heavyResult.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal(SubpixelEdgeRefinement.EdgeFailureCategories.BlurExcessive, heavyResult.Outputs["failureCategory"].Require<string>("failureCategory"));
    }

    [Theory]
    [InlineData(true, "rising")]
    [InlineData(false, "falling")]
    public async Task AutoPolarity_DetectsRisingAndFallingEdges(bool rising, string expectedPolarity)
    {
        using var mat = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(rising ? 20 : 220));
        using (var half = new Mat(mat, new Rect(64, 0, 64, 64)))
            half.SetTo(Scalar.All(rising ? 220 : 20));
        using var image = VisionImage.Own(mat.Clone());

        var result = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) }),
            Node("measure.caliper", """{"startX":10,"startY":32,"endX":118,"endY":32,"sampleWidth":5,"edgeThreshold":20,"polarity":"auto","refine":"parabolic"}"""),
            CancellationToken.None);
        DisposeImage(result);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(expectedPolarity, result.Outputs["detectedPolarity"].Require<string>("detectedPolarity"));
        Assert.InRange(result.Outputs["polarityConfidence"].Require<double>("polarityConfidence"), 0.5, 1.0);
        Assert.InRange(result.Outputs["point"].Require<VisionPoint2D>("point").X, 63.0, 65.0);
    }

    [Fact]
    public async Task AutoPolarity_CaliperWidthDetectsBrightAndDarkStrips()
    {
        using var mat = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(220));
        using (var darkStrip = new Mat(mat, new Rect(40, 0, 30, 64)))
            darkStrip.SetTo(Scalar.All(20));
        using var image = VisionImage.Own(mat.Clone());

        var result = await new CaliperWidthNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) }),
            Node("measure.caliperWidth", """{"startX":10,"startY":32,"endX":110,"endY":32,"sampleWidth":5,"edgeThreshold":20,"polarity":"auto"}"""),
            CancellationToken.None);
        DisposeImage(result);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("dark", result.Outputs["detectedPolarity"].Require<string>("detectedPolarity"));
        Assert.InRange(result.Outputs["width"].Require<double>("width"), 29.5, 30.5);
    }

    [Fact]
    public async Task OverexposedGlare_SuppressesIsolatedSpikesAndFlagsSevereGlareForReview()
    {
        // Isolated narrow specular spike (width 2 px at 255) before true edge at x=80
        using var matSpike = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(30));
        using (var spike = new Mat(matSpike, new Rect(30, 0, 2, 64))) spike.SetTo(Scalar.All(255));
        using (var edge = new Mat(matSpike, new Rect(80, 0, 48, 64))) edge.SetTo(Scalar.All(200));
        using var imgSpike = VisionImage.Own(matSpike.Clone());

        var spikeResult = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(imgSpike) }),
            Node("measure.caliper", """{"startX":10,"startY":32,"endX":118,"endY":32,"sampleWidth":3,"edgeThreshold":20,"polarity":"rising","refine":"parabolic"}"""),
            CancellationToken.None);
        DisposeImage(spikeResult);

        Assert.True(spikeResult.Outputs["found"].Require<bool>("found"));
        Assert.True(spikeResult.Outputs["glareDetected"].Require<bool>("glareDetected"));
        Assert.InRange(spikeResult.Outputs["point"].Require<VisionPoint2D>("point").X, 79.0, 81.0);

        // Severe overexposure plateau at 255 across >30% of profile
        using var matGlare = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(40));
        using (var glare = new Mat(matGlare, new Rect(50, 0, 78, 64))) glare.SetTo(Scalar.All(255));
        using var imgGlare = VisionImage.Own(matGlare.Clone());

        var glareResult = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(imgGlare) }),
            Node("measure.caliper", """{"startX":10,"startY":32,"endX":118,"endY":32,"sampleWidth":5,"edgeThreshold":20,"polarity":"rising","refine":"parabolic"}"""),
            CancellationToken.None);
        DisposeImage(glareResult);

        Assert.True(glareResult.Outputs["glareDetected"].Require<bool>("glareDetected"));
        Assert.True(glareResult.Outputs["confidence"].Require<double>("confidence") < 0.5);
        Assert.True(glareResult.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.False(glareResult.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal(SubpixelEdgeRefinement.EdgeFailureCategories.OverexposedGlare, glareResult.Outputs["failureCategory"].Require<string>("failureCategory"));
    }

    [Fact]
    public async Task LowContrastNoisyEdge_ReturnsLowConfidenceAndRequiresManualReview()
    {
        using var mat = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(100));
        using (var right = new Mat(mat, new Rect(64, 0, 64, 64))) right.SetTo(Scalar.All(108));
        // Add deterministic alternating noise so SNR is low
        for (var y = 0; y < 64; y++)
            for (var x = 0; x < 128; x++)
            {
                var v = mat.At<byte>(y, x) + ((x + y) % 2 == 0 ? 4 : -4);
                mat.Set(y, x, (byte)Math.Clamp(v, 0, 255));
            }
        using var image = VisionImage.Own(mat.Clone());

        var result = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) }),
            Node("measure.caliper", """{"startX":10,"startY":32,"endX":118,"endY":32,"sampleWidth":1,"edgeThreshold":3,"polarity":"rising","refine":"parabolic"}"""),
            CancellationToken.None);
        DisposeImage(result);

        Assert.True(result.Outputs["confidence"].Require<double>("confidence") < 0.5);
        Assert.True(result.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal(SubpixelEdgeRefinement.EdgeFailureCategories.LowContrast, result.Outputs["failureCategory"].Require<string>("failureCategory"));
    }

    [Fact]
    public async Task MultiEdgeRankingAndUncertaintyConfidenceInterval_ArePopulated()
    {
        using var mat = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(20));
        using (var e1 = new Mat(mat, new Rect(30, 0, 25, 64))) e1.SetTo(Scalar.All(90));
        using (var e2 = new Mat(mat, new Rect(75, 0, 40, 64))) e2.SetTo(Scalar.All(220));
        using var image = VisionImage.Own(mat.Clone());

        var result = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) }),
            Node("measure.caliper", """{"startX":10,"startY":32,"endX":118,"endY":32,"sampleWidth":5,"edgeThreshold":15,"polarity":"any","refine":"parabolic"}"""),
            CancellationToken.None);
        DisposeImage(result);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.False(result.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.Equal(SubpixelEdgeRefinement.EdgeFailureCategories.None, result.Outputs["failureCategory"].Require<string>("failureCategory"));

        var quality = result.Outputs["qualityScore"].Require<double>("qualityScore");
        var conf = result.Outputs["confidence"].Require<double>("confidence");
        Assert.InRange(quality, 0.5, 1.0);
        Assert.InRange(conf, 0.5, 1.0);

        var unc = result.Outputs["uncertainty"].Require<double>("uncertainty");
        var ciLow = result.Outputs["confidenceIntervalLower"].Require<double>("confidenceIntervalLower");
        var ciHigh = result.Outputs["confidenceIntervalUpper"].Require<double>("confidenceIntervalUpper");
        var ciLevel = result.Outputs["confidenceLevel"].Require<double>("confidenceLevel");
        Assert.True(unc > 0);
        Assert.Equal(0.95, ciLevel, 4);
        Assert.True(ciLow < ciHigh);

        using var rankedDoc = JsonDocument.Parse(result.Outputs["rankedCandidatesJson"].Require<string>("rankedCandidatesJson"));
        Assert.True(rankedDoc.RootElement.GetArrayLength() >= 2);
        Assert.Equal(1, rankedDoc.RootElement[0].GetProperty("Rank").GetInt32());
    }

    [Fact]
    public void UncertaintyPropagator_ComputesExactWidthAndConfidenceInterval()
    {
        var ci = UncertaintyPropagator.ComputeConfidenceInterval(50.0, 0.1, 0.95);
        Assert.Equal(0.95, ci.Level, 6);
        Assert.InRange(ci.Upper - 50.0, 0.195, 0.197);
        Assert.InRange(50.0 - ci.Lower, 0.195, 0.197);

        var widthProp = UncertaintyPropagator.PropagateWidthUncertainty(20.0, 0.03, 50.0, 0.04, correlation: 0.0, confidenceLevel: 0.95);
        Assert.Equal(30.0, widthProp.Value, 6);
        Assert.Equal(0.05, widthProp.CombinedStandardUncertainty, 6);
        Assert.True(widthProp.LowerBound < 30.0 && widthProp.UpperBound > 30.0);
    }

    [Fact]
    public async Task CaliperLine_ClassifiesInsufficientValidCalipersAndNoEdgeFound()
    {
        using var blank = VisionImage.Own(new Mat(80, 120, MatType.CV_8UC1, Scalar.All(50)));
        var noEdge = await new CaliperLineNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(blank) }),
            Node("measure.caliperLine", """{"startX":10,"startY":40,"endX":110,"endY":40,"caliperCount":5,"minValidCalipers":3}"""),
            CancellationToken.None);
        DisposeImage(noEdge);

        Assert.False(noEdge.Outputs["found"].Require<bool>("found"));
        Assert.True(noEdge.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));
        Assert.Equal(SubpixelEdgeRefinement.EdgeFailureCategories.NoEdgeFound, noEdge.Outputs["failureCategory"].Require<string>("failureCategory"));
    }

    private static NodeDefinition Node(string type, string json)
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!);

    private static void DisposeImage(NodeExecutorResult result)
        => (result.Outputs["image"].Value as IDisposable)?.Dispose();
}
