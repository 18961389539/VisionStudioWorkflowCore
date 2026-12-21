using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class ConnectedComponentsNodeTests
{
    private static async Task<NodeExecutorResult> Run(
        IVisionNodeExecutor executor, Dictionary<string, VisionValue> inputs, string json = "{}")
    {
        var node = new NodeDefinition("n1", executor.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await executor.ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static VisionRegionRegionBuilder Builder(int width = 32, int height = 32) => new(width, height);

    private sealed class VisionRegionRegionBuilder(int width, int height)
    {
        private readonly List<VisionRegionRun> _runs = [];
        public VisionRegionRegionBuilder Rect(int x, int y, int w, int h)
        {
            for (var row = y; row < y + h; row++) _runs.Add(new VisionRegionRun(row, x, x + w - 1));
            return this;
        }
        public VisionRegion Build()
        {
            _runs.Sort((a, b) => a.Row != b.Row ? a.Row.CompareTo(b.Row) : a.StartColumn.CompareTo(b.StartColumn));
            return new VisionRegion(width, height, [new VisionRegionComponent(_runs.ToArray())]);
        }
    }

    private static long Area(VisionRegion region) =>
        region.Components.Sum(c => c.Runs.Sum(r => (long)(r.EndColumn - r.StartColumn + 1)));

    [Fact]
    public async Task ReportsComponentEmittedFilteredTruncatedCountsAndOriginalIndices()
    {
        var region = Builder()
            .Rect(2, 2, 2, 2)      // 4 px, original index 0
            .Rect(10, 2, 3, 3)     // 9 px, original index 1
            .Rect(2, 10, 1, 1)     // 1 px, original index 2
            .Rect(10, 10, 4, 4)    // 16 px, original index 3
            .Build();
        var result = await Run(new RegionConnectedComponentsNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"minArea":4,"maxArea":15,"maxRegions":1,"sortBy":"area","sortDirection":"desc"}""");

        Assert.Equal(4L, result.Outputs["componentCount"].Require<long>("componentCount"));
        Assert.Equal(2L, result.Outputs["filteredCount"].Require<long>("filteredCount"));
        Assert.Equal(1L, result.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.Equal(1L, result.Outputs["count"].Require<long>("count"));
        Assert.True(result.Outputs["truncated"].Require<bool>("truncated"));
        Assert.Equal(1L, result.Outputs["truncatedCount"].Require<long>("truncatedCount"));
        var indices = result.Outputs["originalIndices"].Require<IReadOnlyList<double>>("originalIndices");
        Assert.Equal([1d], indices);
        var emitted = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.Single(emitted.Components);
        Assert.Equal(9, Area(emitted));
        var details = result.Outputs["filterDetails"].Require<string>("filterDetails");
        Assert.Contains("\"componentCount\":4", details);
        Assert.Contains("\"filteredCount\":2", details);
        Assert.Contains("\"reason\":\"belowMinArea\"", details);
        Assert.Contains("\"reason\":\"aboveMaxArea\"", details);
        Assert.Contains("\"reason\":\"maxRegions\"", details);
        Assert.Contains("\"emittedCount\":1", details);
        Assert.NotEqual("[]", result.Outputs["sourceMappings"].Require<string>("sourceMappings"));

        var plain = await Run(new RegionConnectedComponentsNode(), new() { ["region"] = VisionValue.Region(region) });
        Assert.Equal(4L, plain.Outputs["componentCount"].Require<long>("componentCount"));
        Assert.Equal(4L, plain.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.Equal(0L, plain.Outputs["filteredCount"].Require<long>("filteredCount"));
        Assert.False(plain.Outputs["truncated"].Require<bool>("truncated"));
        Assert.Equal(0L, plain.Outputs["truncatedCount"].Require<long>("truncatedCount"));
        Assert.Equal([0d, 1d, 2d, 3d], plain.Outputs["originalIndices"].Require<IReadOnlyList<double>>("originalIndices"));
    }

    [Theory]
    [InlineData("4", 2L)]
    [InlineData("8", 1L)]
    public async Task ConnectivitySeparatesDiagonalPixels(string connectivity, long expected)
    {
        var diagonal = new VisionRegion(8, 8,
            [new VisionRegionComponent([new VisionRegionRun(0, 0, 0), new VisionRegionRun(1, 1, 1)])]);
        var result = await Run(new RegionConnectedComponentsNode(), new() { ["region"] = VisionValue.Region(diagonal) },
            JsonSerializer.Serialize(new { connectivity }));
        Assert.Equal(expected, result.Outputs["componentCount"].Require<long>("componentCount"));
        Assert.Equal(expected, result.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.Equal((long)int.Parse(connectivity), result.Outputs["connectivity"].Require<long>("connectivity"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionConnectedComponentsNode(),
            new() { ["region"] = VisionValue.Region(diagonal) }, """{"connectivity":"6"}"""));
        Assert.Contains("connectivity must be 4 or 8", error.Message);
    }

    [Fact]
    public async Task SortsByPositionAndGrayWithPerRegionQuality()
    {
        var region = Builder()
            .Rect(10, 2, 2, 2)    // top-right, original 0
            .Rect(6, 6, 2, 2)     // middle, original 1
            .Rect(2, 10, 2, 2)    // bottom-left, original 2
            .Build();
        var position = await Run(new RegionConnectedComponentsNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"sortBy":"position","sortDirection":"desc"}""");
        Assert.Equal([2d, 1d, 0d], position.Outputs["originalIndices"].Require<IReadOnlyList<double>>("originalIndices"));

        using var mat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mat, new Rect(10, 2, 2, 2), Scalar.All(50), -1);
        Cv2.Rectangle(mat, new Rect(6, 6, 2, 2), Scalar.All(150), -1);
        Cv2.Rectangle(mat, new Rect(2, 10, 2, 2), Scalar.All(250), -1);
        using var image = VisionImage.Own(mat.Clone());
        var gray = await Run(new RegionConnectedComponentsNode(),
            new() { ["region"] = VisionValue.Region(region), ["image"] = VisionValue.Image(image) },
            """{"sortBy":"gray","sortDirection":"desc"}""");
        Assert.Equal([2d, 1d, 0d], gray.Outputs["originalIndices"].Require<IReadOnlyList<double>>("originalIndices"));
        using var qualitiesDoc = JsonDocument.Parse(gray.Outputs["qualitiesJson"].Require<string>("qualitiesJson"));
        Assert.Equal(3, qualitiesDoc.RootElement.GetArrayLength());
        Assert.All(qualitiesDoc.RootElement.EnumerateArray(), q => Assert.InRange(q.GetDouble(), 0, 1));
        using var detailsDoc = JsonDocument.Parse(gray.Outputs["filterDetails"].Require<string>("filterDetails"));
        Assert.Equal("otsu-eta-squared", detailsDoc.RootElement.GetProperty("qualityModel").GetString());
        var emitted = detailsDoc.RootElement.GetProperty("emitted").EnumerateArray().ToArray();
        Assert.Equal(250d, emitted[0].GetProperty("meanGray").GetDouble());
        Assert.Equal(150d, emitted[1].GetProperty("meanGray").GetDouble());
        Assert.Equal(50d, emitted[2].GetProperty("meanGray").GetDouble());

        var noImage = await Run(new RegionConnectedComponentsNode(), new() { ["region"] = VisionValue.Region(region) });
        using var shapeDoc = JsonDocument.Parse(noImage.Outputs["qualitiesJson"].Require<string>("qualitiesJson"));
        Assert.Equal(3, shapeDoc.RootElement.GetArrayLength());
        Assert.All(shapeDoc.RootElement.EnumerateArray(), q => Assert.InRange(q.GetDouble(), 0, 1));
        Assert.Contains("\"qualityModel\":\"circularity\"", noImage.Outputs["diagnostics"].Require<string>("diagnostics"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionConnectedComponentsNode(),
            new() { ["region"] = VisionValue.Region(region) }, """{"sortBy":"gray"}"""));
        Assert.Contains("sortBy=gray requires", error.Message);
    }

    [Fact]
    public async Task LabelImageInputPreservesOriginalLabelsAndCounts()
    {
        using var labels = new Mat(24, 24, MatType.CV_32SC1, Scalar.All(0));
        Cv2.Rectangle(labels, new Rect(2, 2, 2, 2), Scalar.All(5), -1);     // label 5, 4 px
        Cv2.Rectangle(labels, new Rect(10, 10, 3, 3), Scalar.All(9), -1);   // label 9, 9 px
        Cv2.Rectangle(labels, new Rect(2, 12, 1, 2), Scalar.All(20), -1);   // label 20, 2 px
        using var labelImage = VisionImage.Own(labels.Clone());
        var result = await Run(new RegionConnectedComponentsNode(),
            new() { ["labelImage"] = VisionValue.Image(labelImage) },
            """{"minArea":3,"sortBy":"area","sortDirection":"desc"}""");

        Assert.Equal(3L, result.Outputs["componentCount"].Require<long>("componentCount"));
        Assert.Equal(1L, result.Outputs["filteredCount"].Require<long>("filteredCount"));
        Assert.Equal(2L, result.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.False(result.Outputs["truncated"].Require<bool>("truncated"));
        Assert.Equal([9d, 5d], result.Outputs["originalIndices"].Require<IReadOnlyList<double>>("originalIndices"));
        Assert.Equal(13, Area(result.Outputs["region"].Require<VisionRegion>("region")));
        var details = result.Outputs["filterDetails"].Require<string>("filterDetails");
        Assert.Contains("\"inputKind\":\"labelImage\"", details);
        Assert.Contains("\"indexBasis\":\"label-value\"", details);
        Assert.Contains("\"labelValue\":9", result.Outputs["sourceMappings"].Require<string>("sourceMappings"));

        var plain = await Run(new RegionConnectedComponentsNode(), new() { ["labelImage"] = VisionValue.Image(labelImage) });
        Assert.Equal([5d, 9d, 20d], plain.Outputs["originalIndices"].Require<IReadOnlyList<double>>("originalIndices"));

        using var byteLabels = new Mat(12, 12, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(byteLabels, new Rect(1, 1, 2, 2), Scalar.All(3), -1);
        Cv2.Rectangle(byteLabels, new Rect(6, 6, 2, 2), Scalar.All(7), -1);
        using var byteImage = VisionImage.Own(byteLabels.Clone());
        var byteResult = await Run(new RegionConnectedComponentsNode(), new() { ["labelImage"] = VisionValue.Image(byteImage) });
        Assert.Equal([3d, 7d], byteResult.Outputs["originalIndices"].Require<IReadOnlyList<double>>("originalIndices"));

        var both = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionConnectedComponentsNode(), new()
        {
            ["region"] = VisionValue.Region(Builder(24, 24).Rect(1, 1, 1, 1).Build()),
            ["labelImage"] = VisionValue.Image(labelImage)
        }));
        Assert.Contains("exactly one of region or labelImage", both.Message);
    }

    [Fact]
    public async Task ReportsPerRegionHoleStatisticsAndAppliesLimits()
    {
        var ring = Builder()
            .Rect(2, 2, 3, 1)
            .Rect(2, 3, 1, 1).Rect(4, 3, 1, 1)
            .Rect(2, 4, 3, 1)
            .Rect(10, 10, 2, 2)
            .Build();
        var result = await Run(new RegionConnectedComponentsNode(), new() { ["region"] = VisionValue.Region(ring) });
        Assert.Equal(1L, result.Outputs["holeCount"].Require<long>("holeCount"));
        using var holesDoc = JsonDocument.Parse(result.Outputs["holesJson"].Require<string>("holesJson"));
        var rows = holesDoc.RootElement.GetProperty("components").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(1, rows[0].GetProperty("holeCount").GetInt32());
        Assert.Equal(1, rows[0].GetProperty("holeArea").GetInt64());
        Assert.Equal(0, rows[1].GetProperty("holeCount").GetInt32());

        var limited = await Run(new RegionConnectedComponentsNode(), new() { ["region"] = VisionValue.Region(ring) },
            """{"sortBy":"area","sortDirection":"desc","maxRegions":1}""");
        Assert.Equal(2L, limited.Outputs["componentCount"].Require<long>("componentCount"));
        Assert.Equal(1L, limited.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.True(limited.Outputs["truncated"].Require<bool>("truncated"));
        Assert.Equal(1L, limited.Outputs["truncatedCount"].Require<long>("truncatedCount"));
        Assert.Equal(1L, limited.Outputs["holeCount"].Require<long>("holeCount"));
        using var limitedHoles = JsonDocument.Parse(limited.Outputs["holesJson"].Require<string>("holesJson"));
        Assert.Single(limitedHoles.RootElement.GetProperty("components").EnumerateArray());
    }

    [Fact]
    public async Task EmptyInputKeepsExplicitZeroCounts()
    {
        var result = await Run(new RegionConnectedComponentsNode(),
            new() { ["region"] = VisionValue.Region(new VisionRegion(32, 32, [])) });
        Assert.Equal(0L, result.Outputs["componentCount"].Require<long>("componentCount"));
        Assert.Equal(0L, result.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.Equal(0L, result.Outputs["filteredCount"].Require<long>("filteredCount"));
        Assert.False(result.Outputs["truncated"].Require<bool>("truncated"));
        Assert.Equal(0L, result.Outputs["truncatedCount"].Require<long>("truncatedCount"));
        Assert.Empty(result.Outputs["originalIndices"].Require<IReadOnlyList<double>>("originalIndices"));
        Assert.Equal("[]", result.Outputs["qualitiesJson"].Require<string>("qualitiesJson"));
        Assert.Equal(0L, result.Outputs["holeCount"].Require<long>("holeCount"));
    }
}
