using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class AssignmentNodeTests
{
    private const string RefJson3 = """
    {
      "schemaVersion": 1,
      "frame": "Workpiece",
      "unit": "mm",
      "product": "J3",
      "items": [
        {"id":"P01","x":0,"y":0,"class":"PIN"},
        {"id":"P02","x":2.54,"y":0,"class":"PIN"},
        {"id":"P03","x":5.08,"y":0,"class":"PIN"}
      ]
    }
    """;

    private static NodeDefinition BuildNode(Dictionary<string, object?> parameters)
    {
        var jsonParams = parameters.ToDictionary(
            kv => kv.Key,
            kv => JsonSerializer.SerializeToElement(kv.Value));
        return new NodeDefinition("assign1", "match.assignment", null, null, jsonParams);
    }

    [Fact]
    public async Task BlobDetectionChain_ExplicitAnchorChoice_RecordedInDiagnostics()
    {
        // Blob path populates X/Y as bbox top-left and Circle.X/Y as fitted center.
        var detections = new[]
        {
            new VisionDetection(0, X: -0.5, Y: -0.5, Width: 1.0, Height: 1.0, Area: 1, Perimeter: 4, Circularity: 1,
                Circle: new VisionCircle(0.0, 0.0, 0.5),
                BoundingBox: new VisionRectangle2D(-0.5, -0.5, 1.0, 1.0)),
            new VisionDetection(1, X: 2.04, Y: -0.5, Width: 1.0, Height: 1.0, Area: 1, Perimeter: 4, Circularity: 1,
                Circle: new VisionCircle(2.54, 0.0, 0.5),
                BoundingBox: new VisionRectangle2D(2.04, -0.5, 1.0, 1.0)),
            new VisionDetection(2, X: 4.58, Y: -0.5, Width: 1.0, Height: 1.0, Area: 1, Perimeter: 4, Circularity: 1,
                Circle: new VisionCircle(5.08, 0.0, 0.5),
                BoundingBox: new VisionRectangle2D(4.58, -0.5, 1.0, 1.0))
        };

        var node = BuildNode(new()
        {
            ["referenceJson"] = RefJson3,
            ["anchor"] = "circleCenter",
            ["classPolicy"] = "ignore",
            ["maxDistance"] = 0.80
        });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections)
        });

        var result = await new AssignmentNode().ExecuteAsync(ctx, node, CancellationToken.None);
        Assert.True(result.Outputs["assignmentValid"].Require<bool>("assignmentValid"));
        Assert.Equal(3L, result.Outputs["matchedCount"].Require<long>("matchedCount"));
        Assert.Equal(0.0, result.Outputs["totalCost"].Require<double>("totalCost"), 9);
        Assert.Contains("\"anchorUsed\":\"circlecenter\"", result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.NotNull(result.Overlays);
        Assert.Equal(3, result.Overlays!.Count(o => o.Stroke == "#52c41a"));

        // Switching anchor to bboxTopLeft shifts every detection by (-0.5, -0.5), distance sqrt(0.5) ≈ 0.7071
        var topLeftNode = BuildNode(new()
        {
            ["referenceJson"] = RefJson3,
            ["anchor"] = "bboxTopLeft",
            ["classPolicy"] = "ignore",
            ["maxDistance"] = 0.80
        });
        var topLeftResult = await new AssignmentNode().ExecuteAsync(ctx, topLeftNode, CancellationToken.None);
        Assert.Equal(3L, topLeftResult.Outputs["matchedCount"].Require<long>("matchedCount"));
        Assert.True(topLeftResult.Outputs["totalCost"].Require<double>("totalCost") > 2.0);
        Assert.Contains("\"anchorUsed\":\"bboxtopleft\"", topLeftResult.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task OnnxDetectionChain_RespectsClassPolicyStrict()
    {
        var detections = new[]
        {
            new VisionDetection(0, 0, 0, 0.5, 0.5, 0.25, 2, 1, new VisionCircle(0, 0, 0.25), new VisionRectangle2D(-0.25, -0.25, 0.5, 0.5), ClassId: 1, Confidence: 0.95),
            new VisionDetection(1, 2.54, 0, 0.5, 0.5, 0.25, 2, 1, new VisionCircle(2.54, 0, 0.25), new VisionRectangle2D(2.29, -0.25, 0.5, 0.5), ClassId: 2, Confidence: 0.91)
        };

        var metaJson = """{"frame":"Workpiece","unit":"mm","provenance":"onnx","items":[{"originalIndex":0,"class":"PIN"},{"originalIndex":1,"class":"OTHER"}]}""";
        var node = BuildNode(new()
        {
            ["referenceJson"] = RefJson3,
            ["anchor"] = "circleCenter",
            ["classPolicy"] = "strict",
            ["measuredMetaJson"] = metaJson,
            ["maxDistance"] = 0.80
        });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections)
        });

        var result = await new AssignmentNode().ExecuteAsync(ctx, node, CancellationToken.None);
        Assert.True(result.Outputs["assignmentValid"].Require<bool>("assignmentValid"));
        Assert.Equal(1L, result.Outputs["matchedCount"].Require<long>("matchedCount"));
        Assert.Equal(2L, result.Outputs["missingCount"].Require<long>("missingCount"));
        Assert.Equal(1L, result.Outputs["extraCount"].Require<long>("extraCount"));
        Assert.NotNull(result.Overlays);
        Assert.Contains(result.Overlays!, o => o.Stroke == "#ff4d4f"); // missing red circle
        Assert.Contains(result.Overlays!, o => o.Stroke == "#fa8c16"); // extra orange box
    }

    [Fact]
    public async Task PointListChain_RequiresProvenanceInPhysicalMm()
    {
        var points = new[]
        {
            new VisionPoint2D(0, 0),
            new VisionPoint2D(2.54, 0),
            new VisionPoint2D(5.08, 0)
        };

        var nodeNoMeta = BuildNode(new()
        {
            ["referenceJson"] = RefJson3,
            ["measuredUnit"] = "mm",
            ["maxDistance"] = 0.80
        });
        var ctxNoMeta = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["measuredPoints"] = VisionValue.PointList(points)
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AssignmentNode().ExecuteAsync(ctxNoMeta, nodeNoMeta, CancellationToken.None).AsTask());

        var metaJson = """{"frame":"Workpiece","unit":"mm","provenance":"measure.bestFitAlign#1","items":[{"originalIndex":0,"class":"PIN"},{"originalIndex":1,"class":"PIN"},{"originalIndex":2,"class":"PIN"}]}""";
        var ctxWithMeta = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["measuredPoints"] = VisionValue.PointList(points),
            ["measuredMetaJson"] = VisionValue.String(metaJson)
        });

        var result = await new AssignmentNode().ExecuteAsync(ctxWithMeta, nodeNoMeta, CancellationToken.None);
        Assert.True(result.Outputs["assignmentValid"].Require<bool>("assignmentValid"));
        Assert.Equal(3L, result.Outputs["matchedCount"].Require<long>("matchedCount"));
    }

    [Fact]
    public async Task TruncatedOrInvalidAlignmentOrUnitMismatch_HandledSafely()
    {
        var detections = Array.Empty<VisionDetection>();
        var node = BuildNode(new() { ["referenceJson"] = RefJson3, ["maxDistance"] = 0.80 });

        var truncCtx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections),
            ["inputTruncated"] = VisionValue.Boolean(true)
        });
        var truncRes = await new AssignmentNode().ExecuteAsync(truncCtx, node, CancellationToken.None);
        Assert.False(truncRes.Outputs["assignmentValid"].Require<bool>("assignmentValid"));
        Assert.Equal("input-truncated", truncRes.Outputs["reason"].Require<string>("reason"));

        var alignCtx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections),
            ["alignmentValid"] = VisionValue.Boolean(false)
        });
        var alignRes = await new AssignmentNode().ExecuteAsync(alignCtx, node, CancellationToken.None);
        Assert.False(alignRes.Outputs["assignmentValid"].Require<bool>("assignmentValid"));
        Assert.Equal("alignment-invalid", alignRes.Outputs["reason"].Require<string>("reason"));

        var unitMismatchNode = BuildNode(new()
        {
            ["referenceJson"] = RefJson3,
            ["measuredUnit"] = "px",
            ["maxDistance"] = 0.80
        });
        var unitCtx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections)
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AssignmentNode().ExecuteAsync(unitCtx, unitMismatchNode, CancellationToken.None).AsTask());
    }
}
