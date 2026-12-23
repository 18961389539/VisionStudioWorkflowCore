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

    private static (VisionFrameSet FrameSet, List<VisionImage> Owned, string LightsJson) BuildHighBitSphere(
        int bits, double albedoScale, bool highAligned, string? alignmentMetadata = null)
    {
        const int size = 128;
        var dirs = new (double Lx, double Ly, double Lz)[]
        {
            (0.4, 0.0, 0.9165),
            (-0.4, 0.0, 0.9165),
            (0.0, 0.4, 0.9165),
            (0.0, -0.4, 0.9165),
            (0.3, 0.3, 0.9055),
            (-0.3, -0.3, 0.9055)
        };
        var images = new Dictionary<string, IVisionImage>();
        var frames = new Dictionary<string, VisionFrameSetFrameInfo>();
        var owned = new List<VisionImage>();
        var lights = new List<object>();
        var cx = size / 2.0;
        var cy = size / 2.0;
        var r = size * 0.36;
        var fullScale = (1 << bits) - 1;
        var shift = 16 - bits;

        for (var k = 0; k < dirs.Length; k++)
        {
            var key = $"L{k}";
            lights.Add(new { frameKey = key, lx = dirs[k].Lx, ly = dirs[k].Ly, lz = dirs[k].Lz, intensity = 1.0 });
            using var mat = new Mat(size, size, MatType.CV_16UC1, Scalar.All(0));
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var dx = (x - cx) / r;
                    var dy = (y - cy) / r;
                    var r2 = dx * dx + dy * dy;
                    if (r2 >= 0.92) continue;
                    var nz = Math.Sqrt(1.0 - r2);
                    var dot = Math.Max(0.0, dx * dirs[k].Lx + dy * dirs[k].Ly + nz * dirs[k].Lz);
                    var raw = (int)Math.Clamp(Math.Round(albedoScale * dot), 0, fullScale);
                    var stored = highAligned ? raw << shift : raw;
                    mat.Set(y, x, (ushort)stored);
                }
            }
            var img = VisionImage.Own(mat.Clone());
            if (alignmentMetadata is not null)
                img.SetMetadata(new Dictionary<string, string> { ["uint16Alignment"] = alignmentMetadata });
            owned.Add(img);
            images[key] = img;
            frames[key] = new VisionFrameSetFrameInfo(key, k + 1, DateTimeOffset.UtcNow, null, null, $"Mono{bits}");
        }

        return (new VisionFrameSet("ps-high-bit", "host", 0, true, images, frames), owned, JsonSerializer.Serialize(lights));
    }

    private static void InjectSpecularHighlight(VisionFrameSet frameSet, int lightIndex, int delta = 90)
    {
        var image = (VisionImage)frameSet.Images[$"L{lightIndex}"];
        for (var y = 50; y < 70; y++)
        for (var x = 50; x < 70; x++)
        {
            var value = image.Mat.At<byte>(y, x);
            if (value > 10) image.Mat.Set(y, x, (byte)Math.Min(240, value + delta));
        }
    }

    private static (int Count, double MeanDeg, double P95Deg) MeasureSpherePatch(
        Mat nx, Mat ny, Mat nz, Mat validMask)
    {
        var errors = new List<double>();
        const double cx = 64.0;
        const double cy = 64.0;
        const double r = 128.0 * 0.36;
        for (var y = 50; y < 70; y++)
        {
            for (var x = 50; x < 70; x++)
            {
                if (validMask.At<byte>(y, x) == 0) continue;
                var dx = (x - cx) / r;
                var dy = (y - cy) / r;
                var gz = Math.Sqrt(Math.Max(0.0, 1.0 - dx * dx - dy * dy));
                var dot = Math.Clamp(
                    dx * nx.At<float>(y, x) + dy * ny.At<float>(y, x) + gz * nz.At<float>(y, x),
                    -1.0, 1.0);
                errors.Add(Math.Acos(dot) * 180.0 / Math.PI);
            }
        }
        if (errors.Count == 0) return (0, double.PositiveInfinity, double.PositiveInfinity);
        errors.Sort();
        var p95 = errors[(int)Math.Floor((errors.Count - 1) * 0.95)];
        return (errors.Count, errors.Average(), p95);
    }

    private static (int Count, int SpherePixels, double MeanDeg, double P95Deg) MeasureSphereInterior(
        Mat nx, Mat ny, Mat nz, Mat validMask)
    {
        var errors = new List<double>();
        var spherePixels = 0;
        const double cx = 64.0;
        const double cy = 64.0;
        const double r = 128.0 * 0.36;
        for (var y = 0; y < 128; y++)
        {
            for (var x = 0; x < 128; x++)
            {
                var dx = (x - cx) / r;
                var dy = (y - cy) / r;
                var r2 = dx * dx + dy * dy;
                if (r2 >= 0.85) continue;
                spherePixels++;
                if (validMask.At<byte>(y, x) == 0) continue;
                var gz = Math.Sqrt(1.0 - r2);
                var dot = Math.Clamp(
                    dx * nx.At<float>(y, x) + dy * ny.At<float>(y, x) + gz * nz.At<float>(y, x),
                    -1.0, 1.0);
                errors.Add(Math.Acos(dot) * 180.0 / Math.PI);
            }
        }
        if (errors.Count == 0) return (0, spherePixels, double.PositiveInfinity, double.PositiveInfinity);
        errors.Sort();
        var p95 = errors[(int)Math.Floor((errors.Count - 1) * 0.95)];
        return (errors.Count, spherePixels, errors.Average(), p95);
    }

    private static double ReadDiagnosticDouble(NodeExecutorResult result, string property)
    {
        using var doc = JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics"));
        return doc.RootElement.GetProperty(property).GetDouble();
    }

    private static string ReadDiagnosticString(NodeExecutorResult result, string property)
    {
        using var doc = JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics"));
        return doc.RootElement.GetProperty(property).GetString() ?? "";
    }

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

    [Theory]
    [InlineData(10, 1023.0)]
    [InlineData(12, 4095.0)]
    [InlineData(16, 65535.0)]
    public async Task G04_HighBitDepth_10_12_16Bit_AutoScalesThresholds_MeanErrorUnder2Deg(int bits, double maxVal)
    {
        const int size = 128;
        var dirs = new (double Lx, double Ly, double Lz)[]
        {
            (0.4, 0.0, 0.9165),
            (-0.4, 0.0, 0.9165),
            (0.0, 0.4, 0.9165),
            (0.0, -0.4, 0.9165),
            (0.3, 0.3, 0.9055),
            (-0.3, -0.3, 0.9055)
        };

        var images = new Dictionary<string, IVisionImage>();
        var frames = new Dictionary<string, VisionFrameSetFrameInfo>();
        var owned = new List<VisionImage>();
        var lights = new List<object>();

        var cx = size / 2.0;
        var cy = size / 2.0;
        var r = size * 0.36;
        var albedoScale = maxVal * 0.78; // ~200/255 of full range

        try
        {
            for (var k = 0; k < dirs.Length; k++)
            {
                var key = $"L{k}";
                lights.Add(new { frameKey = key, lx = dirs[k].Lx, ly = dirs[k].Ly, lz = dirs[k].Lz, intensity = 1.0 });

                using var mat = new Mat(size, size, MatType.CV_16UC1, Scalar.All(0));
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        var dx = (x - cx) / r;
                        var dy = (y - cy) / r;
                        var r2 = dx * dx + dy * dy;
                        if (r2 >= 0.92) continue;
                        var normalZ = Math.Sqrt(1.0 - r2);
                        var dot = Math.Max(0.0, dx * dirs[k].Lx + dy * dirs[k].Ly + normalZ * dirs[k].Lz);
                        var val = (ushort)Math.Clamp(Math.Round(albedoScale * dot), 0, maxVal);
                        mat.Set(y, x, val);
                    }
                }
                var img = VisionImage.Own(mat.Clone());
                owned.Add(img);
                images[key] = img;
                frames[key] = new VisionFrameSetFrameInfo(key, k + 1, DateTimeOffset.UtcNow, null, null, $"Mono{bits}");
            }

            var fs = new VisionFrameSet("ps16", "host", 0, true, images, frames);
            // Use default 8-bit thresholds (250, 5) — auto-scaling must adapt to 10/12/16-bit
            var node = BuildNode(new() { ["lightsJson"] = JsonSerializer.Serialize(lights) });
            var res = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                node, CancellationToken.None);

            using var nx = res.Outputs["normalX"].Require<VisionImage>("normalX");
            using var ny = res.Outputs["normalY"].Require<VisionImage>("normalY");
            using var nz = res.Outputs["normalZ"].Require<VisionImage>("normalZ");
            using var vm = res.Outputs["validMask"].Require<VisionImage>("validMask");

            var sumErr = 0.0;
            var count = 0;
            var spherePixels = 0;
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var dx = (x - cx) / r;
                    var dy = (y - cy) / r;
                    var r2 = dx * dx + dy * dy;
                    if (r2 >= 0.85) continue;
                    spherePixels++;
                    if (vm.Mat.At<byte>(y, x) == 0) continue;
                    count++;
                    var gz = Math.Sqrt(1.0 - r2);
                    var dot = Math.Clamp(dx * nx.Mat.At<float>(y, x) + dy * ny.Mat.At<float>(y, x) + gz * nz.Mat.At<float>(y, x), -1.0, 1.0);
                    sumErr += Math.Acos(dot) * 180.0 / Math.PI;
                }
            }

            var validRate = (double)count / spherePixels;
            var meanErr = sumErr / Math.Max(1, count);
            Assert.True(validRate >= 0.95, $"{bits}-bit validRate={validRate}");
            Assert.True(meanErr <= 2.0, $"{bits}-bit meanErr={meanErr}");
        }
        finally
        {
            foreach (var img in owned) img.Dispose();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task G05_SpecularHighlights_RejectedAndSolvedRobustly(int highlightLight)
    {
        const int size = 128;
        var (fs, owned, lightsJson) = BuildLambertianSphere(size);
        try
        {
            // Inject strong non-saturated specular spike (+90, clamped < 245) in one light on a 20x20 patch.
            InjectSpecularHighlight(fs, highlightLight);

            var node = BuildNode(new() { ["lightsJson"] = lightsJson, ["maxResidual"] = 0.20 });
            var res = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                node, CancellationToken.None);

            using var nx = res.Outputs["normalX"].Require<VisionImage>("normalX");
            using var ny = res.Outputs["normalY"].Require<VisionImage>("normalY");
            using var nz = res.Outputs["normalZ"].Require<VisionImage>("normalZ");
            using var vm = res.Outputs["validMask"].Require<VisionImage>("validMask");

            var (count, meanErr, p95Err) = MeasureSpherePatch(nx.Mat, ny.Mat, nz.Mat, vm.Mat);
            Assert.True(count >= 350,
                $"Expected light L{highlightLight} specular patch to remain valid via outlier rejection, got {count}/400");
            Assert.True(meanErr <= 2.0, $"L{highlightLight} specular patch meanErr={meanErr}");
            Assert.True(p95Err <= 5.0, $"L{highlightLight} specular patch p95Err={p95Err}");
        }
        finally { foreach (var img in owned) img.Dispose(); }
    }

    [Fact]
    public async Task G05b_DualSpecularHighlights_AreRejectedAndSolvedRobustly()
    {
        var (fs, owned, lightsJson) = BuildLambertianSphere(128);
        try
        {
            InjectSpecularHighlight(fs, 0);
            InjectSpecularHighlight(fs, 3);
            var node = BuildNode(new() { ["lightsJson"] = lightsJson, ["maxResidual"] = 0.20 });
            var res = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                node, CancellationToken.None);

            using var nx = res.Outputs["normalX"].Require<VisionImage>("normalX");
            using var ny = res.Outputs["normalY"].Require<VisionImage>("normalY");
            using var nz = res.Outputs["normalZ"].Require<VisionImage>("normalZ");
            using var vm = res.Outputs["validMask"].Require<VisionImage>("validMask");
            var (count, meanErr, p95Err) = MeasureSpherePatch(nx.Mat, ny.Mat, nz.Mat, vm.Mat);

            Assert.True(count >= 350, $"Expected dual-specular patch to remain valid, got {count}/400");
            Assert.True(meanErr <= 2.0, $"Dual-specular count={count} meanErr={meanErr} p95Err={p95Err}");
            Assert.True(p95Err <= 5.0, $"Dual-specular count={count} meanErr={meanErr} p95Err={p95Err}");
        }
        finally { foreach (var img in owned) img.Dispose(); }
    }

    [Fact]
    public async Task G05c_ShadowedDirection_IsRecoveredWithoutFalseOutlierRemoval()
    {
        var (fs, owned, lightsJson) = BuildLambertianSphere(128);
        try
        {
            var shadowed = ((VisionImage)fs.Images["L2"]).Mat;
            for (var y = 50; y < 70; y++)
            for (var x = 50; x < 70; x++)
                shadowed.Set(y, x, (byte)0);

            var node = BuildNode(new() { ["lightsJson"] = lightsJson, ["maxResidual"] = 0.20 });
            var res = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                node, CancellationToken.None);

            using var nx = res.Outputs["normalX"].Require<VisionImage>("normalX");
            using var ny = res.Outputs["normalY"].Require<VisionImage>("normalY");
            using var nz = res.Outputs["normalZ"].Require<VisionImage>("normalZ");
            using var vm = res.Outputs["validMask"].Require<VisionImage>("validMask");
            var (count, meanErr, p95Err) = MeasureSpherePatch(nx.Mat, ny.Mat, nz.Mat, vm.Mat);

            Assert.True(count >= 350, $"Expected shadowed patch to remain valid, got {count}/400");
            Assert.True(meanErr <= 2.0, $"Shadowed patch meanErr={meanErr}");
            Assert.True(p95Err <= 5.0, $"Shadowed patch p95Err={p95Err}");
        }
        finally { foreach (var img in owned) img.Dispose(); }
    }

    [Fact]
    public async Task G05d_LowSignalToNoise_RemainsValidWithoutWrongLightRemoval()
    {
        var (fs, owned, lightsJson) = BuildLambertianSphere(128);
        try
        {
            for (var k = 0; k < 6; k++)
            {
                var mat = ((VisionImage)fs.Images[$"L{k}"]).Mat;
                for (var y = 50; y < 70; y++)
                for (var x = 50; x < 70; x++)
                {
                    var noise = (x * 17 + y * 31 + k * 13) % 5 - 2;
                    mat.Set(y, x, (byte)Math.Clamp(mat.At<byte>(y, x) + noise, 0, 255));
                }
            }

            var node = BuildNode(new() { ["lightsJson"] = lightsJson, ["maxResidual"] = 0.20 });
            var res = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(fs) }),
                node, CancellationToken.None);

            using var nx = res.Outputs["normalX"].Require<VisionImage>("normalX");
            using var ny = res.Outputs["normalY"].Require<VisionImage>("normalY");
            using var nz = res.Outputs["normalZ"].Require<VisionImage>("normalZ");
            using var vm = res.Outputs["validMask"].Require<VisionImage>("validMask");
            var (count, meanErr, p95Err) = MeasureSpherePatch(nx.Mat, ny.Mat, nz.Mat, vm.Mat);

            Assert.True(count >= 350, $"Expected low-SNR patch to remain valid, got {count}/400");
            Assert.True(meanErr <= 3.0, $"Low-SNR meanErr={meanErr}");
            Assert.True(p95Err <= 5.0, $"Low-SNR p95Err={p95Err}");
        }
        finally { foreach (var img in owned) img.Dispose(); }
    }

    [Fact]
    public async Task G08_TwelveBitMetadata_IsStableAcrossCode1023Boundary()
    {
        var low = BuildHighBitSphere(12, 950, highAligned: false);
        var high = BuildHighBitSphere(12, 1600, highAligned: false);
        try
        {
            Cv2.MinMaxLoc(((VisionImage)low.FrameSet.Images["L0"]).Mat, out double _, out double lowMax);
            Cv2.MinMaxLoc(((VisionImage)high.FrameSet.Images["L0"]).Mat, out double _, out double highMax);
            Assert.True(lowMax < 1023, $"low scene max={lowMax}");
            Assert.True(highMax > 1023, $"high scene max={highMax}");

            var lowNode = BuildNode(new() { ["lightsJson"] = low.LightsJson, ["maxResidual"] = 0.20 });
            var highNode = BuildNode(new() { ["lightsJson"] = high.LightsJson, ["maxResidual"] = 0.20 });
            var lowRes = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(low.FrameSet) }),
                lowNode, CancellationToken.None);
            var highRes = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(high.FrameSet) }),
                highNode, CancellationToken.None);

            foreach (var res in new[] { lowRes, highRes })
            {
                Assert.Equal(12, Convert.ToInt32(res.Summary["effectiveBitDepth"]));
                Assert.Equal(4095.0, ReadDiagnosticDouble(res, "effectiveMaxValue"), 3);
                Assert.Equal("frameSet:pixelFormat", ReadDiagnosticString(res, "inputFormatSource"));
            }

            using var nx = highRes.Outputs["normalX"].Require<VisionImage>("normalX");
            using var ny = highRes.Outputs["normalY"].Require<VisionImage>("normalY");
            using var nz = highRes.Outputs["normalZ"].Require<VisionImage>("normalZ");
            using var vm = highRes.Outputs["validMask"].Require<VisionImage>("validMask");
            var (validCount, spherePixels, meanErr, _) = MeasureSphereInterior(nx.Mat, ny.Mat, nz.Mat, vm.Mat);
            Assert.True((double)validCount / spherePixels >= 0.95,
                $"12-bit validRate={(double)validCount / spherePixels}");
            Assert.True(meanErr <= 2.0, $"12-bit meanErr={meanErr}");
        }
        finally
        {
            foreach (var img in low.Owned) img.Dispose();
            foreach (var img in high.Owned) img.Dispose();
        }
    }

    [Fact]
    public async Task G09_TwelveBitHighAlignedInput_MatchesLowAlignedNormals()
    {
        var low = BuildHighBitSphere(12, 2000, highAligned: false, alignmentMetadata: "low");
        var high = BuildHighBitSphere(12, 2000, highAligned: true, alignmentMetadata: "high");
        try
        {
            var lowNode = BuildNode(new() { ["lightsJson"] = low.LightsJson, ["maxResidual"] = 0.20 });
            var highNode = BuildNode(new() { ["lightsJson"] = high.LightsJson, ["maxResidual"] = 0.20 });
            var lowRes = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(low.FrameSet) }),
                lowNode, CancellationToken.None);
            var highRes = await new PhotometricStereoNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(high.FrameSet) }),
                highNode, CancellationToken.None);

            Assert.Equal(12, Convert.ToInt32(lowRes.Summary["effectiveBitDepth"]));
            Assert.Equal(12, Convert.ToInt32(highRes.Summary["effectiveBitDepth"]));
            Assert.Equal("low", lowRes.Summary["uint16Alignment"]);
            Assert.Equal("high", highRes.Summary["uint16Alignment"]);
            Assert.Equal(4095.0, ReadDiagnosticDouble(lowRes, "effectiveMaxValue"), 3);
            Assert.Equal(65535.0, ReadDiagnosticDouble(highRes, "effectiveMaxValue"), 3);

            using var lowX = lowRes.Outputs["normalX"].Require<VisionImage>("normalX");
            using var lowY = lowRes.Outputs["normalY"].Require<VisionImage>("normalY");
            using var lowZ = lowRes.Outputs["normalZ"].Require<VisionImage>("normalZ");
            using var lowMask = lowRes.Outputs["validMask"].Require<VisionImage>("validMask");
            using var highX = highRes.Outputs["normalX"].Require<VisionImage>("normalX");
            using var highY = highRes.Outputs["normalY"].Require<VisionImage>("normalY");
            using var highZ = highRes.Outputs["normalZ"].Require<VisionImage>("normalZ");
            using var highMask = highRes.Outputs["validMask"].Require<VisionImage>("validMask");

            var lowMetrics = MeasureSphereInterior(lowX.Mat, lowY.Mat, lowZ.Mat, lowMask.Mat);
            var highMetrics = MeasureSphereInterior(highX.Mat, highY.Mat, highZ.Mat, highMask.Mat);
            Assert.True((double)lowMetrics.Count / lowMetrics.SpherePixels >= 0.95);
            Assert.True((double)highMetrics.Count / highMetrics.SpherePixels >= 0.95);
            Assert.True(lowMetrics.MeanDeg <= 2.0, $"low-aligned meanErr={lowMetrics.MeanDeg}");
            Assert.True(highMetrics.MeanDeg <= 2.0, $"high-aligned meanErr={highMetrics.MeanDeg}");

            var differences = new List<double>();
            const double cx = 64.0;
            const double cy = 64.0;
            const double r = 128.0 * 0.36;
            for (var y = 0; y < 128; y++)
            for (var x = 0; x < 128; x++)
            {
                var dx = (x - cx) / r;
                var dy = (y - cy) / r;
                if (dx * dx + dy * dy >= 0.85) continue;
                if (lowMask.Mat.At<byte>(y, x) == 0 || highMask.Mat.At<byte>(y, x) == 0) continue;
                var dot = Math.Clamp(
                    lowX.Mat.At<float>(y, x) * highX.Mat.At<float>(y, x) +
                    lowY.Mat.At<float>(y, x) * highY.Mat.At<float>(y, x) +
                    lowZ.Mat.At<float>(y, x) * highZ.Mat.At<float>(y, x),
                    -1.0, 1.0);
                differences.Add(Math.Acos(dot) * 180.0 / Math.PI);
            }
            differences.Sort();
            var p95 = differences[(int)Math.Floor((differences.Count - 1) * 0.95)];
            Assert.True(p95 <= 1.0, $"alignment normal difference p95={p95}");
        }
        finally
        {
            foreach (var img in low.Owned) img.Dispose();
            foreach (var img in high.Owned) img.Dispose();
        }
    }

    [Fact]
    public void G06_IllConditionedSubset_RejectedByConditionNumberCheck()
    {
        // 3 nearly coplanar lights + 1 orthogonal light; when the orthogonal light saturates,
        // the remaining 3-light subset has high condition number and must be rejected.
        var lights = new[]
        {
            new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L0", -0.5, 0.0, 0.866),
            new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L1", 0.0, 0.01, 1.0),
            new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L2", 0.5, 0.0, 0.866),
            new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L3", 0.0, 0.6, 0.8)
        };

        using var m0 = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(120));
        using var m1 = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(140));
        using var m2 = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(120));
        using var m3 = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(255)); // saturated everywhere

        var frames = new Dictionary<string, Mat> { ["L0"] = m0, ["L1"] = m1, ["L2"] = m2, ["L3"] = m3 };
        using var res = VisionStudio.Algorithms.OpenCv.Surface.PhotometricStereo.Reconstruct(
            frames, lights, saturationThreshold: 250.0, shadowThreshold: 5.0, maxConditionNumber: 50.0);

        Assert.Equal(0.0, res.ValidRatio);
    }

    [Fact]
    public void G07_NearZeroManagedAllocations_And_RepeatedCancellation_NoMemoryGrowth()
    {
        const int size = 512;
        var (fs, owned, _) = BuildLambertianSphere(size);
        try
        {
            var mats = fs.Images.ToDictionary(kv => kv.Key, kv => ((VisionImage)kv.Value).Mat);
            var lights = new[]
            {
                new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L0", 0.4, 0.0, 0.9165),
                new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L1", -0.4, 0.0, 0.9165),
                new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L2", 0.0, 0.4, 0.9165),
                new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L3", 0.0, -0.4, 0.9165),
                new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L4", 0.3, 0.3, 0.9055),
                new VisionStudio.Algorithms.OpenCv.Surface.PhotometricLight("L5", -0.3, -0.3, 0.9055)
            };

            // Warmup JIT and caches
            using (var warm = VisionStudio.Algorithms.OpenCv.Surface.PhotometricStereo.Reconstruct(mats, lights))
            {
                Assert.True(warm.ValidRatio > 0.1);
            }

            // Measure total managed allocations across all threads during 512x512 (~262k pixels) reconstruct
            var beforeBytes = GC.GetTotalAllocatedBytes(precise: true);
            using (var res = VisionStudio.Algorithms.OpenCv.Surface.PhotometricStereo.Reconstruct(mats, lights))
            {
                Assert.True(res.ValidRatio > 0.1);
            }
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - beforeBytes;
            // Before optimization, 262k pixels allocated tens of MB; now should be tiny (< 512 KB for Mat wrappers/cache)
            Assert.True(allocated < 512 * 1024, $"Managed allocations too high: {allocated} bytes");

            // Repeated cancellation test: ensure no unmanaged memory leak across 40 cancellations
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var memBefore = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64;

            for (var i = 0; i < 40; i++)
            {
                using var cts = new CancellationTokenSource();
                cts.CancelAfter(1);
                try
                {
                    using var r = VisionStudio.Algorithms.OpenCv.Surface.PhotometricStereo.Reconstruct(mats, lights, cancellationToken: cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // Expected
                }
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            var memAfter = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64;
            var deltaMb = (memAfter - memBefore) / (1024.0 * 1024.0);
            Assert.True(deltaMb < 32.0, $"Potential native memory leak on repeated cancellation: delta={deltaMb:F2} MB");
        }
        finally { foreach (var img in owned) img.Dispose(); }
    }
}
