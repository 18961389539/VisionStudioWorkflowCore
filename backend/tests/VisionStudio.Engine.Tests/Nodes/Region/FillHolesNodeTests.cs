using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class FillHolesNodeTests
{
    private static async Task<NodeExecutorResult> Run(
        IVisionNodeExecutor executor, Dictionary<string, VisionValue> inputs, string json = "{}")
    {
        var node = new NodeDefinition("n1", executor.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await executor.ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static VisionRegionComponent Ring(int x, int y)
    {
        var runs = new List<VisionRegionRun>
        {
            new(y, x, x + 2),
            new(y + 1, x, x),
            new(y + 1, x + 2, x + 2),
            new(y + 2, x, x + 2)
        };
        return new VisionRegionComponent(runs.ToArray());
    }

    private static VisionRegionComponent RingWithTwoByTwoHole(int x, int y)
    {
        var runs = new List<VisionRegionRun>
        {
            new(y, x, x + 3),
            new(y + 1, x, x), new(y + 1, x + 3, x + 3),
            new(y + 2, x, x), new(y + 2, x + 3, x + 3),
            new(y + 3, x, x + 3)
        };
        return new VisionRegionComponent(runs.ToArray());
    }

    private static VisionRegion RegionFromMask(Mat mask)
    {
        var runs = new List<VisionRegionRun>();
        var width = mask.Width;
        var row = new byte[width];
        for (var y = 0; y < mask.Height; y++)
        {
            Marshal.Copy(mask.Ptr(y), row, 0, width);
            var x = 0;
            while (x < width)
            {
                if (row[x] == 0) { x++; continue; }
                var start = x;
                while (x + 1 < width && row[x + 1] != 0) x++;
                runs.Add(new VisionRegionRun(y, start, x));
                x++;
            }
        }
        return new VisionRegion(16, 16, runs.Count == 0 ? [] : [new VisionRegionComponent(runs)]);
    }

    private static int NonZero(VisionImage image)
    {
        var count = 0;
        for (var y = 0; y < image.Height; y++)
        for (var x = 0; x < image.Width; x++)
            if (image.Mat.At<byte>(y, x) != 0) count++;
        return count;
    }

    [Fact]
    public async Task FillsInternalHoleAndDistinguishesExternalBackground()
    {
        var region = new VisionRegion(16, 16, [
            Ring(2, 2),
            new VisionRegionComponent([new VisionRegionRun(10, 10, 11), new VisionRegionRun(11, 10, 11)])
        ]);
        var result = await Run(new RegionFillHolesNode(), new() { ["region"] = VisionValue.Region(region) });

        Assert.Equal(1L, result.Outputs["internalHoleCount"].Require<long>("internalHoleCount"));
        Assert.Equal(1L, result.Outputs["holeCount"].Require<long>("holeCount"));
        Assert.Equal(1L, result.Outputs["filledHoleCount"].Require<long>("filledHoleCount"));
        Assert.Equal(0L, result.Outputs["unfilledHoleCount"].Require<long>("unfilledHoleCount"));
        Assert.Equal(1L, result.Outputs["externalBackgroundCount"].Require<long>("externalBackgroundCount"));
        Assert.Equal(12L, result.Outputs["areaBefore"].Require<long>("areaBefore"));
        Assert.Equal(13L, result.Outputs["areaAfter"].Require<long>("areaAfter"));
        Assert.Equal(1L, result.Outputs["areaDiff"].Require<long>("areaDiff"));
        Assert.Equal(1L, result.Outputs["filledPixels"].Require<long>("filledPixels"));
        Assert.Equal(1, NonZero(result.Outputs["changedMask"].Require<VisionImage>("changedMask")));
        var changed = result.Outputs["changedMask"].Require<VisionImage>("changedMask");
        Assert.Equal(255, changed.Mat.At<byte>(3, 3));
        Assert.Equal(0, changed.Mat.At<byte>(2, 2));

        using var holesDoc = JsonDocument.Parse(result.Outputs["holesJson"].Require<string>("holesJson"));
        var holes = holesDoc.RootElement.EnumerateArray().ToArray();
        var internalHole = holes.Single(h => h.GetProperty("kind").GetString() == "internal-hole");
        Assert.True(internalHole.GetProperty("filled").GetBoolean());
        Assert.Equal(1, internalHole.GetProperty("level").GetInt32());
        Assert.Equal("filled", internalHole.GetProperty("reason").GetString());
        var external = holes.Single(h => h.GetProperty("kind").GetString() == "external-background");
        Assert.True(external.GetProperty("open").GetBoolean());
        Assert.False(external.GetProperty("filled").GetBoolean());
        Assert.Equal("open-to-canvas", external.GetProperty("reason").GetString());
        Assert.False(result.Outputs["diagnosticsTruncated"].Require<bool>("diagnosticsTruncated"));
    }

    [Fact]
    public async Task MaxHoleAreaPreservesLargeHolesOrRejectsWhenDisabled()
    {
        var region = new VisionRegion(16, 16, [Ring(1, 1), RingWithTwoByTwoHole(8, 2)]);
        var preserved = await Run(new RegionFillHolesNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"maxHoleArea":1}""");
        Assert.Equal(2L, preserved.Outputs["internalHoleCount"].Require<long>("internalHoleCount"));
        Assert.Equal(1L, preserved.Outputs["filledHoleCount"].Require<long>("filledHoleCount"));
        Assert.Equal(1L, preserved.Outputs["preservedLargeHoleCount"].Require<long>("preservedLargeHoleCount"));
        Assert.Equal(1L, preserved.Outputs["unfilledHoleCount"].Require<long>("unfilledHoleCount"));
        Assert.Equal(1L, preserved.Outputs["areaDiff"].Require<long>("areaDiff"));
        Assert.Equal(1, NonZero(preserved.Outputs["changedMask"].Require<VisionImage>("changedMask")));
        using var holesDoc = JsonDocument.Parse(preserved.Outputs["holesJson"].Require<string>("holesJson"));
        var preservedHole = holesDoc.RootElement.EnumerateArray().Single(h =>
            h.GetProperty("kind").GetString() == "internal-hole" && h.GetProperty("preservedLarge").GetBoolean());
        Assert.Equal(4, preservedHole.GetProperty("area").GetInt64());
        Assert.Equal("above-max-hole-area", preservedHole.GetProperty("reason").GetString());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFillHolesNode(),
            new() { ["region"] = VisionValue.Region(region) },
            """{"maxHoleArea":1,"preserveLargeHoles":false}"""));
        Assert.Contains("stage=large-hole-area", error.Message);
    }

    [Fact]
    public async Task FillModeLevelHonorsNestedHoleHierarchy()
    {
        using var mask = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mask, new Rect(2, 2, 9, 9), Scalar.All(255), -1);
        Cv2.Rectangle(mask, new Rect(3, 3, 7, 7), Scalar.All(0), -1);
        Cv2.Rectangle(mask, new Rect(4, 4, 5, 5), Scalar.All(255), -1);
        Cv2.Rectangle(mask, new Rect(5, 5, 3, 3), Scalar.All(0), -1);
        var region = RegionFromMask(mask);

        var levelOne = await Run(new RegionFillHolesNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"fillMode":"level","holeLevel":1}""");
        Assert.Equal(2L, levelOne.Outputs["internalHoleCount"].Require<long>("internalHoleCount"));
        Assert.Equal(1L, levelOne.Outputs["filledHoleCount"].Require<long>("filledHoleCount"));
        Assert.Equal(1L, levelOne.Outputs["unfilledHoleCount"].Require<long>("unfilledHoleCount"));
        Assert.Equal(48L, levelOne.Outputs["areaBefore"].Require<long>("areaBefore"));
        Assert.Equal(72L, levelOne.Outputs["areaAfter"].Require<long>("areaAfter"));
        Assert.Equal(24L, levelOne.Outputs["areaDiff"].Require<long>("areaDiff"));
        Assert.Equal(24, NonZero(levelOne.Outputs["changedMask"].Require<VisionImage>("changedMask")));
        using (var doc = JsonDocument.Parse(levelOne.Outputs["holesJson"].Require<string>("holesJson")))
        {
            var holes = doc.RootElement.EnumerateArray().Where(h => h.GetProperty("kind").GetString() == "internal-hole").ToArray();
            Assert.Contains(holes, h => h.GetProperty("level").GetInt32() == 1 && h.GetProperty("filled").GetBoolean());
            Assert.Contains(holes, h => h.GetProperty("level").GetInt32() == 2 && !h.GetProperty("filled").GetBoolean()
                && h.GetProperty("reason").GetString() == "level-out-of-range");
        }

        var levelTwo = await Run(new RegionFillHolesNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"fillMode":"level","holeLevel":2}""");
        Assert.Equal(2L, levelTwo.Outputs["filledHoleCount"].Require<long>("filledHoleCount"));
        Assert.Equal(0L, levelTwo.Outputs["unfilledHoleCount"].Require<long>("unfilledHoleCount"));
        Assert.Equal(33L, levelTwo.Outputs["areaDiff"].Require<long>("areaDiff"));
        Assert.Equal(81L, levelTwo.Outputs["areaAfter"].Require<long>("areaAfter"));
        Assert.Single(levelTwo.Outputs["region"].Require<VisionRegion>("region").Components);
    }

    [Fact]
    public async Task PerObjectModePreservesObjectOrderAndReportsObjectIndex()
    {
        var region = new VisionRegion(16, 16, [
            Ring(1, 1),
            new VisionRegionComponent([new VisionRegionRun(8, 8, 9), new VisionRegionRun(9, 8, 9)]),
            Ring(11, 1)
        ]);
        var result = await Run(new RegionFillHolesNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"processMode":"perObject"}""");
        Assert.Equal(2L, result.Outputs["internalHoleCount"].Require<long>("internalHoleCount"));
        Assert.Equal(2L, result.Outputs["filledHoleCount"].Require<long>("filledHoleCount"));
        Assert.Equal(3L, result.Outputs["externalBackgroundCount"].Require<long>("externalBackgroundCount"));
        Assert.Equal(2L, result.Outputs["areaDiff"].Require<long>("areaDiff"));
        Assert.Equal(2, NonZero(result.Outputs["changedMask"].Require<VisionImage>("changedMask")));
        var outputRegion = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.Equal(3, outputRegion.Components.Count);
        using var holesDoc = JsonDocument.Parse(result.Outputs["holesJson"].Require<string>("holesJson"));
        var filledHoles = holesDoc.RootElement.EnumerateArray()
            .Where(h => h.GetProperty("kind").GetString() == "internal-hole" && h.GetProperty("filled").GetBoolean())
            .ToArray();
        Assert.Equal([0, 2], filledHoles.Select(h => h.GetProperty("objectIndex").GetInt32()).OrderBy(x => x));
    }

    [Fact]
    public async Task EmptyInputReportsZeroCountsAndEmptyChangedMask()
    {
        var result = await Run(new RegionFillHolesNode(),
            new() { ["region"] = VisionValue.Region(new VisionRegion(16, 16, [])) });
        Assert.Equal(0L, result.Outputs["internalHoleCount"].Require<long>("internalHoleCount"));
        Assert.Equal(0L, result.Outputs["filledHoleCount"].Require<long>("filledHoleCount"));
        Assert.Equal(0L, result.Outputs["areaDiff"].Require<long>("areaDiff"));
        Assert.Equal(0L, result.Outputs["filledPixels"].Require<long>("filledPixels"));
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0, NonZero(result.Outputs["changedMask"].Require<VisionImage>("changedMask")));
    }
}
