using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class MultiFrameSuperResolutionTests
{
    private static Mat CreateHighResPattern(int hrSize, int seed)
    {
        var rng = new Random(seed);
        var mat = new Mat(hrSize, hrSize, MatType.CV_8UC1);
        for (var y = 0; y < hrSize; y++)
        {
            for (var x = 0; x < hrSize; x++)
            {
                var stripe = 128.0 + 70.0 * Math.Sin(x * 0.45 + y * 0.25) + 30.0 * Math.Cos(x * 0.8 - y * 0.6);
                mat.Set(y, x, (byte)Math.Clamp(Math.Round(stripe + rng.Next(-2, 3)), 0, 255));
            }
        }
        return mat;
    }

    private static double ComputePsnr(Mat gt, Mat pred, int border = 6)
    {
        double mse = 0;
        long count = 0;
        for (var y = border; y < gt.Rows - border; y++)
        {
            for (var x = border; x < gt.Cols - border; x++)
            {
                var d = gt.At<byte>(y, x) - pred.At<byte>(y, x);
                mse += d * d;
                count++;
            }
        }
        mse /= count;
        return mse < 1e-9 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static NodeDefinition BuildNode(Dictionary<string, object?> parameters) =>
        new("sr1", "image.multiFrameSuperResolution", null, null,
            parameters.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value)));

    [Fact]
    public async Task L01_30Samples_FourPhaseDownsampled_MedianPsnrGainAtLeast1dBOverBicubic()
    {
        var gains = new List<double>();
        var shifts = new (double Dx, double Dy)[] { (0, 0), (0.5, 0), (0, 0.5), (0.5, 0.5) };
        var shiftsJson = JsonSerializer.Serialize(shifts.Select(s => new { dx = s.Dx, dy = s.Dy }));

        for (var sample = 0; sample < 30; sample++)
        {
            using var hrGt = CreateHighResPattern(96, 1000 + sample);
            using var blurred = new Mat();
            Cv2.GaussianBlur(hrGt, blurred, new Size(3, 3), 0.6);

            var images = new Dictionary<string, IVisionImage>();
            var frames = new Dictionary<string, VisionFrameSetFrameInfo>();
            var owned = new List<VisionImage>();
            try
            {
                for (var k = 0; k < 4; k++)
                {
                    var ox = (int)Math.Round(shifts[k].Dx * 2);
                    var oy = (int)Math.Round(shifts[k].Dy * 2);
                    using var lr = new Mat(48, 48, MatType.CV_8UC1);
                    for (var y = 0; y < 48; y++)
                        for (var x = 0; x < 48; x++)
                            lr.Set(y, x, blurred.At<byte>(Math.Min(95, y * 2 + oy), Math.Min(95, x * 2 + ox)));

                    var img = VisionImage.Own(lr.Clone());
                    owned.Add(img);
                    var key = $"F{k}";
                    images[key] = img;
                    frames[key] = new VisionFrameSetFrameInfo(key, k + 1, DateTimeOffset.UtcNow, null, null, "Mono8");
                }

                using var bicubic = new Mat();
                Cv2.Resize(((VisionImage)images["F0"]).Mat, bicubic, new Size(96, 96), 0, 0, InterpolationFlags.Cubic);
                var psnrBicubic = ComputePsnr(hrGt, bicubic);

                var fs = new VisionFrameSet("sr", "host", 0, true, images, frames);
                var node = BuildNode(new() { ["transformsJson"] = shiftsJson, ["maxIterations"] = 6 });
                var res = await new MultiFrameSuperResolutionNode().ExecuteAsync(
                    new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                    node, CancellationToken.None);

                Assert.False(res.Outputs["degraded"].Require<bool>("degraded"));
                using var srOut = res.Outputs["image"].Require<VisionImage>("image");
                var psnrSr = ComputePsnr(hrGt, srOut.Mat);
                gains.Add(psnrSr - psnrBicubic);
            }
            finally { foreach (var img in owned) img.Dispose(); }
        }

        gains.Sort();
        var medianGain = gains[gains.Count / 2];
        Assert.True(medianGain >= 1.0, $"L01 median PSNR gain={medianGain:F3} dB < 1.0 dB");
    }

    [Fact]
    public async Task L02_RepeatedIdenticalFrame_MarkedDegraded()
    {
        using var lr = CreateHighResPattern(48, 42);
        var images = new Dictionary<string, IVisionImage>();
        var frames = new Dictionary<string, VisionFrameSetFrameInfo>();
        var owned = new List<VisionImage>();
        try
        {
            for (var k = 0; k < 4; k++)
            {
                var img = VisionImage.Own(lr.Clone());
                owned.Add(img);
                var key = $"F{k}";
                images[key] = img;
                frames[key] = new VisionFrameSetFrameInfo(key, k + 1, DateTimeOffset.UtcNow, null, null, "Mono8");
            }
            var fs = new VisionFrameSet("sr", "host", 0, true, images, frames);
            var node = BuildNode(new());
            var res = await new MultiFrameSuperResolutionNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                node, CancellationToken.None);

            Assert.True(res.Outputs["degraded"].Require<bool>("degraded"));
            Assert.Equal("insufficient-subpixel-phase", res.Outputs["degradeReason"].Require<string>("degradeReason"));
        }
        finally { foreach (var img in owned) img.Dispose(); }
    }

    [Fact]
    public async Task L03_L04_MovingObjectAndBudgetExceededRejected_CoordinateNoteEmitted()
    {
        var images = new Dictionary<string, IVisionImage>();
        var frames = new Dictionary<string, VisionFrameSetFrameInfo>();
        var owned = new List<VisionImage>();
        try
        {
            for (var k = 0; k < 4; k++)
            {
                using var mat = CreateHighResPattern(64, 55);
                if (k > 0) Cv2.Rectangle(mat, new Rect(10 + k * 8, 10, 28, 28), Scalar.All(255), -1); // moving object
                var img = VisionImage.Own(mat.Clone());
                owned.Add(img);
                var key = $"F{k}";
                images[key] = img;
                frames[key] = new VisionFrameSetFrameInfo(key, k + 1, DateTimeOffset.UtcNow, null, null, "Mono8");
            }
            var fs = new VisionFrameSet("sr", "host", 0, true, images, frames);

            // Budget exceeded throws
            var budgetNode = BuildNode(new() { ["maxPixelsBudget"] = 1000 });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new MultiFrameSuperResolutionNode().ExecuteAsync(
                    new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                    budgetNode, CancellationToken.None).AsTask());

            // Moving object rejected -> degraded
            var moveNode = BuildNode(new() { ["maxMotionOutlierRatio"] = 0.05 });
            var res = await new MultiFrameSuperResolutionNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                moveNode, CancellationToken.None);
            Assert.True(res.Outputs["degraded"].Require<bool>("degraded"));
            Assert.Contains("0.5x", res.Outputs["coordinateScaleNote"].Require<string>("coordinateScaleNote"));
        }
        finally { foreach (var img in owned) img.Dispose(); }
    }
}
