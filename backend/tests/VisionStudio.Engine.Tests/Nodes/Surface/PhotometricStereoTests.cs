using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class PhotometricStereoTests
{
    private static (VisionFrameSet FrameSet, List<VisionImage> Owned, string LightsJson) BuildLambertianSphere(int size = 128, bool duplicateLight = false, bool dropLastFrame = false)
    {
        var dirs = new (double Lx, double Ly, double Lz)[]
        {
            (0.4, 0.0, 0.9165),
            (-0.4, 0.0, 0.9165),
            (0.0, 0.4, 0.9165),
            (0.0, -0.4, 0.9165),
            (0.3, 0.3, 0.9055),
            duplicateLight ? (0.4, 0.0, 0.9165) : (-0.3, -0.3, 0.9055)
        };

        var images = new Dictionary<string, IVisionImage>();
        var frames = new Dictionary<string, VisionFrameSetFrameInfo>();
        var owned = new List<VisionImage>();
        var lights = new List<object>();

        var cx = size / 2.0;
        var cy = size / 2.0;
        var r = size * 0.36;

        for (var k = 0; k < dirs.Length; k++)
        {
            var key = $"L{k}";
            lights.Add(new { frameKey = key, lx = dirs[k].Lx, ly = dirs[k].Ly, lz = dirs[k].Lz, intensity = 1.0 });
            if (dropLastFrame && k == dirs.Length - 1) continue;

            using var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(0));
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var dx = (x - cx) / r;
                    var dy = (y - cy) / r;
                    var r2 = dx * dx + dy * dy;
                    if (r2 >= 0.92) continue; // exclude grazing silhouette
                    var nz = Math.Sqrt(1.0 - r2);
                    var dot = Math.Max(0.0, dx * dirs[k].Lx + dy * dirs[k].Ly + nz * dirs[k].Lz);
                    mat.Set(y, x, (byte)Math.Clamp(Math.Round(200.0 * dot), 0, 255));
                }
            }
            var img = VisionImage.Own(mat.Clone());
            owned.Add(img);
            images[key] = img;
            frames[key] = new VisionFrameSetFrameInfo(key, k + 1, DateTimeOffset.UtcNow, null, null, "Mono8");
        }

        var fs = new VisionFrameSet("ps", "host", 0, true, images, frames);
        return (fs, owned, JsonSerializer.Serialize(lights));
    }

    private static NodeDefinition BuildNode(Dictionary<string, object?> parameters) =>
        new("ps1", "surface.photometricStereo", null, null,
            parameters.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value)));

    [Fact]
    public async Task G01_LambertianSphere6Lights_MedianUnder1Deg_P95Under3Deg_ValidOver95Pct()
    {
        var (fs, owned, lightsJson) = BuildLambertianSphere(128);
        try
        {
            var node = BuildNode(new() { ["lightsJson"] = lightsJson, ["saturationThreshold"] = 250.0, ["shadowThreshold"] = 5.0 });
            var res = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                node, CancellationToken.None);

            using var nx = res.Outputs["normalX"].Require<VisionImage>("normalX");
            using var ny = res.Outputs["normalY"].Require<VisionImage>("normalY");
            using var nz = res.Outputs["normalZ"].Require<VisionImage>("normalZ");
            using var vm = res.Outputs["validMask"].Require<VisionImage>("validMask");

            var errs = new List<double>();
            var spherePixels = 0;
            var validSpherePixels = 0;
            var cx = 64.0; var cy = 64.0; var r = 128.0 * 0.36;

            for (var y = 0; y < 128; y++)
            {
                for (var x = 0; x < 128; x++)
                {
                    var dx = (x - cx) / r;
                    var dy = (y - cy) / r;
                    var r2 = dx * dx + dy * dy;
                    if (r2 >= 0.85) continue; // interior of sphere
                    spherePixels++;
                    if (vm.Mat.At<byte>(y, x) == 0) continue;
                    validSpherePixels++;

                    var gz = Math.Sqrt(1.0 - r2);
                    var dot = Math.Clamp(dx * nx.Mat.At<float>(y, x) + dy * ny.Mat.At<float>(y, x) + gz * nz.Mat.At<float>(y, x), -1.0, 1.0);
                    errs.Add(Math.Acos(dot) * 180.0 / Math.PI);
                }
            }

            errs.Sort();
            var medianDeg = errs[errs.Count / 2];
            var p95Deg = errs[(int)Math.Floor((errs.Count - 1) * 0.95)];
            var validRate = (double)validSpherePixels / spherePixels;

            Assert.True(validRate >= 0.95, $"G01 validRate={validRate}");
            Assert.True(medianDeg <= 1.0, $"G01 medianDeg={medianDeg}");
            Assert.True(p95Deg <= 3.0, $"G01 p95Deg={p95Deg}");
        }
        finally
        {
            foreach (var img in owned) img.Dispose();
        }
    }

    [Fact]
    public async Task G02_DuplicateLightOrMissingFrame_RejectedExplicitly()
    {
        var (fsDup, ownedDup, lightsDup) = BuildLambertianSphere(64, duplicateLight: true);
        try
        {
            var node = BuildNode(new() { ["lightsJson"] = lightsDup });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new PhotometricStereoNode().ExecuteAsync(
                    new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fsDup) }),
                    node, CancellationToken.None).AsTask());
        }
        finally { foreach (var img in ownedDup) img.Dispose(); }

        var (fsMiss, ownedMiss, lightsMiss) = BuildLambertianSphere(64, dropLastFrame: true);
        try
        {
            var node = BuildNode(new() { ["lightsJson"] = lightsMiss });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new PhotometricStereoNode().ExecuteAsync(
                    new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fsMiss) }),
                    node, CancellationToken.None).AsTask());
        }
        finally { foreach (var img in ownedMiss) img.Dispose(); }
    }

    [Fact]
    public async Task G03_Repeatability30Runs_NoHeightMmOutput()
    {
        var (fs, owned, lightsJson) = BuildLambertianSphere(64);
        try
        {
            var node = BuildNode(new() { ["lightsJson"] = lightsJson });
            var validRatios = new List<double>();
            for (var i = 0; i < 30; i++)
            {
                var res = await new PhotometricStereoNode().ExecuteAsync(
                    new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                    node, CancellationToken.None);
                validRatios.Add(res.Outputs["validRatio"].Require<double>("validRatio"));
                Assert.False(res.Outputs.ContainsKey("heightMm"));
                Assert.Contains("\"heightCalibrated\":false", res.Outputs["diagnostics"].Require<string>("diagnostics"));
            }
            Assert.Equal(validRatios.Min(), validRatios.Max(), 12);
        }
        finally { foreach (var img in owned) img.Dispose(); }
    }
}
