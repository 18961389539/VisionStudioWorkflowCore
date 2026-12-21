using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class FrameTreeNodeTests
{
    private static NodeDefinition Def(string transformsJson, string extraJson = "{}")
    {
        var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(extraJson) ?? [];
        parameters["transformsJson"] = JsonSerializer.SerializeToElement(transformsJson);
        return new NodeDefinition("tree", "coordinate.frameTree", null, null, parameters);
    }

    private static Dictionary<string, object?> Edge(
        string source, string target, double x = 0, double y = 0, double angleDeg = 0, string unit = "mm",
        string? transformKind = null, string? validFrom = null, string? validUntil = null)
    {
        var edge = new Dictionary<string, object?>
        {
            ["sourceFrame"] = source, ["targetFrame"] = target, ["unit"] = unit, ["x"] = x, ["y"] = y, ["angleDeg"] = angleDeg
        };
        if (transformKind is not null) edge["transformKind"] = transformKind;
        if (validFrom is not null) edge["validFrom"] = validFrom;
        if (validUntil is not null) edge["validUntil"] = validUntil;
        return edge;
    }

    private static string Edges(params Dictionary<string, object?>[] edges)
        => JsonSerializer.Serialize(new { schemaVersion = 1, transforms = edges });

    private static async Task<NodeExecutorResult> ExecuteAsync(string transformsJson, string extraJson = "{}")
        => await new FrameTreeNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), Def(transformsJson, extraJson), CancellationToken.None);

    private static async Task<InvalidOperationException> FailAsync(string transformsJson, string extraJson = "{}")
        => await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync(transformsJson, extraJson));

    [Fact]
    public async Task FrameTree_ValidatesParentChildRelationsAndRejectsMultipleParents()
    {
        var multipleParents = Edges(
            Edge("A", "B", 10),
            Edge("A", "C", 20));
        var parentError = await FailAsync(multipleParents);
        Assert.Contains("errorCode=multipleParents", parentError.Message);
        Assert.Contains("frame 'A' has multiple parents", parentError.Message);
        Assert.Contains("'B'", parentError.Message);
        Assert.Contains("'C'", parentError.Message);

        // One parent with several children is a valid tree and reports the single root.
        var valid = await ExecuteAsync(Edges(
            Edge("A", "Root", 10),
            Edge("B", "Root", 20)));
        Assert.Equal(3L, valid.Outputs["frameCount"].Require<long>("frameCount"));
        Assert.Equal(2L, valid.Outputs["transformCount"].Require<long>("transformCount"));
        Assert.Equal(1L, valid.Outputs["rootCount"].Require<long>("rootCount"));
        Assert.Equal("[\"Root\"]", valid.Outputs["roots"].Require<string>("roots"));
        var resolvedPath = valid.Outputs["tree"].Require<VisionFrameTree2D>("tree").Resolve("A", "B").Path;
        Assert.Equal("A -> Root -> B", string.Join(" -> ", resolvedPath));
    }

    [Fact]
    public async Task FrameTree_RejectsClosedLoopsWithTheFullCyclePath()
    {
        // camera -> fixture -> robot -> camera is exactly the forbidden closed loop.
        var loop = Edges(
            Edge("camera", "fixture", 10),
            Edge("fixture", "robot", 10),
            Edge("robot", "camera", 10));
        var error = await FailAsync(loop);
        Assert.Contains("errorCode=cycleDetected", error.Message);
        Assert.Contains("closed loop detected: camera -> fixture -> robot -> camera", error.Message);

        var selfParent = await FailAsync(Edges(Edge("camera", "camera", 10)));
        Assert.Contains("errorCode=cycleDetected", selfParent.Message);
        Assert.Contains("closed loop detected: camera -> camera", selfParent.Message);

        // Two-frame reverse pair is also a closed loop, even when the transforms are exact inverses.
        var reversePair = await FailAsync(Edges(
            Edge("A", "B", 100),
            Edge("B", "A", -100)));
        Assert.Contains("errorCode=cycleDetected", reversePair.Message);
        Assert.Contains("closed loop detected: A -> B -> A", reversePair.Message);
    }

    [Fact]
    public async Task FrameTree_DetectsMultipleRootsUnlessExplicitlyAllowed()
    {
        var forest = Edges(
            Edge("A", "Root1", 10),
            Edge("C", "Root2", 20));
        var error = await FailAsync(forest);
        Assert.Contains("errorCode=multipleRoots", error.Message);
        Assert.Contains("multiple root frames detected", error.Message);
        Assert.Contains("Root1", error.Message);
        Assert.Contains("Root2", error.Message);

        var allowed = await ExecuteAsync(forest, """{"allowMultipleRoots":true}""");
        Assert.Equal(2L, allowed.Outputs["rootCount"].Require<long>("rootCount"));
        Assert.Equal("[\"Root1\",\"Root2\"]", allowed.Outputs["roots"].Require<string>("roots"));
        Assert.Equal(1L, allowed.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Contains("multiple-roots", allowed.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.True(allowed.Outputs["valid"].Require<bool>("valid"));
    }

    [Fact]
    public async Task FrameTree_RejectsDuplicateFrameNamesThatDifferOnlyByCase()
    {
        var collision = Edges(
            Edge("Camera", "Robot", 10),
            Edge("camera", "Fixture", 20));
        var error = await FailAsync(collision);
        Assert.Contains("errorCode=duplicateFrameName", error.Message);
        Assert.Contains("'Camera'", error.Message);
        Assert.Contains("'camera'", error.Message);

        // Reusing the exact same spelling across several edges is normal, not a duplicate-name error.
        var valid = await ExecuteAsync(Edges(
            Edge("Lens", "Camera", 10),
            Edge("Camera", "Robot", 20)));
        Assert.Equal(3L, valid.Outputs["frameCount"].Require<long>("frameCount"));
        Assert.Equal("[\"Robot\"]", valid.Outputs["roots"].Require<string>("roots"));
    }

    [Fact]
    public async Task FrameTree_RecordsVersionTimestampAndDeterministicSnapshotHash()
    {
        var edges = new[]
        {
            Edge("Workpiece", "Fixture", 100, 50, 5),
            Edge("Fixture", "RobotBase", 500, 200, 0)
        };
        var result = await ExecuteAsync(Edges(edges), """{"frameTreeVersion":"rev-7","timestamp":"2026-12-18T10:00:00Z"}""");
        Assert.Equal("rev-7", result.Outputs["frameTreeVersion"].Require<string>("frameTreeVersion"));
        Assert.Equal("2026-12-18T10:00:00.0000000Z", result.Outputs["timestamp"].Require<string>("timestamp"));

        var snapshotJson = result.Outputs["snapshotJson"].Require<string>("snapshotJson");
        var treeHash = result.Outputs["treeHash"].Require<string>("treeHash");
        Assert.Matches("^[0-9a-f]{64}$", treeHash);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotJson))).ToLowerInvariant(), treeHash);

        using (var snapshot = JsonDocument.Parse(snapshotJson))
        {
            var root = snapshot.RootElement;
            Assert.Equal(1, root.GetProperty("snapshotSchemaVersion").GetInt32());
            Assert.Equal(1, root.GetProperty("inputSchemaVersion").GetInt32());
            Assert.Equal("rev-7", root.GetProperty("frameTreeVersion").GetString());
            Assert.Equal("2026-12-18T10:00:00.0000000Z", root.GetProperty("timestamp").GetString());
            Assert.Equal("SHA-256", root.GetProperty("hashAlgorithm").GetString());
            Assert.Equal("RobotBase", root.GetProperty("roots")[0].GetString());
            Assert.Equal(2, root.GetProperty("staticTransformCount").GetInt32());
            Assert.Equal(0, root.GetProperty("dynamicTransformCount").GetInt32());
            // Canonical snapshot sorts transforms by child (sourceFrame): Fixture -> RobotBase, then Workpiece -> Fixture.
            Assert.Equal("Fixture", root.GetProperty("transforms")[0].GetProperty("sourceFrame").GetString());
            Assert.Equal("RobotBase", root.GetProperty("transforms")[0].GetProperty("targetFrame").GetString());
            Assert.Equal("Workpiece", root.GetProperty("transforms")[1].GetProperty("sourceFrame").GetString());
            Assert.Equal("Fixture", root.GetProperty("transforms")[1].GetProperty("targetFrame").GetString());
            Assert.Equal(5d, root.GetProperty("transforms")[1].GetProperty("angleDeg").GetDouble());
        }

        // Snapshot hash ignores input edge order and identical duplicate edges.
        var reordered = Edges(edges[1], edges[0], edges[0]);
        var second = await ExecuteAsync(reordered, """{"frameTreeVersion":"rev-7","timestamp":"2026-12-18T10:00:00Z"}""");
        Assert.Equal(treeHash, second.Outputs["treeHash"].Require<string>("treeHash"));
        Assert.Equal(snapshotJson, second.Outputs["snapshotJson"].Require<string>("snapshotJson"));
        Assert.Equal(1L, second.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Equal(2L, second.Outputs["transformCount"].Require<long>("transformCount"));

        // Version, timestamp and transform changes all change the hash.
        var versionChanged = await ExecuteAsync(Edges(edges), """{"frameTreeVersion":"rev-8","timestamp":"2026-12-18T10:00:00Z"}""");
        Assert.NotEqual(treeHash, versionChanged.Outputs["treeHash"].Require<string>("treeHash"));
        var timestampChanged = await ExecuteAsync(Edges(edges), """{"frameTreeVersion":"rev-7","timestamp":"2026-12-18T10:00:01Z"}""");
        Assert.NotEqual(treeHash, timestampChanged.Outputs["treeHash"].Require<string>("treeHash"));
        var moved = await ExecuteAsync(Edges(Edge("Workpiece", "Fixture", 101, 50, 5), Edge("Fixture", "RobotBase", 500, 200, 0)), """{"frameTreeVersion":"rev-7","timestamp":"2026-12-18T10:00:00Z"}""");
        Assert.NotEqual(treeHash, moved.Outputs["treeHash"].Require<string>("treeHash"));

        var emptyVersion = await FailAsync(Edges(edges), """{"frameTreeVersion":"   "}""");
        Assert.Contains("errorCode=invalidParameter", emptyVersion.Message);
        Assert.Contains("frameTreeVersion must be non-empty", emptyVersion.Message);

        var localTimestamp = await FailAsync(Edges(edges), """{"timestamp":"2026-12-18T10:00:00+08:00"}""");
        Assert.Contains("errorCode=invalidTimestamp", localTimestamp.Message);
        Assert.Contains("UTC", localTimestamp.Message);
    }

    [Fact]
    public async Task FrameTree_DistinguishesStaticAndDynamicTransforms()
    {
        var mixed = Edges(
            Edge("Lens", "Camera", 1),
            Edge("Camera", "Fixture", 2, transformKind: "dynamic"),
            Edge("Fixture", "Robot", 3, transformKind: "static"));
        var result = await ExecuteAsync(mixed);
        Assert.Equal(2L, result.Outputs["staticTransformCount"].Require<long>("staticTransformCount"));
        Assert.Equal(1L, result.Outputs["dynamicTransformCount"].Require<long>("dynamicTransformCount"));
        Assert.True(result.Outputs["hasDynamicTransforms"].Require<bool>("hasDynamicTransforms"));

        using (var snapshot = JsonDocument.Parse(result.Outputs["snapshotJson"].Require<string>("snapshotJson")))
        {
            var bySource = snapshot.RootElement.GetProperty("transforms").EnumerateArray()
                .ToDictionary(t => t.GetProperty("sourceFrame").GetString()!, t => t.GetProperty("transformKind").GetString());
            Assert.Equal("static", bySource["Lens"]);
            Assert.Equal("dynamic", bySource["Camera"]);
            Assert.Equal("static", bySource["Fixture"]);
        }

        using (var visualization = JsonDocument.Parse(result.Outputs["visualizationJson"].Require<string>("visualizationJson")))
        {
            var edges = visualization.RootElement.GetProperty("edges").EnumerateArray().ToArray();
            Assert.Contains(edges, e => e.GetProperty("label").GetString() == "Camera -> Fixture (dynamic)"
                && e.GetProperty("direction").GetString() == "source->target (child->parent)");
        }

        var invalidKind = await FailAsync(Edges(Edge("A", "B", 1, transformKind: "kinematic")));
        Assert.Contains("errorCode=invalidParameter", invalidKind.Message);
        Assert.Contains("invalidTransformKind", invalidKind.Message);
        Assert.Contains("static, dynamic", invalidKind.Message);

        var conflictingDuplicate = await FailAsync(Edges(
            Edge("A", "B", 1, transformKind: "static"),
            Edge("A", "B", 1, transformKind: "dynamic")));
        Assert.Contains("conflicting duplicate edge", conflictingDuplicate.Message);
    }

    [Fact]
    public async Task FrameTree_ValidatesAndEnforcesTransformValidityWindows()
    {
        var windowed = Edges(
            Edge("A", "B", 10, validFrom: "2026-01-01T00:00:00Z", validUntil: "2026-06-01T00:00:00Z"),
            Edge("B", "C", 20));

        var uncheckedResult = await ExecuteAsync(windowed);
        Assert.False(uncheckedResult.Outputs["validityChecked"].Require<bool>("validityChecked"));
        Assert.Equal(string.Empty, uncheckedResult.Outputs["asOf"].Require<string>("asOf"));
        using (var snapshot = JsonDocument.Parse(uncheckedResult.Outputs["snapshotJson"].Require<string>("snapshotJson")))
        {
            var first = snapshot.RootElement.GetProperty("transforms")[0];
            Assert.Equal("2026-01-01T00:00:00.0000000Z", first.GetProperty("validFrom").GetString());
            Assert.Equal("2026-06-01T00:00:00.0000000Z", first.GetProperty("validUntil").GetString());
        }

        // Boundaries are inclusive when evaluated at asOf.
        var active = await ExecuteAsync(windowed, """{"asOf":"2026-06-01T00:00:00Z"}""");
        Assert.True(active.Outputs["validityChecked"].Require<bool>("validityChecked"));
        Assert.Equal("2026-06-01T00:00:00.0000000Z", active.Outputs["asOf"].Require<string>("asOf"));

        var expired = await FailAsync(windowed, """{"asOf":"2026-06-01T00:00:01Z"}""");
        Assert.Contains("errorCode=transformExpired", expired.Message);
        Assert.Contains("expired", expired.Message);
        Assert.Contains("A->B", expired.Message);
        Assert.Contains("2026-06-01T00:00:00.0000000Z", expired.Message);

        var future = await FailAsync(windowed, """{"asOf":"2025-12-31T23:59:59Z"}""");
        Assert.Contains("errorCode=transformNotYetValid", future.Message);
        Assert.Contains("not yet valid", future.Message);

        var invalidRange = await FailAsync(Edges(Edge("A", "B", 10,
            validFrom: "2026-06-01T00:00:00Z", validUntil: "2026-01-01T00:00:00Z")));
        Assert.Contains("errorCode=invalidValidity", invalidRange.Message);
        Assert.Contains("later than validUntil", invalidRange.Message);

        var nonUtcValidity = await FailAsync(Edges(Edge("A", "B", 10, validFrom: "2026-01-01T08:00:00+08:00")));
        Assert.Contains("errorCode=invalidTimestamp", nonUtcValidity.Message);
        Assert.Contains("UTC", nonUtcValidity.Message);

        var badAsOf = await FailAsync(windowed, """{"asOf":"not-a-time"}""");
        Assert.Contains("errorCode=invalidTimestamp", badAsOf.Message);
    }

    [Fact]
    public async Task FrameTree_EmitsVisualizationAndDeletionImpactAnalysis()
    {
        // RobotBase is the single root; two branches: RobotBase -> Fixture -> Workpiece and RobotBase -> Tool.
        var result = await ExecuteAsync(Edges(
            Edge("Workpiece", "Fixture", 10),
            Edge("Fixture", "RobotBase", 20),
            Edge("Tool", "RobotBase", 30),
            Edge("Laser", "Fixture", 40),
            Edge("Fixture", "RobotBase", 20)));
        // The duplicate identical edge was removed, so there is exactly one warning (duplicate-edges-removed).
        Assert.Equal(1L, result.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Equal("[\"RobotBase\"]", result.Outputs["roots"].Require<string>("roots"));

        using (var visualization = JsonDocument.Parse(result.Outputs["visualizationJson"].Require<string>("visualizationJson")))
        {
            var vis = visualization.RootElement;
            Assert.Equal("frame-tree-visualization/v1", vis.GetProperty("format").GetString());
            Assert.Equal("RobotBase", vis.GetProperty("roots")[0].GetString());
            var nodes = vis.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("name").GetString()!);
            Assert.Equal(5, nodes.Count);
            Assert.Equal(0, nodes["RobotBase"].GetProperty("depth").GetInt32());
            Assert.Equal(1, nodes["Fixture"].GetProperty("depth").GetInt32());
            Assert.Equal(2, nodes["Workpiece"].GetProperty("depth").GetInt32());
            Assert.Equal("Fixture", nodes["Workpiece"].GetProperty("parent").GetString());
            Assert.Equal(2, nodes["Fixture"].GetProperty("children").GetArrayLength());
            var edges = vis.GetProperty("edges").EnumerateArray().ToArray();
            Assert.Equal(4, edges.Length);
            Assert.All(edges, e => Assert.Equal("static", e.GetProperty("transformKind").GetString()));
        }

        using (var impact = JsonDocument.Parse(result.Outputs["deletionImpactJson"].Require<string>("deletionImpactJson")))
        {
            var byFrame = impact.RootElement.EnumerateArray().ToDictionary(item => item.GetProperty("frame").GetString()!);
            Assert.Equal(5, byFrame.Count);

            var fixture = byFrame["Fixture"];
            Assert.Equal(3, fixture.GetProperty("removedTransformCount").GetInt32()); // Workpiece->Fixture, Laser->Fixture, Fixture->RobotBase
            Assert.Equal(2, fixture.GetProperty("detachedFrameCount").GetInt32());
            var detached = fixture.GetProperty("detachedFrames").EnumerateArray().Select(x => x.GetString()).OrderBy(x => x).ToArray();
            Assert.Equal(new[] { "Laser", "Workpiece" }, detached);
            Assert.Equal(new[] { "RobotBase" }, fixture.GetProperty("survivingRoots").EnumerateArray().Select(x => x.GetString()).ToArray());

            var root = byFrame["RobotBase"];
            Assert.Equal(2, root.GetProperty("removedTransformCount").GetInt32());
            Assert.Equal(4, root.GetProperty("detachedFrameCount").GetInt32());
            Assert.Empty(root.GetProperty("survivingRoots").EnumerateArray().ToArray());

            var leaf = byFrame["Workpiece"];
            Assert.Equal(1, leaf.GetProperty("removedTransformCount").GetInt32());
            Assert.Equal(0, leaf.GetProperty("detachedFrameCount").GetInt32());
            Assert.Equal(new[] { "RobotBase" }, leaf.GetProperty("survivingRoots").EnumerateArray().Select(x => x.GetString()).ToArray());
        }
    }

    [Fact]
    public async Task FrameTree_ValidatesOutputsThroughDispatcherAndDeclaredCatalog()
    {
        var catalog = BuiltInNodeCatalog.Require("coordinate.frameTree");
        using var registry = new VisionNodeRegistry();
        registry.Register(catalog, new FrameTreeNode(), "test");
        var dispatcher = new VisionNodeDispatcher(registry);
        var result = await dispatcher.ExecuteAsync(
            Def(Edges(Edge("Workpiece", "Fixture", 100), Edge("Fixture", "RobotBase", 50)), """{"frameTreeVersion":"v2"}"""),
            new Dictionary<string, VisionValue>(), null, CancellationToken.None);

        foreach (var port in new[] { "tree", "frames", "roots", "rootCount", "frameTreeVersion", "timestamp", "asOf",
                     "staticTransformCount", "dynamicTransformCount", "hasDynamicTransforms", "validityChecked",
                     "snapshotJson", "treeHash", "visualizationJson", "deletionImpactJson" })
            Assert.True(result.Outputs.ContainsKey(port), $"missing output {port}");
        Assert.Equal("none", result.Outputs["errorCode"].Require<string>("errorCode"));
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.False(result.Outputs.ContainsKey("sourceFrame"));
        Assert.False(result.Outputs.ContainsKey("targetFrame"));
        Assert.Equal(result.Outputs["diagnostics"].Require<string>("diagnostics"), result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
    }
}
