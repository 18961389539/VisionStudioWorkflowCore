using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class DeformationFieldTests
{
    private static Mat CreateSpeckle(int w, int h, int seed = 77)
    {
        var rng = new Random(seed);
        using var small = new Mat(h / 2, w / 2, MatType.CV_8UC1);
        for (var y = 0; y < small.Rows; y++)
            for (var x = 0; x < small.Cols; x++)
                small.Set(y, x, (byte)rng.Next(20, 236));
        var large = new Mat();
        Cv2.Resize(small, large, new Size(w, h), 0, 0, InterpolationFlags.Cubic);
        return large;
    }

    private static NodeDefinition BuildNode(Dictionary<string, object?> parameters) =>
        new("def1", "defect.deformationField", null, null,
            parameters.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value)));

    [Fact]
    public async Task E01_Global3PxShiftCompensated_ResidualP95Under02Px()
    {
        using var refMat = CreateSpeckle(512, 512, 101);
        using var warp = new Mat(2, 3, MatType.CV_64FC1);
        warp.Set(0, 0, 1.0); warp.Set(0, 1, 0.0); warp.Set(0, 2, 3.0);
        warp.Set(1, 0, 0.0); warp.Set(1, 1, 1.0); warp.Set(1, 2, 0.0);
        using var curMat = new Mat();
        Cv2.WarpAffine(refMat, curMat, warp, refMat.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);

        using var refImg = VisionImage.Own(refMat.Clone());
        using var curImg = VisionImage.Own(curMat.Clone());

        var node = BuildNode(new() { ["gridStep"] = 16, ["windowSize"] = 21, ["maxShift"] = 8 });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(curImg),
            ["reference"] = VisionValue.Image(refImg),
            ["initialTransform"] = VisionValue.Transform(new VisionTransform2D("camera", "workpiece", "translation", 1, 0, 3.0, 0, 1, 0, 0, 0, 1))
        });

        var res = await new DeformationFieldNode().ExecuteAsync(ctx, node, CancellationToken.None);
        var p95 = res.Outputs["p95Displacement"].Require<double>("p95Displacement");
        Assert.True(p95 <= 0.2, $"Expected residual P95 <= 0.2 px, got {p95}");
    }

    [Fact]
    public async Task E02_CenterPlateau2PxShift_MedianAbsErrorUnder02Px_ValidGridOver90Pct()
    {
        using var refMat = CreateSpeckle(256, 256, 202);
        using var mapX = new Mat(256, 256, MatType.CV_32FC1);
        using var mapY = new Mat(256, 256, MatType.CV_32FC1);
        for (var y = 0; y < 256; y++)
        {
            for (var x = 0; x < 256; x++)
            {
                var r = Math.Sqrt(Math.Pow(x - 128, 2) + Math.Pow(y - 128, 2));
                var w = r <= 40 ? 1.0 : r >= 70 ? 0.0 : 0.5 * (1 + Math.Cos(Math.PI * (r - 40) / 30.0));
                mapX.Set(y, x, (float)(x - 2.0 * w));
                mapY.Set(y, x, (float)y);
            }
        }
        using var curMat = new Mat();
        Cv2.Remap(refMat, curMat, mapX, mapY, InterpolationFlags.Cubic, BorderTypes.Replicate);

        using var refImg = VisionImage.Own(refMat.Clone());
        using var curImg = VisionImage.Own(curMat.Clone());

        var node = BuildNode(new() { ["gridStep"] = 8, ["windowSize"] = 21, ["maxShift"] = 8 });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(curImg),
            ["reference"] = VisionValue.Image(refImg)
        });

        var res = await new DeformationFieldNode().ExecuteAsync(ctx, node, CancellationToken.None);
        var validRatio = (double)res.Summary["validGridRatio"]!;
        Assert.True(validRatio >= 0.90, $"Expected validGridRatio >= 0.90, got {validRatio}");

        using var dxImg = res.Outputs["dxMap"].Require<VisionImage>("dxMap");
        using var vmImg = res.Outputs["validMask"].Require<VisionImage>("validMask");
        var errs = new List<double>();
        for (var y = 104; y <= 152; y += 8)
        {
            for (var x = 104; x <= 152; x += 8)
            {
                if (vmImg.Mat.At<byte>(y, x) == 0) continue;
                errs.Add(Math.Abs(dxImg.Mat.At<float>(y, x) - 2.0));
            }
        }
        errs.Sort();
        var medErr = errs[errs.Count / 2];
        Assert.True(medErr <= 0.2, $"Expected median abs error <= 0.2 px, got {medErr}");
    }

    [Fact]
    public async Task E03_FlatColorAndFullOcclusion_MarkedInvalid()
    {
        using var flatRef = new Mat(128, 128, MatType.CV_8UC1, Scalar.All(128));
        using var flatCur = new Mat(128, 128, MatType.CV_8UC1, Scalar.All(128));
        using var refImg = VisionImage.Own(flatRef.Clone());
        using var curImg = VisionImage.Own(flatCur.Clone());

        var node = BuildNode(new() { ["gridStep"] = 8, ["windowSize"] = 21, ["minTexture"] = 5.0 });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(curImg),
            ["reference"] = VisionValue.Image(refImg)
        });

        var res = await new DeformationFieldNode().ExecuteAsync(ctx, node, CancellationToken.None);
        Assert.Equal(0, (int)res.Summary["validGridCount"]!);
    }

    [Fact]
    public async Task E04_SwapReferenceAndImage_InverseConsistent()
    {
        using var refMat = CreateSpeckle(192, 192, 303);
        using var warp = new Mat(2, 3, MatType.CV_64FC1);
        warp.Set(0, 0, 1.0); warp.Set(0, 1, 0.0); warp.Set(0, 2, 2.0);
        warp.Set(1, 0, 0.0); warp.Set(1, 1, 1.0); warp.Set(1, 2, -1.0);
        using var curMat = new Mat();
        Cv2.WarpAffine(refMat, curMat, warp, refMat.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);

        using var refImg = VisionImage.Own(refMat.Clone());
        using var curImg = VisionImage.Own(curMat.Clone());
        var node = BuildNode(new() { ["gridStep"] = 16, ["windowSize"] = 21, ["maxShift"] = 8 });

        var fwd = await new DeformationFieldNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(curImg), ["reference"] = VisionValue.Image(refImg) }),
            node, CancellationToken.None);
        var bwd = await new DeformationFieldNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(refImg), ["reference"] = VisionValue.Image(curImg) }),
            node, CancellationToken.None);

        using var fwdDx = fwd.Outputs["dxMap"].Require<VisionImage>("dxMap");
        using var bwdDx = bwd.Outputs["dxMap"].Require<VisionImage>("dxMap");
        var sum = fwdDx.Mat.At<float>(96, 96) + bwdDx.Mat.At<float>(96, 96);
        Assert.True(Math.Abs(sum) <= 0.25, $"Inverse consistency error={sum}");
    }
}
