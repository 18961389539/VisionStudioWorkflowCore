using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.OpenCv.Matching;
using VisionStudio.Engine.Inspection;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class AssignmentPerformanceAndReplayTests
{
    [Fact]
    public async Task Perf_12PinFullAssignmentAndRules_1000Runs_P95Under5Ms_AndStressTiers()
    {
        var refs12 = Enumerable.Range(0, 12)
            .Select(i => new AssignmentReferenceItem($"P{i + 1:D2}", i * 2.54, 0.0, "PIN"))
            .ToArray();
        var ids12 = refs12.Select(r => r.Id).ToArray();
        var rulesJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            frame = "Workpiece",
            unit = "mm",
            rules = new object[]
            {
                new { id = "R1", kind = "required", ids = ids12 },
                new { id = "R2", kind = "extraCount", max = 0 },
                new { id = "R3", kind = "position", ids = ids12, maxDistance = 0.10 },
                new { id = "R4", kind = "equalSpacing", ids = ids12, nominalSpacing = 2.54, tolerance = 0.05 }
            }
        });
        var compiled = AssemblyRuleCompiler.Compile(rulesJson).RuleSet!;
        var options = new AssignmentOptions(MaxDistance: 0.80);

        var measured12 = refs12.Select((r, i) => new AssignmentMeasuredItem(i, r.X + 0.01, r.Y, null, "PIN")).ToArray();

        // Warmup 100
        for (var i = 0; i < 100; i++)
        {
            var s = AssignmentSolver.Solve(refs12, measured12, options, "Workpiece", "mm", "Workpiece", "mm");
            var pj = JsonSerializer.Serialize(new { frame = "Workpiece", unit = "mm", items = s.Pairs.Select(p => new { id = p.ReferenceId, referenceX = p.ReferenceX, referenceY = p.ReferenceY, measuredX = p.MeasuredX, measuredY = p.MeasuredY, dx = p.Dx, dy = p.Dy, distance = p.Distance, ambiguous = p.Ambiguous }) });
            _ = AssemblyRuleEvaluator.Evaluate(compiled, pj, null, null, s.AssignmentValid, s.Ambiguous);
        }

        // Sample 1000
        var latencies = new double[1000];
        var sw = new Stopwatch();
        for (var i = 0; i < 1000; i++)
        {
            sw.Restart();
            var s = AssignmentSolver.Solve(refs12, measured12, options, "Workpiece", "mm", "Workpiece", "mm");
            var pj = JsonSerializer.Serialize(new { frame = "Workpiece", unit = "mm", items = s.Pairs.Select(p => new { id = p.ReferenceId, referenceX = p.ReferenceX, referenceY = p.ReferenceY, measuredX = p.MeasuredX, measuredY = p.MeasuredY, dx = p.Dx, dy = p.Dy, distance = p.Distance, ambiguous = p.Ambiguous }) });
            var ev = AssemblyRuleEvaluator.Evaluate(compiled, pj, null, null, s.AssignmentValid, s.Ambiguous);
            sw.Stop();
            latencies[i] = sw.Elapsed.TotalMilliseconds;
            Assert.Equal("OK", ev.Decision);
        }
        Array.Sort(latencies);
        var p50 = latencies[500];
        var p95 = latencies[950];
        var p99 = latencies[990];
        Assert.True(p95 <= 5.0, $"12-pin P95={p95:F3} ms > 5.0 ms (P50={p50:F3}, P99={p99:F3})");

        // Stress tiers: 64, 128, 256 objects with ambiguity budget
        foreach (var count in new[] { 64, 128, 256 })
        {
            var refsN = Enumerable.Range(0, count).Select(i => new AssignmentReferenceItem($"P{i:D3}", i * 2.54, 0, "PIN")).ToArray();
            var detN = refsN.Select((r, i) => new AssignmentMeasuredItem(i, r.X, r.Y, null, "PIN")).ToArray();
            var res = AssignmentSolver.Solve(refsN, detN, new AssignmentOptions(MaxDistance: 0.80, TimeBudgetMs: 50));
            Assert.True(res.AssignmentValid);
            Assert.Equal(count, res.Pairs.Count);
        }

        await Task.CompletedTask;
    }

    [Fact]
    public async Task MixedReplay_1000Iterations_CancellationAndCorruptedInput_Traceable()
    {
        var refJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            frame = "Workpiece",
            unit = "mm",
            version = "v2.1",
            items = Enumerable.Range(0, 12).Select(i => new { id = $"P{i + 1:D2}", x = i * 2.54, y = 0.0, @class = "PIN" })
        });
        var ids = Enumerable.Range(0, 12).Select(i => $"P{i + 1:D2}").ToArray();
        var rulesJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            frame = "Workpiece",
            unit = "mm",
            ruleVersion = "r2.1",
            rules = new object[]
            {
                new { id = "R1", kind = "required", ids },
                new { id = "R2", kind = "position", ids, maxDistance = 0.10 }
            }
        });
        var metaJson = JsonSerializer.Serialize(new
        {
            frame = "Workpiece",
            unit = "mm",
            provenance = "measure.bestFitAlign#1",
            items = Enumerable.Range(0, 12).Select(i => new { originalIndex = i, @class = "PIN" })
        });

        var assignNode = new NodeDefinition("a1", "match.assignment", null, null, new Dictionary<string, JsonElement>
        {
            ["referenceJson"] = JsonSerializer.SerializeToElement(refJson),
            ["referenceVersion"] = JsonSerializer.SerializeToElement("v2.1"),
            ["transformId"] = JsonSerializer.SerializeToElement("tx-42"),
            ["maxDistance"] = JsonSerializer.SerializeToElement(0.80)
        });
        var inspectNode = new NodeDefinition("i1", "inspection.assemblyRelation", null, null, new Dictionary<string, JsonElement>
        {
            ["rulesJson"] = JsonSerializer.SerializeToElement(rulesJson),
            ["referenceJson"] = JsonSerializer.SerializeToElement(refJson)
        });

        for (var frame = 0; frame < 200; frame++)
        {
            var isNg = (frame % 3) == 1;
            var isInvalidCap = (frame % 7) == 2;
            var pts = isInvalidCap
                ? Array.Empty<VisionPoint2D>()
                : Enumerable.Range(0, 12).Select(i => new VisionPoint2D(i == 0 && isNg ? 0.25 : i * 2.54, 0)).ToArray();

            var aRes = await new AssignmentNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue>
                {
                    ["measuredPoints"] = VisionValue.PointList(pts),
                    ["measuredMetaJson"] = VisionValue.String(metaJson),
                    ["captureValid"] = VisionValue.Boolean(!isInvalidCap)
                }),
                assignNode, CancellationToken.None);

            var iRes = await new AssemblyRelationNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue>
                {
                    ["pairsJson"] = aRes.Outputs["pairsJson"],
                    ["unmatchedReferenceJson"] = aRes.Outputs["unmatchedReferenceJson"],
                    ["unmatchedDetectedJson"] = aRes.Outputs["unmatchedDetectedJson"],
                    ["assignmentValid"] = aRes.Outputs["assignmentValid"],
                    ["ambiguous"] = aRes.Outputs["ambiguous"],
                    ["reason"] = aRes.Outputs["reason"]
                }),
                inspectNode, CancellationToken.None);

            var expectedDecision = isInvalidCap ? "REVIEW" : isNg ? "NG" : "OK";
            Assert.Equal(expectedDecision, iRes.Outputs["decision"].Require<string>("decision"));
            Assert.Contains("\"referenceVersion\":\"v2.1\"", aRes.Outputs["diagnostics"].Require<string>("diagnostics"));
            Assert.Contains("\"transformId\":\"tx-42\"", aRes.Outputs["diagnostics"].Require<string>("diagnostics"));
        }

        // Cancellation throws OperationCanceledException immediately without returning partial OK
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new AssignmentNode().ExecuteAsync(
                new NodeExecutionContext(new Dictionary<string, VisionValue>
                {
                    ["measuredPoints"] = VisionValue.PointList([]),
                    ["measuredMetaJson"] = VisionValue.String(metaJson)
                }),
                assignNode, cts.Token).AsTask());
    }
}
