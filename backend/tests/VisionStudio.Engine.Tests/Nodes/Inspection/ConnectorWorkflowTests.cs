using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class ConnectorWorkflowTests
{
    private static string Build12PinReferenceJson(string version = "v1.0") => JsonSerializer.Serialize(new
    {
        schemaVersion = 1,
        frame = "Workpiece",
        unit = "mm",
        product = "J12-CONN",
        version,
        items = Enumerable.Range(0, 12).Select(i => new
        {
            id = $"P{i + 1:D2}",
            x = i * 2.54,
            y = 0.0,
            @class = "PIN"
        })
    });

    private static string Build12PinRulesJson(string version = "v1.0")
    {
        var ids = Enumerable.Range(0, 12).Select(i => $"P{i + 1:D2}").ToArray();
        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            frame = "Workpiece",
            unit = "mm",
            ruleVersion = version,
            rules = new object[]
            {
                new { id = "R1_REQ", kind = "required", ids },
                new { id = "R2_EXTRA", kind = "extraCount", max = 0 },
                new { id = "R3_POS", kind = "position", ids, maxDistance = 0.10 },
                new { id = "R4_EQ", kind = "equalSpacing", ids, nominalSpacing = 2.54, tolerance = 0.05 }
            }
        });
    }

    [Fact]
    public async Task B07_FirstRuleNg_SubsequentOk_ParallelJoinRemainsNgAndReviewNotOverwritten()
    {
        var refJson = Build12PinReferenceJson();
        var rulesJson = Build12PinRulesJson();

        // Branch 1: P01 shifted by 0.25mm (R3_POS NG), remaining pins nominal (OK)
        var measuredNg = Enumerable.Range(0, 12)
            .Select(i => new VisionPoint2D(i == 0 ? 0.25 : i * 2.54, 0.0))
            .ToArray();
        var metaJson = JsonSerializer.Serialize(new
        {
            frame = "Workpiece",
            unit = "mm",
            provenance = "measure.bestFitAlign#1",
            items = Enumerable.Range(0, 12).Select(i => new { originalIndex = i, @class = "PIN" })
        });

        var assignNode = new NodeDefinition("assign1", "match.assignment", null, null, new Dictionary<string, JsonElement>
        {
            ["referenceJson"] = JsonSerializer.SerializeToElement(refJson),
            ["maxDistance"] = JsonSerializer.SerializeToElement(0.80)
        });
        var assignNgRes = await new AssignmentNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["measuredPoints"] = VisionValue.PointList(measuredNg),
                ["measuredMetaJson"] = VisionValue.String(metaJson)
            }),
            assignNode,
            CancellationToken.None);

        var inspectNode = new NodeDefinition("inspect1", "inspection.assemblyRelation", null, null, new Dictionary<string, JsonElement>
        {
            ["rulesJson"] = JsonSerializer.SerializeToElement(rulesJson),
            ["referenceJson"] = JsonSerializer.SerializeToElement(refJson)
        });
        var inspectNgRes = await new AssemblyRelationNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["pairsJson"] = assignNgRes.Outputs["pairsJson"],
                ["unmatchedReferenceJson"] = assignNgRes.Outputs["unmatchedReferenceJson"],
                ["unmatchedDetectedJson"] = assignNgRes.Outputs["unmatchedDetectedJson"],
                ["assignmentValid"] = assignNgRes.Outputs["assignmentValid"],
                ["ambiguous"] = assignNgRes.Outputs["ambiguous"],
                ["reason"] = assignNgRes.Outputs["reason"]
            }),
            inspectNode,
            CancellationToken.None);

        Assert.Equal("NG", inspectNgRes.Outputs["decision"].Require<string>("decision"));

        // Branch 2: all nominal -> OK
        var measuredOk = Enumerable.Range(0, 12).Select(i => new VisionPoint2D(i * 2.54, 0.0)).ToArray();
        var assignOkRes = await new AssignmentNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["measuredPoints"] = VisionValue.PointList(measuredOk),
                ["measuredMetaJson"] = VisionValue.String(metaJson)
            }),
            assignNode,
            CancellationToken.None);
        var inspectOkRes = await new AssemblyRelationNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["pairsJson"] = assignOkRes.Outputs["pairsJson"],
                ["unmatchedReferenceJson"] = assignOkRes.Outputs["unmatchedReferenceJson"],
                ["unmatchedDetectedJson"] = assignOkRes.Outputs["unmatchedDetectedJson"],
                ["assignmentValid"] = assignOkRes.Outputs["assignmentValid"],
                ["ambiguous"] = assignOkRes.Outputs["ambiguous"],
                ["reason"] = assignOkRes.Outputs["reason"]
            }),
            inspectNode,
            CancellationToken.None);

        Assert.Equal("OK", inspectOkRes.Outputs["decision"].Require<string>("decision"));

        // Parallel merge via FlowResult / ParallelDispositionTracker: NG is sticky over OK and REVIEW.
        var region = new StructuredControlRegion(
            ControlNodeId: "p1",
            Kind: "Parallel",
            JoinNodeId: "join1",
            Depth: 0,
            BranchNodeIds: new Dictionary<string, IReadOnlyList<string>>
            {
                ["branchNg"] = ["resNg"],
                ["branchReview"] = ["resReview"],
                ["branchOk"] = ["resOk"]
            });
        var tracker = ParallelDispositionTracker.FromRegions([region]);
        tracker.BeginRegionRun("p1");
        tracker.ContributeBranchDisposition("p1", "branchNg", "NG", ParallelDispositionKind.Fail);
        tracker.ContributeBranchDisposition("p1", "branchReview", "REVIEW", ParallelDispositionKind.Review);
        tracker.ContributeBranchDisposition("p1", "branchOk", "OK", ParallelDispositionKind.Pass);

        var regionView = tracker.RegionForJoin("join1")!;
        var (aggregate, satisfied) = ParallelDispositionTracker.Evaluate(
            regionView,
            tracker.BranchDispositions("p1"),
            0,
            ParallelMergePolicies.AnyNg,
            tracker.BranchDispositionKinds("p1"));

        Assert.Equal("NG", aggregate);
        Assert.False(satisfied);
        Assert.Equal("NG", tracker.GetBranchDisposition("p1", "branchNg"));
        Assert.Equal("REVIEW", tracker.GetBranchDisposition("p1", "branchReview"));
        Assert.Equal("OK", tracker.GetBranchDisposition("p1", "branchOk"));
        Assert.Equal("NG", ParallelDispositionTracker.Combine("NG", "OK"));
        Assert.Equal("REVIEW", ParallelDispositionTracker.Combine("REVIEW", "OK"));
    }

    [Fact]
    public async Task ConnectorRecipe_ExportImportRoundtrip_PreservesResult()
    {
        var workflow = new WorkflowDefinition(
            Id: "wf-connector-12pin",
            Name: "12-Pin Connector Assembly",
            Nodes:
            [
                new NodeDefinition("assign1", "match.assignment", null, null, new Dictionary<string, JsonElement>
                {
                    ["referenceJson"] = JsonSerializer.SerializeToElement(Build12PinReferenceJson()),
                    ["maxDistance"] = JsonSerializer.SerializeToElement(0.80)
                }),
                new NodeDefinition("inspect1", "inspection.assemblyRelation", null, null, new Dictionary<string, JsonElement>
                {
                    ["rulesJson"] = JsonSerializer.SerializeToElement(Build12PinRulesJson()),
                    ["referenceJson"] = JsonSerializer.SerializeToElement(Build12PinReferenceJson())
                })
            ],
            Edges:
            [
                new EdgeDefinition("e1", "assign1", "next", "inspect1", "exec"),
                new EdgeDefinition("e2", "assign1", "pairsJson", "inspect1", "pairsJson")
            ]);

        var exportedJson = JsonSerializer.Serialize(workflow);
        var reimported = JsonSerializer.Deserialize<WorkflowDefinition>(exportedJson);
        Assert.NotNull(reimported);
        Assert.Equal(workflow.Nodes.Count, reimported!.Nodes.Count);
        Assert.Equal(workflow.Edges.Count, reimported.Edges.Count);

        var reimportedAssign = reimported.Nodes.Single(n => n.Id == "assign1");
        Assert.Equal(0.80, reimportedAssign.GetDouble("maxDistance", 0), 9);

        var measured = Enumerable.Range(0, 12).Select(i => new VisionPoint2D(i * 2.54, 0.0)).ToArray();
        var metaJson = JsonSerializer.Serialize(new
        {
            frame = "Workpiece",
            unit = "mm",
            provenance = "measure.bestFitAlign#1",
            items = Enumerable.Range(0, 12).Select(i => new { originalIndex = i, @class = "PIN" })
        });
        var assignRes = await new AssignmentNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["measuredPoints"] = VisionValue.PointList(measured),
                ["measuredMetaJson"] = VisionValue.String(metaJson)
            }),
            reimportedAssign,
            CancellationToken.None);

        var reimportedInspect = reimported.Nodes.Single(n => n.Id == "inspect1");
        var inspectRes = await new AssemblyRelationNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["pairsJson"] = assignRes.Outputs["pairsJson"],
                ["unmatchedReferenceJson"] = assignRes.Outputs["unmatchedReferenceJson"],
                ["unmatchedDetectedJson"] = assignRes.Outputs["unmatchedDetectedJson"],
                ["assignmentValid"] = assignRes.Outputs["assignmentValid"],
                ["ambiguous"] = assignRes.Outputs["ambiguous"]
            }),
            reimportedInspect,
            CancellationToken.None);

        Assert.Equal("OK", inspectRes.Outputs["decision"].Require<string>("decision"));
    }
}
