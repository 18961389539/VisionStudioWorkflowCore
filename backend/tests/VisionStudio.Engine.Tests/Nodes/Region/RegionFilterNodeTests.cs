using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class RegionFilterNodeTests
{
    private static async Task<NodeExecutorResult> Run(
        IVisionNodeExecutor executor, Dictionary<string, VisionValue> inputs, string json = "{}")
    {
        var node = new NodeDefinition("n1", executor.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await executor.ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static VisionRegionComponent Rect(int x, int y, int w, int h) =>
        new(Enumerable.Range(y, h).Select(row => new VisionRegionRun(row, x, x + w - 1)).ToArray());

    private static VisionRegionComponent Ring3(int x, int y) => new(new[]
    {
        new VisionRegionRun(y, x, x + 2),
        new VisionRegionRun(y + 1, x, x), new VisionRegionRun(y + 1, x + 2, x + 2),
        new VisionRegionRun(y + 2, x, x + 2)
    });

    private static VisionRegion SampleRegion() => new(20, 20,
    [
        Rect(2, 2, 2, 2),    // index 0: area 4, aspect 1, no hole
        Rect(10, 2, 4, 2),   // index 1: area 8, aspect 2, no hole
        Ring3(2, 10),        // index 2: area 8, aspect 1, 1 hole
        Rect(10, 10, 3, 3)   // index 3: area 9, aspect 1, no hole
    ]);

    private static IReadOnlyList<double> Indices(NodeExecutorResult result) =>
        result.Outputs["originalIndices"].Require<IReadOnlyList<double>>("originalIndices");

    private static long Area(VisionRegion region) =>
        region.Components.Sum(c => c.Runs.Sum(r => (long)(r.EndColumn - r.StartColumn + 1)));

    [Fact]
    public async Task LegacySingleRuleKeepsCompatibilityAndReportsCounts()
    {
        var region = SampleRegion();
        var result = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) });
        Assert.Equal(4L, result.Outputs["inputCount"].Require<long>("inputCount"));
        Assert.Equal(4L, result.Outputs["matchedCount"].Require<long>("matchedCount"));
        Assert.Equal(0L, result.Outputs["rejectedCount"].Require<long>("rejectedCount"));
        Assert.Equal(4L, result.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.Equal(4L, result.Outputs["count"].Require<long>("count"));
        Assert.Equal(4L, result.Outputs["acceptedCount"].Require<long>("acceptedCount"));
        Assert.False(result.Outputs["truncated"].Require<bool>("truncated"));
        Assert.Equal(0L, result.Outputs["truncatedCount"].Require<long>("truncatedCount"));
        Assert.Equal([0d, 1d, 2d, 3d], Indices(result));
        Assert.Equal("region-filter-rules-v1", result.Outputs["ruleVersion"].Require<string>("ruleVersion"));
        Assert.Equal("px", result.Outputs["unit"].Require<string>("unit"));

        var selected = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"feature":"area","min":9,"max":9}""");
        Assert.Equal(1L, selected.Outputs["matchedCount"].Require<long>("matchedCount"));
        Assert.Equal(3L, selected.Outputs["rejectedCount"].Require<long>("rejectedCount"));
        Assert.Equal([3d], Indices(selected));
        using var details = JsonDocument.Parse(selected.Outputs["filterDetails"].Require<string>("filterDetails"));
        var rows = details.RootElement.EnumerateArray().ToArray();
        Assert.Equal(4, rows.Length);
        Assert.Equal("area", rows[0].GetProperty("feature").GetString());
        Assert.Equal(4d, rows[0].GetProperty("value").GetDouble());
        Assert.Equal("below-min", rows[0].GetProperty("reason").GetString());
        Assert.Equal("accepted", rows[3].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task MultipleRulesSupportAndOrAndNotWithPerRuleReasons()
    {
        var region = SampleRegion();
        var rules = """[{"id":"big","field":"area","min":8},{"id":"wide","field":"aspectRatio","min":2},{"id":"nohole","field":"holeCount","max":0}]""";
        var andResult = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            JsonSerializer.Serialize(new { rulesJson = rules, combineMode = "and" }));
        Assert.Equal(4L, andResult.Outputs["inputCount"].Require<long>("inputCount"));
        Assert.Equal(1L, andResult.Outputs["matchedCount"].Require<long>("matchedCount"));
        Assert.Equal(3L, andResult.Outputs["rejectedCount"].Require<long>("rejectedCount"));
        Assert.Equal([1d], Indices(andResult));
        using (var details = JsonDocument.Parse(andResult.Outputs["filterDetails"].Require<string>("filterDetails")))
        {
            var first = details.RootElement[0];
            Assert.False(first.GetProperty("accepted").GetBoolean());
            Assert.Equal("failed-rules:big,wide", first.GetProperty("reason").GetString());
            var ruleRows = first.GetProperty("rules").EnumerateArray().ToArray();
            Assert.Equal("below-min", ruleRows[0].GetProperty("reason").GetString());
            Assert.Equal("below-min", ruleRows[1].GetProperty("reason").GetString());
            Assert.Equal("accepted", ruleRows[2].GetProperty("reason").GetString());
        }
        using (var summary = JsonDocument.Parse(andResult.Outputs["ruleResultsJson"].Require<string>("ruleResultsJson")))
        {
            Assert.Equal("region-filter-rules-v1", summary.RootElement.GetProperty("ruleVersion").GetString());
            Assert.Equal(1, summary.RootElement.GetProperty("perRuleRejected").GetProperty("big").GetInt32());
            Assert.Equal(3, summary.RootElement.GetProperty("perRuleRejected").GetProperty("wide").GetInt32());
            Assert.Equal(1, summary.RootElement.GetProperty("perRuleRejected").GetProperty("nohole").GetInt32());
        }

        var orResult = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            JsonSerializer.Serialize(new { rulesJson = rules, combineMode = "or" }));
        Assert.Equal([0d, 1d, 2d, 3d], Indices(orResult));

        var notResult = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            JsonSerializer.Serialize(new { rulesJson = rules, combineMode = "and", negate = true }));
        Assert.Equal([0d, 2d, 3d], Indices(notResult));

        var ruleNot = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"rulesJson":"[{\"id\":\"nohole\",\"field\":\"holeCount\",\"min\":1,\"negate\":true}]"}""");
        Assert.Equal([0d, 1d, 3d], Indices(ruleNot));
        using var notDetails = JsonDocument.Parse(ruleNot.Outputs["filterDetails"].Require<string>("filterDetails"));
        Assert.Equal("negated", notDetails.RootElement[2].GetProperty("rules")[0].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task SortingAndMaxCountTruncateWithOriginalIndices()
    {
        var region = SampleRegion();
        var result = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"sortBy":"area","sortOrder":"desc","maxCount":2}""");
        Assert.Equal(4L, result.Outputs["matchedCount"].Require<long>("matchedCount"));
        Assert.Equal(2L, result.Outputs["emittedCount"].Require<long>("emittedCount"));
        Assert.Equal(2L, result.Outputs["count"].Require<long>("count"));
        Assert.True(result.Outputs["truncated"].Require<bool>("truncated"));
        Assert.Equal(2L, result.Outputs["truncatedCount"].Require<long>("truncatedCount"));
        Assert.Equal([3d, 1d], Indices(result));
        var output = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.Equal(2, output.Components.Count);
        Assert.Equal(9, Area(new VisionRegion(20, 20, [output.Components[0]])));
        Assert.Equal(8, Area(new VisionRegion(20, 20, [output.Components[1]])));

        var reverse = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"sortBy":"regionIndex","sortOrder":"desc"}""");
        Assert.Equal([3d, 2d, 1d, 0d], Indices(reverse));
        Assert.False(reverse.Outputs["truncated"].Require<bool>("truncated"));
    }

    [Fact]
    public async Task UnitConversionScalesLengthsAndAreasButNotRatios()
    {
        var region = SampleRegion();
        var result = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"measurementUnit":"mm","scale":0.5,"rulesJson":"[{\"id\":\"a\",\"field\":\"area\",\"min\":0.9,\"max\":1.1},{\"id\":\"w\",\"field\":\"bboxWidth\",\"min\":0.9,\"max\":1.1}]"}""");
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal([0d], Indices(result));
        using (var details = JsonDocument.Parse(result.Outputs["filterDetails"].Require<string>("filterDetails")))
        {
            var rules = details.RootElement[0].GetProperty("rules").EnumerateArray().ToArray();
            Assert.Equal(1.0, rules[0].GetProperty("value").GetDouble(), 9);
            Assert.Equal(1.0, rules[1].GetProperty("value").GetDouble(), 9);
        }
        using (var summary = JsonDocument.Parse(result.Outputs["ruleResultsJson"].Require<string>("ruleResultsJson")))
        {
            Assert.Equal("mm^2", summary.RootElement.GetProperty("areaUnit").GetString());
            Assert.Equal(0.5, summary.RootElement.GetProperty("scale").GetDouble());
        }

        var ratio = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"measurementUnit":"mm","scale":0.5,"rulesJson":"[{\"id\":\"r\",\"field\":\"aspectRatio\",\"min\":2,\"max\":2}]"}""");
        Assert.Equal([1d], Indices(ratio));

        var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(),
            new() { ["region"] = VisionValue.Region(region) }, """{"measurementUnit":"px","scale":0.5}"""));
        Assert.Contains("scale is only applied", invalid.Message);
    }

    [Fact]
    public async Task GrayHoleConvexityOrientationAndIndexRulesWork()
    {
        var region = SampleRegion();
        using var mat = new Mat(20, 20, MatType.CV_8UC1, Scalar.All(100));
        Cv2.Rectangle(mat, new Rect(2, 2, 2, 2), Scalar.All(200), -1);
        Cv2.Rectangle(mat, new Rect(10, 2, 4, 2), Scalar.All(50), -1);
        Cv2.Rectangle(mat, new Rect(2, 10, 3, 3), Scalar.All(150), -1);
        mat.At<byte>(11, 3) = 100; // ring center hole stays background level
        Cv2.Rectangle(mat, new Rect(10, 10, 3, 3), Scalar.All(100), -1);
        using var image = VisionImage.Own(mat.Clone());

        var gray = await Run(new RegionFilterNode(),
            new() { ["region"] = VisionValue.Region(region), ["image"] = VisionValue.Image(image) },
            """{"rulesJson":"[{\"id\":\"g\",\"field\":\"meanGray\",\"min\":140,\"max\":210}]","sortBy":"meanGray","sortOrder":"desc"}""");
        Assert.Equal([0d, 2d], Indices(gray));
        using (var details = JsonDocument.Parse(gray.Outputs["filterDetails"].Require<string>("filterDetails")))
        {
            Assert.Equal(200d, details.RootElement[0].GetProperty("rules")[0].GetProperty("value").GetDouble(), 6);
            Assert.Equal(150d, details.RootElement[2].GetProperty("rules")[0].GetProperty("value").GetDouble(), 6);
        }

        var missingImage = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(),
            new() { ["region"] = VisionValue.Region(region) },
            """{"rulesJson":"[{\"field\":\"meanGray\",\"min\":0}]"}"""));
        Assert.Contains("meanGray", missingImage.Message);

        var holes = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"rulesJson":"[{\"field\":\"holeCount\",\"min\":1}]"}""");
        Assert.Equal([2d], Indices(holes));

        var convex = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"rulesJson":"[{\"field\":\"convexity\",\"min\":0,\"max\":0.95}]"}""");
        Assert.Equal([2d], Indices(convex));

        var orient = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"rulesJson":"[{\"field\":\"orientationDeg\",\"min\":-180,\"max\":180}]"}""");
        Assert.Equal(4L, convex.Outputs["inputCount"].Require<long>("inputCount"));
        Assert.Equal(4L, orient.Outputs["matchedCount"].Require<long>("matchedCount"));

        var indexRule = await Run(new RegionFilterNode(), new() { ["region"] = VisionValue.Region(region) },
            """{"rulesJson":"[{\"field\":\"regionIndex\",\"min\":2,\"max\":3}]"}""");
        Assert.Equal([2d, 3d], Indices(indexRule));
    }

    [Fact]
    public async Task RuleValidationRejectsMalformedAndConflictingInputs()
    {
        var region = SampleRegion();
        var inputs = new Dictionary<string, VisionValue> { ["region"] = VisionValue.Region(region) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(), inputs, """{"rulesJson":"not-json"}"""));
        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(), inputs,
            """{"feature":"area","min":5,"rulesJson":"[{\"field\":\"area\",\"min\":1}]"}"""));
        Assert.Contains("conflicts with non-default legacy", conflict.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(), inputs,
            """{"rulesJson":"[{\"field\":\"area\"}]"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(), inputs,
            """{"rulesJson":"[{\"field\":\"nope\",\"min\":1}]"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(), inputs,
            """{"rulesJson":"[{\"id\":\"a\",\"field\":\"area\",\"min\":1},{\"id\":\"a\",\"field\":\"area\",\"min\":2}]"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(), inputs,
            """{"rulesJson":"[{\"field\":\"circularity\",\"min\":0,\"max\":2}]"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(), inputs,
            """{"rulesJson":"[{\"field\":\"area\",\"min\":1,\"unknown\":2}]"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(), inputs,
            """{"sortBy":"bogus"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new RegionFilterNode(), inputs,
            """{"maxCount":0}"""));
    }
}
