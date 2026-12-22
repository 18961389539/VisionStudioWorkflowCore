using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class SkeletonWidthTests
{
    private static (Mat Gray, VisionRegion Region) CreateAntiAliasedStrip(int size, double widthPx, double angleDeg, double localNarrowWidth = -1)
    {
        var gray = new Mat(size, size, MatType.CV_8UC1, Scalar.All(20));
        var rad = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var cx = size / 2.0;
        var cy = size / 2.0;
        var halfLen = size * 0.38;

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x - cx;
                var dy = y - cy;
                var along = dx * cos + dy * sin;
                var perp = Math.Abs(-dx * sin + dy * cos);
                if (Math.Abs(along) > halfLen) continue;

                var wHere = (localNarrowWidth > 0 && Math.Abs(along) <= 5.0) ? localNarrowWidth : widthPx;
                var halfW = wHere * 0.5;
                // Anti-aliased transition over 1 px
                var t = Math.Clamp(halfW + 0.5 - perp, 0.0, 1.0);
                gray.Set(y, x, (byte)Math.Round(20 + 215 * t));
            }
        }

        using var mask = new Mat();
        Cv2.Threshold(gray, mask, 127, 255, ThresholdTypes.Binary);
        mask.GetArray(out byte[] bytes);
        var region = ImageDifferenceMetrics.RegionFromMask(bytes, size, size);
        return (gray, region);
    }

    private static NodeDefinition BuildNode(Dictionary<string, object?> parameters) =>
        new("skel1", "measure.skeletonWidth", null, null,
            parameters.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value)));

    [Fact]
    public async Task H01_AntiAliasedStrips_Widths5_10_20_Angles0_30_60_MaeUnder03Px()
    {
        foreach (var w in new[] { 5.0, 10.0, 20.0 })
        {
            foreach (var ang in new[] { 0.0, 30.0, 60.0 })
            {
                var (gray, region) = CreateAntiAliasedStrip(160, w, ang);
                using (gray)
                using (var img = VisionImage.Own(gray.Clone()))
                {
                    var node = BuildNode(new() { ["step"] = 1.0, ["endTrimPx"] = 4.0 });
                    var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
                    {
                        ["region"] = VisionValue.Region(region),
                        ["image"] = VisionValue.Image(img)
                    });

                    var res = await new SkeletonWidthNode().ExecuteAsync(ctx, node, CancellationToken.None);
                    var profileJson = res.Outputs["widthProfileJson"].Require<string>("widthProfileJson");
                    using var doc = JsonDocument.Parse(profileJson);
                    var samples = doc.RootElement.GetProperty("samples").EnumerateArray().ToArray();

                    // Exclude endpoint-flagged samples
                    var nonEnd = samples.Where(s => s.GetProperty("InvalidReason").GetString() != "endpoint").ToArray();
                    var valid = nonEnd.Where(s => s.GetProperty("Valid").GetBoolean()).ToArray();
                    var validRatio = nonEnd.Length > 0 ? (double)valid.Length / nonEnd.Length : 0.0;
                    Assert.True(validRatio >= 0.95, $"w={w}, ang={ang}: validRatio={validRatio}");

                    var mae = valid.Average(s => Math.Abs(s.GetProperty("WidthPx").GetDouble() - w));
                    Assert.True(mae <= 0.3, $"w={w}, ang={ang}: mae={mae}");
                }
            }
        }
    }

    [Fact]
    public async Task H02_YShapedJunction_DoesNotProduceFalseMaxWidth()
    {
        var size = 128;
        using var mask = new Mat(size, size, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Line(mask, new Point(20, 64), new Point(64, 64), Scalar.All(255), 8);
        Cv2.Line(mask, new Point(64, 64), new Point(108, 30), Scalar.All(255), 8);
        Cv2.Line(mask, new Point(64, 64), new Point(108, 98), Scalar.All(255), 8);
        mask.GetArray(out byte[] bytes);
        var region = ImageDifferenceMetrics.RegionFromMask(bytes, size, size);

        var node = BuildNode(new() { ["branchPolicy"] = "excludeJunctions", ["junctionRadiusPx"] = 6.0 });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["region"] = VisionValue.Region(region)
        });

        var res = await new SkeletonWidthNode().ExecuteAsync(ctx, node, CancellationToken.None);
        var profileJson = res.Outputs["widthProfileJson"].Require<string>("widthProfileJson");
        using var doc = JsonDocument.Parse(profileJson);
        var validWidths = doc.RootElement.GetProperty("samples").EnumerateArray()
            .Where(s => s.GetProperty("Valid").GetBoolean())
            .Select(s => s.GetProperty("WidthPx").GetDouble())
            .ToArray();

        Assert.NotEmpty(validWidths);
        Assert.True(validWidths.Max() < 12.0, $"Junction inflated max width to {validWidths.Max()}");
    }

    [Fact]
    public async Task H03_Local10PxNarrowing_LocatesOutOfToleranceSegment()
    {
        var (gray, region) = CreateAntiAliasedStrip(160, 12.0, 0.0, localNarrowWidth: 6.0);
        using (gray)
        using (var img = VisionImage.Own(gray.Clone()))
        {
            var node = BuildNode(new() { ["step"] = 1.0, ["minWidth"] = 9.0, ["maxWidth"] = 15.0, ["endTrimPx"] = 4.0 });
            var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["region"] = VisionValue.Region(region),
                ["image"] = VisionValue.Image(img)
            });

            var res = await new SkeletonWidthNode().ExecuteAsync(ctx, node, CancellationToken.None);
            var segJson = res.Outputs["outOfToleranceSegmentsJson"].Require<string>("outOfToleranceSegmentsJson");
            using var doc = JsonDocument.Parse(segJson);
            var items = doc.RootElement.GetProperty("items").EnumerateArray().ToArray();
            Assert.NotEmpty(items);
            var len = items[0].GetProperty("endArc").GetDouble() - items[0].GetProperty("startArc").GetDouble();
            Assert.True(Math.Abs(len - 10.0) <= 2.5, $"Detected narrowing length={len}, expected ~10");
        }
    }

    [Fact]
    public async Task H04_BinaryOnlyInput_ReportsGeometricEstimateNotSubpixel()
    {
        var (_, region) = CreateAntiAliasedStrip(100, 10.0, 0.0);
        var node = BuildNode(new());
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["region"] = VisionValue.Region(region)
        });

        var res = await new SkeletonWidthNode().ExecuteAsync(ctx, node, CancellationToken.None);
        Assert.Equal("binary-geometric-estimate", res.Outputs["measurementKind"].Require<string>("measurementKind"));
        Assert.Contains("\"subpixelRefined\":false", res.Outputs["widthProfileJson"].Require<string>("widthProfileJson"));
    }
}
