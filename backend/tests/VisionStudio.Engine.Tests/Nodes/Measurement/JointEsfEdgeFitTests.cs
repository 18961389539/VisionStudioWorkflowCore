using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.OpenCv.Measurement;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class JointEsfEdgeFitTests
{
    private static Mat CreateSyntheticEsfImage(int w, int h, double x1, double x2, double sigma, double contrast, bool bright, double noiseSigma, int seed)
    {
        var rng = new Random(seed);
        var mat = new Mat(h, w, MatType.CV_8UC1);
        var bg = bright ? 50.0 : 200.0;
        var amp = bright ? contrast : -contrast;
        var invSqrt2Sigma = 1.0 / (Math.Sqrt(2.0) * sigma);

        for (var x = 0; x < w; x++)
        {
            var e = 0.5 * (JointEsfEdgeFitter.Erf((x - x1) * invSqrt2Sigma) - JointEsfEdgeFitter.Erf((x - x2) * invSqrt2Sigma));
            var baseVal = bg + amp * e;
            for (var y = 0; y < h; y++)
            {
                // Box-Muller Gaussian noise
                var u1 = 1.0 - rng.NextDouble();
                var u2 = 1.0 - rng.NextDouble();
                var n = noiseSigma * Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
                mat.Set(y, x, (byte)Math.Clamp(Math.Round(baseVal + n), 0, 255));
            }
        }
        return mat;
    }

    private static NodeDefinition BuildCaliperNode(Dictionary<string, object?> parameters) =>
        new("cw1", "measure.caliperWidth", null, null,
            parameters.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value)));

    [Fact]
    public async Task M01_BrightBarsAndDarkSlots_Widths2_3_5_10_20Phases_MaeUnder01Px_ValidOver95Pct()
    {
        var widths = new[] { 2.0, 3.0, 5.0, 10.0 };
        var total = 0;
        var valid = 0;
        var errors = new List<double>();
        var seed = 500;

        foreach (var bright in new[] { true, false })
        {
            foreach (var width in widths)
            {
                for (var phaseIdx = 0; phaseIdx < 20; phaseIdx++)
                {
                    total++;
                    var phase = phaseIdx / 20.0;
                    var x1 = 25.0 + phase;
                    var x2 = x1 + width;
                    using var mat = CreateSyntheticEsfImage(64, 32, x1, x2, sigma: 0.6, contrast: 150.0, bright: bright, noiseSigma: 1.0, seed: seed++);
                    using var img = VisionImage.Own(mat.Clone());

                    var node = BuildCaliperNode(new()
                    {
                        ["startX"] = 5.0,
                        ["startY"] = 16.0,
                        ["endX"] = 58.0,
                        ["endY"] = 16.0,
                        ["sampleWidth"] = 9,
                        ["edgeThreshold"] = 10.0,
                        ["polarity"] = bright ? "bright" : "dark",
                        ["edgeFitMode"] = "jointESF"
                    });
                    var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(img)
                    });

                    var res = await new CaliperWidthNode().ExecuteAsync(ctx, node, CancellationToken.None);
                    if (res.Outputs["found"].Require<bool>("found"))
                    {
                        valid++;
                        var measured = res.Outputs["width"].Require<double>("width");
                        errors.Add(Math.Abs(measured - width));
                    }
                }
            }
        }

        var validRate = (double)valid / total;
        var mae = errors.Average();
        var maxErr = errors.Max();
        Assert.True(validRate >= 0.95, $"M01 validRate={validRate} < 0.95 (failed={total - valid})");
        Assert.True(mae <= 0.1, $"M01 MAE={mae} > 0.1 px (maxErr={maxErr})");
    }

    [Fact]
    public async Task M02_EdgesAcrossMaskBreak_PairingForbidden()
    {
        using var mat = CreateSyntheticEsfImage(64, 32, 15.0, 42.0, sigma: 0.6, contrast: 150.0, bright: true, noiseSigma: 0.5, seed: 11);
        using var img = VisionImage.Own(mat.Clone());

        // Brush ROI with a wide gap in the middle [19..38] -> splits profile into two segments
        var roi = new VisionRoi(
            VisionRoiType.Brush,
            Strokes:
            [
                new VisionRoiBrushStroke(VisionRoiStrokeMode.Add, 4, [new VisionRoiPoint(5, 16), new VisionRoiPoint(17, 16)]),
                new VisionRoiBrushStroke(VisionRoiStrokeMode.Add, 4, [new VisionRoiPoint(40, 16), new VisionRoiPoint(58, 16)])
            ]);

        var node = BuildCaliperNode(new()
        {
            ["startX"] = 5.0,
            ["startY"] = 16.0,
            ["endX"] = 58.0,
            ["endY"] = 16.0,
            ["edgeThreshold"] = 10.0,
            ["polarity"] = "bright",
            ["edgeFitMode"] = "jointESF"
        });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(img),
            ["roi"] = VisionValue.Roi(roi)
        });

        var res = await new CaliperWidthNode().ExecuteAsync(ctx, node, CancellationToken.None);
        Assert.False(res.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task M03_LegacyRecipeReplay_MatchesExistingBehavior()
    {
        using var mat = CreateSyntheticEsfImage(64, 32, 20.0, 30.0, sigma: 0.8, contrast: 150.0, bright: true, noiseSigma: 0.0, seed: 12);
        using var img = VisionImage.Own(mat.Clone());

        var legacyDefaultNode = BuildCaliperNode(new()
        {
            ["startX"] = 5.0,
            ["startY"] = 16.0,
            ["endX"] = 58.0,
            ["endY"] = 16.0,
            ["edgeThreshold"] = 10.0,
            ["polarity"] = "bright"
        });
        var explicitLegacyNode = BuildCaliperNode(new()
        {
            ["startX"] = 5.0,
            ["startY"] = 16.0,
            ["endX"] = 58.0,
            ["endY"] = 16.0,
            ["edgeThreshold"] = 10.0,
            ["polarity"] = "bright",
            ["edgeFitMode"] = "legacy"
        });

        var r1 = await new CaliperWidthNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) }),
            legacyDefaultNode, CancellationToken.None);
        var r2 = await new CaliperWidthNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) }),
            explicitLegacyNode, CancellationToken.None);

        Assert.Equal(r1.Outputs["found"].Require<bool>("found"), r2.Outputs["found"].Require<bool>("found"));
        Assert.Equal(r1.Outputs["width"].Require<double>("width"), r2.Outputs["width"].Require<double>("width"), 12);
        Assert.Equal("legacy", r1.Outputs["edgeFitModeUsed"].Require<string>("edgeFitModeUsed"));
    }

    [Fact]
    public async Task M04_ForcedIterationExhaustion_NeverMarksJointFitSucceeded()
    {
        using var mat = CreateSyntheticEsfImage(64, 32, 20.0, 25.0, sigma: 0.6, contrast: 150.0, bright: true, noiseSigma: 1.0, seed: 13);
        using var img = VisionImage.Own(mat.Clone());

        var node = BuildCaliperNode(new()
        {
            ["startX"] = 5.0,
            ["startY"] = 16.0,
            ["endX"] = 58.0,
            ["endY"] = 16.0,
            ["edgeThreshold"] = 10.0,
            ["polarity"] = "bright",
            ["edgeFitMode"] = "jointESF",
            ["maxJointFitIterations"] = 1
        });

        var res = await new CaliperWidthNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) }),
            node, CancellationToken.None);

        Assert.False(res.Outputs["found"].Require<bool>("found"));
        Assert.True(res.Outputs["edgeFitDegraded"].Require<bool>("edgeFitDegraded"));
        Assert.Equal("joint-esf-iterations-exhausted", res.Outputs["edgeFitReason"].Require<string>("edgeFitReason"));
    }
}
