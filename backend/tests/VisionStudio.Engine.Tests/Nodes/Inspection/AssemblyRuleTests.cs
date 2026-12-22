using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Inspection;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class AssemblyRuleTests
{
    private const string Ref3Json = """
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

    private const string Rules3Json = """
    {
      "schemaVersion": 1,
      "frame": "Workpiece",
      "unit": "mm",
      "rules": [
        {"id":"R1","kind":"required","ids":["P01","P02","P03"]},
        {"id":"R2","kind":"extraCount","max":0},
        {"id":"R3","kind":"position","ids":["P01","P02","P03"],"maxDistance":0.10},
        {"id":"R4","kind":"distance","a":"P01","b":"P02","nominal":2.54,"tolerance":0.05}
      ]
    }
    """;

    private static async Task<(NodeExecutorResult Assign, NodeExecutorResult Inspect)> RunPipeline(
        string refJson,
        string rulesJson,
        IReadOnlyList<VisionPoint2D> measured,
        double maxDistance = 0.80,
        bool captureValid = true,
        bool alignmentValid = true,
        bool inputTruncated = false)
    {
        var metaItems = measured.Select((_, i) => new { originalIndex = i, @class = "PIN" }).ToArray();
        var metaJson = JsonSerializer.Serialize(new { frame = "Workpiece", unit = "mm", provenance = "test", items = metaItems });

        var assignNode = new NodeDefinition("a1", "match.assignment", null, null, new Dictionary<string, JsonElement>
        {
            ["referenceJson"] = JsonSerializer.SerializeToElement(refJson),
            ["maxDistance"] = JsonSerializer.SerializeToElement(maxDistance),
            ["classPolicy"] = JsonSerializer.SerializeToElement("ignore")
        });

        var assignCtx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["measuredPoints"] = VisionValue.PointList(measured),
            ["measuredMetaJson"] = VisionValue.String(metaJson),
            ["captureValid"] = VisionValue.Boolean(captureValid),
            ["alignmentValid"] = VisionValue.Boolean(alignmentValid),
            ["inputTruncated"] = VisionValue.Boolean(inputTruncated)
        });

        var assignRes = await new AssignmentNode().ExecuteAsync(assignCtx, assignNode, CancellationToken.None);

        var inspectNode = new NodeDefinition("i1", "inspection.assemblyRelation", null, null, new Dictionary<string, JsonElement>
        {
            ["rulesJson"] = JsonSerializer.SerializeToElement(rulesJson),
            ["referenceJson"] = JsonSerializer.SerializeToElement(refJson)
        });

        var inspectCtx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["pairsJson"] = assignRes.Outputs["pairsJson"],
            ["unmatchedReferenceJson"] = assignRes.Outputs["unmatchedReferenceJson"],
            ["unmatchedDetectedJson"] = assignRes.Outputs["unmatchedDetectedJson"],
            ["assignmentValid"] = assignRes.Outputs["assignmentValid"],
            ["ambiguous"] = assignRes.Outputs["ambiguous"],
            ["reason"] = assignRes.Outputs["reason"]
        });

        var inspectRes = await new AssemblyRelationNode().ExecuteAsync(inspectCtx, inspectNode, CancellationToken.None);
        return (assignRes, inspectRes);
    }

    [Fact]
    public async Task B01_ThreePinsNominal_ReturnsOkAll4RulesPass()
    {
        var measured = new[]
        {
            new VisionPoint2D(0.0, 0.0),
            new VisionPoint2D(2.54, 0.0),
            new VisionPoint2D(5.08, 0.0)
        };
        var (_, inspect) = await RunPipeline(Ref3Json, Rules3Json, measured);

        Assert.True(inspect.Outputs["pass"].Require<bool>("pass"));
        Assert.False(inspect.Outputs["review"].Require<bool>("review"));
        Assert.Equal("OK", inspect.Outputs["decision"].Require<string>("decision"));
        Assert.Equal(0L, inspect.Outputs["failedRuleCount"].Require<long>("failedRuleCount"));
    }

    [Fact]
    public async Task B02_BoundaryValues_249And259Pass_25901FailsR4Only()
    {
        var ok1 = await RunPipeline(Ref3Json, Rules3Json,
            [new VisionPoint2D(0, 0), new VisionPoint2D(2.49, 0), new VisionPoint2D(5.08, 0)]);
        Assert.Equal("OK", ok1.Inspect.Outputs["decision"].Require<string>("decision"));

        var ok2 = await RunPipeline(Ref3Json, Rules3Json,
            [new VisionPoint2D(0, 0), new VisionPoint2D(2.59, 0), new VisionPoint2D(5.08, 0)]);
        Assert.Equal("OK", ok2.Inspect.Outputs["decision"].Require<string>("decision"));

        var ng = await RunPipeline(Ref3Json, Rules3Json,
            [new VisionPoint2D(0, 0), new VisionPoint2D(2.5901, 0), new VisionPoint2D(5.08, 0)]);
        Assert.Equal("NG", ng.Inspect.Outputs["decision"].Require<string>("decision"));
        Assert.Equal(1L, ng.Inspect.Outputs["failedRuleCount"].Require<long>("failedRuleCount"));
        Assert.Contains("\"R4\"", ng.Inspect.Outputs["failedRulesJson"].Require<string>("failedRulesJson"));
    }

    [Fact]
    public async Task B03_MissingP02AndExtraFarPoint_FailsR1R2_SkipsR4_ReturnsNg()
    {
        var measured = new[]
        {
            new VisionPoint2D(0.0, 0.0),
            new VisionPoint2D(5.08, 0.0),
            new VisionPoint2D(40.0, 0.0)
        };
        var (_, inspect) = await RunPipeline(Ref3Json, Rules3Json, measured);

        Assert.Equal("NG", inspect.Outputs["decision"].Require<string>("decision"));
        Assert.False(inspect.Outputs["pass"].Require<bool>("pass"));
        var failed = inspect.Outputs["failedRulesJson"].Require<string>("failedRulesJson");
        Assert.Contains("R1", failed);
        Assert.Contains("R2", failed);
        Assert.DoesNotContain("R4", failed);
        var skipped = inspect.Outputs["skippedRulesJson"].Require<string>("skippedRulesJson");
        Assert.Contains("R4", skipped);
        Assert.Contains("skippedDependency", skipped);
    }

    [Fact]
    public async Task B04_12PinP06Shifted020_PositionRuleNgWithoutMissingPart()
    {
        var ref12 = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            frame = "Workpiece",
            unit = "mm",
            product = "J12",
            items = Enumerable.Range(0, 12).Select(i => new { id = $"P{i + 1:D2}", x = i * 2.54, y = 0.0, @class = "PIN" })
        });
        var ids12 = Enumerable.Range(0, 12).Select(i => $"P{i + 1:D2}").ToArray();
        var rules12 = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            frame = "Workpiece",
            unit = "mm",
            rules = new object[]
            {
                new { id = "R_REQ", kind = "required", ids = ids12 },
                new { id = "R_POS", kind = "position", ids = ids12, maxDistance = 0.10 }
            }
        });
        var measured = Enumerable.Range(0, 12)
            .Select(i => new VisionPoint2D(i == 5 ? i * 2.54 + 0.20 : i * 2.54, 0.0))
            .ToArray();

        var (assign, inspect) = await RunPipeline(ref12, rules12, measured, maxDistance: 0.80);
        Assert.Equal(12L, assign.Outputs["matchedCount"].Require<long>("matchedCount"));
        Assert.Equal(0L, assign.Outputs["missingCount"].Require<long>("missingCount"));
        Assert.Equal("NG", inspect.Outputs["decision"].Require<string>("decision"));
        Assert.Contains("R_POS", inspect.Outputs["failedRulesJson"].Require<string>("failedRulesJson"));
        Assert.DoesNotContain("R_REQ", inspect.Outputs["failedRulesJson"].Require<string>("failedRulesJson"));
    }

    [Fact]
    public async Task B05_AmbiguousTruncatedInvalidAlignment_EachReturnsReview()
    {
        // 1. Ambiguous
        var ambRef = """{"schemaVersion":1,"frame":"Workpiece","unit":"mm","items":[{"id":"P01","x":0,"y":0},{"id":"P02","x":2,"y":0}]}""";
        var ambRules = """{"schemaVersion":1,"frame":"Workpiece","unit":"mm","rules":[{"id":"R_CNT","kind":"count","min":1,"max":2}]}""";
        var (_, ambInspect) = await RunPipeline(ambRef, ambRules, [new VisionPoint2D(1.0, 0.0)], maxDistance: 1.5);
        Assert.Equal("REVIEW", ambInspect.Outputs["decision"].Require<string>("decision"));
        Assert.True(ambInspect.Outputs["review"].Require<bool>("review"));

        // 2. Truncated
        var (_, truncInspect) = await RunPipeline(Ref3Json, Rules3Json, [], inputTruncated: true);
        Assert.Equal("REVIEW", truncInspect.Outputs["decision"].Require<string>("decision"));
        Assert.True(truncInspect.Outputs["review"].Require<bool>("review"));

        // 3. Invalid alignment
        var (_, alignInspect) = await RunPipeline(Ref3Json, Rules3Json, [], alignmentValid: false);
        Assert.Equal("REVIEW", alignInspect.Outputs["decision"].Require<string>("decision"));
        Assert.True(alignInspect.Outputs["review"].Require<bool>("review"));
    }

    [Fact]
    public void B06_UnknownIdOrUnitMismatchOrScript_CompileFails_AndRoundtripPreservesSemantics()
    {
        var unknownIdRules = """{"schemaVersion":1,"frame":"Workpiece","unit":"mm","rules":[{"id":"R1","kind":"required","ids":["P99"]}]}""";
        var r1 = AssemblyRuleCompiler.Compile(unknownIdRules, Ref3Json);
        Assert.False(r1.Success);
        Assert.Contains(r1.Errors, e => e.Contains("P99"));

        var unitMismatchRules = """{"schemaVersion":1,"frame":"Workpiece","unit":"px","rules":[{"id":"R1","kind":"required","ids":["P01"]}]}""";
        var r2 = AssemblyRuleCompiler.Compile(unitMismatchRules, Ref3Json);
        Assert.False(r2.Success);
        Assert.Contains(r2.Errors, e => e.Contains("Unit mismatch"));

        var scriptRules = """{"schemaVersion":1,"frame":"Workpiece","unit":"mm","script":"1+1","rules":[{"id":"R1","kind":"required","ids":["P01"]}]}""";
        var r3 = AssemblyRuleCompiler.Compile(scriptRules, Ref3Json);
        Assert.False(r3.Success);

        // JSON roundtrip preserves semantics
        var okCompile = AssemblyRuleCompiler.Compile(Rules3Json, Ref3Json);
        Assert.True(okCompile.Success);
        var roundtrippedJson = JsonSerializer.Serialize(new
        {
            schemaVersion = okCompile.RuleSet!.SchemaVersion,
            frame = okCompile.RuleSet.Frame,
            unit = okCompile.RuleSet.Unit,
            rules = okCompile.RuleSet.Rules.Select(r => new
            {
                id = r.Id,
                kind = char.ToLowerInvariant(r.Kind.ToString()[0]) + r.Kind.ToString()[1..],
                ids = r.Ids,
                a = r.A,
                b = r.B,
                maxDistance = r.MaxDistance,
                nominal = r.Nominal,
                tolerance = r.Tolerance,
                min = r.Min,
                max = r.Max
            })
        });
        var recompiled = AssemblyRuleCompiler.Compile(roundtrippedJson, Ref3Json);
        Assert.True(recompiled.Success);
        Assert.Equal(okCompile.RuleSet.Rules.Count, recompiled.RuleSet!.Rules.Count);
    }
}
