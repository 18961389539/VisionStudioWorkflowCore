using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// flow 节点 P1 收口回归：取消结果、标签唯一性、复杂值拒绝、结构化日志、forEach 继续策略、
/// merge 到达台账、loopEnd token 与并行分支资源释放。
/// </summary>
public sealed class FlowP1ContractTests
{
    [Fact]
    public async Task IfBoolean_StrictLabelsRejectsIdenticalLabels()
    {
        var node = new BooleanIfConditionNode();
        var definition = Definition("flow.ifBoolean", new Dictionary<string, object>
        {
            ["trueLabel"] = "same",
            ["falseLabel"] = "same",
            ["strictLabels"] = true
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ExecuteAsync(Context(("condition", VisionValue.Boolean(true))), definition, CancellationToken.None).AsTask());

        var relaxed = Definition("flow.ifBoolean", new Dictionary<string, object>
        {
            ["trueLabel"] = "same",
            ["falseLabel"] = "same",
            ["strictLabels"] = false
        });
        var result = await node.ExecuteAsync(Context(("condition", VisionValue.Boolean(true))), relaxed, CancellationToken.None);
        Assert.Equal("same", result.Outputs["branch"].Require<string>("branch"));
    }

    [Fact]
    public async Task IfBoolean_StrictLabelsControlsBlankLabels()
    {
        var node = new BooleanIfConditionNode();
        var strict = Definition("flow.ifBoolean", new { trueLabel = "   ", falseLabel = "no", strictLabels = true });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ExecuteAsync(Context(("condition", VisionValue.Boolean(true))), strict, CancellationToken.None).AsTask());

        var relaxed = Definition("flow.ifBoolean", new { trueLabel = "   ", falseLabel = "no", strictLabels = false });
        var result = await node.ExecuteAsync(Context(("condition", VisionValue.Boolean(true))), relaxed, CancellationToken.None);
        Assert.Equal(string.Empty, result.Outputs["branch"].Require<string>("branch"));
    }

    [Theory]
    [InlineData("trueLabel", "accepted\n", false)]
    [InlineData("falseLabel", "accepted\n", true)]
    [InlineData("trueLabel", "accepted\u001b", true)]
    [InlineData("falseLabel", "accepted\u001b", false)]
    public void IfBoolean_CompileRejectsControlCharactersRegardlessOfStrictLabels(string parameter, string label, bool strictLabels)
    {
        var parameters = new Dictionary<string, object>
        {
            ["trueLabel"] = "yes", ["falseLabel"] = "no", ["strictLabels"] = strictLabels, [parameter] = label
        };
        var workflow = new WorkflowDefinition("if-control", "If control",
            [Node("source", "test.boolSource"), Node("if", "flow.ifBoolean", JsonSerializer.Serialize(parameters))],
            [C("source-if", "source", "next", "if"), D("condition", "source", "condition", "if", "condition")]);
        var compiler = new VisionWorkflowCompiler(Registry());

        var error = Assert.Throws<InvalidOperationException>(() => compiler.Compile(workflow));

        Assert.Contains(parameter, error.Message);
        Assert.Contains("C0 control characters or DEL", error.Message);
    }

    [Fact]
    public async Task IfBoolean_BranchIdIsStableWhenDisplayLabelsChange()
    {
        var node = new BooleanIfConditionNode();
        var definition = Definition("flow.ifBoolean", new Dictionary<string, object>
        {
            ["trueLabel"] = "ACCEPT", ["falseLabel"] = "REJECT", ["strictLabels"] = true
        });
        var accepted = await node.ExecuteAsync(Context(("condition", VisionValue.Boolean(true))), definition, CancellationToken.None);
        var rejected = await node.ExecuteAsync(Context(("condition", VisionValue.Boolean(false))), definition, CancellationToken.None);
        Assert.Equal("ACCEPT", accepted.Outputs["branch"].Require<string>("branch"));
        Assert.Equal("true", accepted.Outputs["branchId"].Require<string>("branchId"));
        Assert.Equal("REJECT", rejected.Outputs["branch"].Require<string>("branch"));
        Assert.Equal("false", rejected.Outputs["branchId"].Require<string>("branchId"));
    }

    [Fact]
    public async Task Switch_RejectsComplexValuesAndFormatsScalarsInvariantly()
    {
        var node = new SwitchNode();
        var definition = Definition("flow.switch", new { casesJson = "[\"True\",\"2.5\"]" });

        var boolean = await node.ExecuteAsync(Context(("value", VisionValue.Boolean(true))), definition, CancellationToken.None);
        Assert.Equal("case1", boolean.Outputs["selected"].Require<string>("selected"));

        var number = await node.ExecuteAsync(Context(("value", VisionValue.Double(2.5))), definition, CancellationToken.None);
        Assert.Equal("case2", number.Outputs["selected"].Require<string>("selected"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ExecuteAsync(Context(("value", VisionValue.Point(new VisionPoint2D(1, 2)))),
                definition, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task Log_AddsStructuredContextRedactsSecretsAndSurvivesLoggerFailure()
    {
        var node = new FlowLogNode();
        var definition = Definition("flow.log", new Dictionary<string, object>
        {
            ["level"] = "warning",
            ["message"] = "token=abc123 ready",
            ["stationId"] = "ST-01",
            ["batchId"] = "B-9",
            ["measurement"] = "width=12.3"
        });
        var context = new NodeExecutionContext(new Dictionary<string, VisionValue>(), workflowScope: null, runId: "run-1", modelAssets: null);
        var result = await node.ExecuteAsync(context, definition, CancellationToken.None);

        Assert.Equal("token=*** ready", result.Outputs["message"].Require<string>("message"));
        Assert.Equal("run-1", result.Summary["runId"]);
        Assert.Equal("ST-01", result.Summary["stationId"]);
        Assert.Equal("B-9", result.Summary["batchId"]);
        Assert.Equal("width=12.3", result.Summary["measurement"]);
        Assert.True(result.Outputs["logged"].Require<bool>("logged"));

        var throwing = new FlowLogNode(new ThrowingLogger());
        var degraded = await throwing.ExecuteAsync(context, definition, CancellationToken.None);
        Assert.False(degraded.Outputs["hostLogWritten"].Require<bool>("hostLogWritten"));
        Assert.True(degraded.Outputs["reportRecorded"].Require<bool>("reportRecorded"));
        Assert.True(degraded.Outputs["logged"].Require<bool>("logged"));
        Assert.Contains("logger exploded", degraded.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task DelayCancellation_ThroughRunnerReturnsCancelledAndSkipsNext()
    {
        await using var provider = Provider();
        var workflow = new WorkflowDefinition("delay-cancel", "Delay cancel",
            [Node("start", "test.mark"), Node("delay", "flow.delay", """{"delayMs":600000}"""), Node("after", "test.mark")],
            [C("s-d", "start", "next", "delay", "exec"), C("d-a", "delay", "next", "after", "exec")]);
        using var cts = new CancellationTokenSource(30);
        var result = await provider.GetRequiredService<WorkflowCoreVisionRunner>().RunAsync(workflow, cancellationToken: cts.Token);

        Assert.False(result.Success);
        Assert.Equal(VisionRunErrorCodes.Cancelled, result.ErrorCode);
        var delay = Assert.Single(result.NodeReports, report => report.NodeId == "delay");
        Assert.Equal(true, delay.Summary["cancelled"]);
        Assert.Contains("remainingMs", Convert.ToString(delay.Summary["diagnostics"]));
        Assert.DoesNotContain(result.NodeReports, report => report.NodeId == "after");
    }

    [Fact]
    public async Task ForEach_EmptyListPublishesInvalidItemContext()
    {
        var node = new DetectionForEachNode();
        var result = await node.ExecuteAsync(
            Context(("detections", VisionValue.Detections(Array.Empty<VisionDetection>()))),
            Definition("flow.forEach", new { maxItems = 10 }),
            CancellationToken.None);

        Assert.Equal(-1L, result.Outputs["index"].Value);
        Assert.False(result.Outputs["itemValid"].Require<bool>("itemValid"));
        Assert.Equal(0L, result.Outputs["failedCount"].Value);
        Assert.Equal("[]", result.Outputs["failedItemsJson"].Require<string>("failedItemsJson"));
    }

    [Fact]
    public void ForEach_LedgerTracksAttemptsAndResetsOnLoopReentry()
    {
        using var data = new VisionWorkflowData();
        data.BeginLoop("loop", "forEach", 3);
        data.OutputsByNode["loop"] = new Dictionary<string, VisionValue>
        {
            ["count"] = VisionValue.Integer(3),
            ["failedCount"] = VisionValue.Integer(0)
        };
        data.BeginForEachIteration("loop", 0);
        data.BeginForEachIteration("loop", 1);
        data.BeginForEachIteration("loop", 2);
        data.RecordForEachFailure("loop", 1, 101, "body", new InvalidOperationException("item exploded"));
        data.CompleteForEach("loop");

        var outputs = data.OutputsByNode["loop"];
        Assert.Equal(3L, outputs["attempted"].Require<long>("attempted"));
        Assert.Equal(2L, outputs["succeeded"].Require<long>("succeeded"));
        Assert.Equal(1L, outputs["failed"].Require<long>("failed"));
        Assert.Equal(1L, outputs["failedCount"].Require<long>("failedCount"));
        var ledger = JsonDocument.Parse(outputs["failedItemsJson"].Require<string>("failedItemsJson"));
        Assert.Equal(1, ledger.RootElement.GetProperty("failedCount").GetInt32());
        Assert.Single(ledger.RootElement.GetProperty("items").EnumerateArray());

        // 外层循环重新进入同一 forEach：失败台账与计数从零开始，不能继承上一轮。
        data.BeginLoop("loop", "forEach", 3);
        var reset = data.OutputsByNode["loop"];
        Assert.Equal(0L, reset["failedCount"].Require<long>("failedCount"));
        Assert.Equal(0L, reset["attempted"].Require<long>("attempted"));
        Assert.Equal(0L, reset["succeeded"].Require<long>("succeeded"));
        Assert.Empty(data.ForEachFailures("loop"));
    }

    [Fact]
    public async Task ForEach_ContinueOnErrorRecordsFailedItemAndContinues()    {
        await using var provider = Provider();
        var result = await provider.GetRequiredService<WorkflowCoreVisionRunner>().RunAsync(ForEachWorkflow(continueOnError: true));

        Assert.True(result.Success, result.Error);
        var failures = result.NodeReports.Where(report => report.NodeId == "body" && !report.Success).ToArray();
        var failure = Assert.Single(failures);
        Assert.Contains("item exploded", failure.Error);
        Assert.Equal(true, failure.Summary["continuedOnError"]);
        Assert.Equal(1, Convert.ToInt32(failure.Summary["index"]));
        Assert.Equal(101, Convert.ToInt32(failure.Summary["sourceIndex"]));
        Assert.Equal(2, result.NodeReports.Count(report => report.NodeId == "tail"));
        var sink = Assert.Single(result.NodeReports, report => report.NodeId == "sink");
        Assert.Equal(1L, sink.Summary["value"]);
        // done 路径的逐项上下文必须已失效，不能残留最后一项的 sourceIndex/itemValid。
        Assert.Equal(-1L, sink.Summary["sourceIndex"]);
        Assert.Equal(false, sink.Summary["itemValid"]);
    }

    [Fact]
    public async Task ForEach_ContinueOnErrorDoesNotSwallowIntentionalFail()
    {
        await using var provider = Provider();
        var workflow = new WorkflowDefinition("foreach-fail", "ForEach fail",
            [Node("source", "test.detections", """{"count":2}"""), Node("loop", "flow.forEach", """{"continueOnError":true}"""),
             Node("body", "flow.fail", """{"code":"STOP","message":"stop the line"}"""), Node("loopEnd", "flow.loopEnd"),
             Node("after", "test.mark")],
            [C("source-loop", "source", "next", "loop", "exec"), D("list", "source", "detections", "loop", "detections"),
             C("loop-body", "loop", "body", "body", "exec"), C("body-end", "body", "next", "loopEnd", "exec"),
             C("end-loop", "loopEnd", "repeat", "loop", "repeat"), C("loop-done", "loop", "done", "after", "exec")]);
        var result = await provider.GetRequiredService<WorkflowCoreVisionRunner>().RunAsync(workflow);

        Assert.False(result.Success);
        Assert.Contains("[STOP]", result.Error);
        Assert.DoesNotContain(result.NodeReports, report => report.NodeId == "after");
    }

    [Fact]
    public async Task ForEach_DefaultPolicyFailsWithItemContext()
    {
        await using var provider = Provider();
        var result = await provider.GetRequiredService<WorkflowCoreVisionRunner>().RunAsync(ForEachWorkflow(continueOnError: false));

        Assert.False(result.Success);
        Assert.Contains("index=1", result.Error);
        Assert.Contains("sourceIndex=101", result.Error);
        Assert.Single(result.NodeReports, report => report.NodeId == "tail");
    }

    [Fact]
    public async Task Merge_ReportsArrivedAndMissingCasesPerPolicy()
    {
        await using var provider = Provider();
        var any = await provider.GetRequiredService<WorkflowCoreVisionRunner>().RunAsync(MergeWorkflow("any"));
        Assert.True(any.Success, any.Error);
        var anyIf = Assert.Single(any.NodeReports, report => report.NodeId == "if");
        Assert.Equal("start", anyIf.Summary["conditionSource"]);
        var anyMerge = Assert.Single(any.NodeReports, report => report.NodeId == "merge");
        Assert.Contains("case1", Assert.IsAssignableFrom<IEnumerable<string>>(anyMerge.Summary["arrivedCases"]));
        Assert.Contains("case2", Assert.IsAssignableFrom<IEnumerable<string>>(anyMerge.Summary["missingCases"]));
        Assert.Equal(true, anyMerge.Summary["policySatisfied"]);
        Assert.Contains("case1", Assert.IsAssignableFrom<IEnumerable<string>>(anyMerge.Summary["arrivalOrder"]));
        Assert.True(Convert.ToDouble(anyMerge.Summary["mergeElapsedMs"]) >= 0);

        var compiledAll = new VisionWorkflowCompiler(provider.GetRequiredService<VisionNodeRegistry>()).Compile(MergeWorkflow("all"));
        Assert.Contains(compiledAll.Warnings, warning => warning.Code == "flow.merge.all-unreachable");
        var all = await provider.GetRequiredService<WorkflowCoreVisionRunner>().RunAsync(MergeWorkflow("all"));
        Assert.True(all.Success, all.Error);
        var allMerge = Assert.Single(all.NodeReports, report => report.NodeId == "merge");
        Assert.Equal(false, allMerge.Summary["policySatisfied"]);
        Assert.Contains("case2", Assert.IsAssignableFrom<IEnumerable<string>>(allMerge.Summary["missingCases"]));
    }

    [Fact]
    public async Task Merge_CompilesReplayGuardAndPublishesDuplicateFlag()
    {
        await using var provider = Provider();
        var compiled = new VisionWorkflowCompiler(provider.GetRequiredService<VisionNodeRegistry>()).Compile(MergeWorkflow("any"));
        Assert.Contains("__merge_guard", compiled.DslJson, StringComparison.Ordinal);
        Assert.Contains("MergeDuplicateFlags", compiled.DslJson, StringComparison.Ordinal);

        using var data = new VisionWorkflowData();
        data.ConfigureParallelDispositions(
        [
            new StructuredControlRegion("if", "IfBoolean", "merge", 1,
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["true"] = ["trueTail"],
                    ["false"] = ["falseTail"]
                })
        ]);
        data.Definition = MergeWorkflow("any");
        data.SetBranchCondition("if", true);
        Assert.False(data.DescribeMergeArrival("merge", "merge:scope")!.Duplicate);
        Assert.False(data.MergeDuplicateFlags["merge"]);
        Assert.True(data.DescribeMergeArrival("merge", "merge:scope")!.Duplicate);
        Assert.True(data.MergeDuplicateFlags["merge"]);
    }

    [Fact]
    public void Merge_DuplicateTokenIsScopedToTheCurrentIteration()
    {
        using var data = new VisionWorkflowData
        {
            Definition = new WorkflowDefinition("merge-scope", "Merge scope",
                [Node("if", "flow.ifBoolean"), Node("trueTail", "test.mark"), Node("falseTail", "test.mark"), Node("m", "flow.merge")],
                [C("t-m", "trueTail", "next", "m", "case1"), C("f-m", "falseTail", "next", "m", "case2")])
        };
        data.ConfigureParallelDispositions(
        [
            new StructuredControlRegion("if", "IfBoolean", "m", 1,
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["true"] = ["trueTail"],
                    ["false"] = ["falseTail"]
                })
        ]);
        data.SetBranchCondition("if", true);

        Assert.False(data.DescribeMergeArrival("m", "m:loop:1:0")!.Duplicate);
        Assert.True(data.DescribeMergeArrival("m", "m:loop:1:0")!.Duplicate);
        Assert.False(data.DescribeMergeArrival("m", "m:loop:1:1")!.Duplicate);
    }

    [Fact]
    public async Task LoopEnd_EmitsDistinctTokensAndIterationContext()
    {
        await using var provider = Provider();
        var workflow = new WorkflowDefinition("repeat-token", "Repeat token",
            [Node("start", "test.mark"), Node("loop", "flow.repeat", """{"count":2}"""), Node("body", "test.mark"),
             Node("loopEnd", "flow.loopEnd", """{"emitIterationHint":true}"""), Node("after", "test.mark")],
            [C("s-l", "start", "next", "loop", "exec"), C("l-b", "loop", "body", "body", "exec"),
             C("b-e", "body", "next", "loopEnd", "exec"), C("e-l", "loopEnd", "repeat", "loop", "repeat"),
             C("l-a", "loop", "done", "after", "exec")]);
        var result = await provider.GetRequiredService<WorkflowCoreVisionRunner>().RunAsync(workflow);

        Assert.True(result.Success, result.Error);
        var ends = result.NodeReports.Where(report => report.NodeId == "loopEnd").ToArray();
        Assert.Equal(2, ends.Length);
        Assert.All(ends, report => Assert.Equal("loop", report.Outputs!["loopId"].Value));
        Assert.All(ends, report => Assert.Equal(2L, report.Outputs!["loopTotal"].Value));
        Assert.All(ends, report => Assert.True(Convert.ToDouble(report.Outputs!["loopElapsedMs"].Value) >= 0));
        Assert.Equal(new object?[] { 0L, 1L }, ends.Select(report => report.Outputs!["loopIteration"].Value).ToArray());
        Assert.Equal(2, ends.Select(report => Convert.ToString(report.Outputs!["loopToken"].Value)).Distinct().Count());
    }

    [Fact]
    public void WhileConditionSamples_ArePublishedAtLoopExit()
    {
        using var data = new VisionWorkflowData();
        data.OutputsByNode["loop"] = new Dictionary<string, VisionValue>
        {
            ["diagnostics"] = VisionValue.String("{}")
        };
        data.RecordLoopConditionSample("loop", 1, "gate", "pass", executed: true, condition: true);
        data.RecordLoopConditionSample("loop", 2, "gate", "pass", executed: false, condition: null);
        data.PublishLoopExit("loop", 2, "conditionFalse");

        var outputs = data.OutputsByNode["loop"];
        Assert.Equal(2L, outputs["conditionSampleCount"].Value);
        Assert.Equal("gate.pass", outputs["conditionSource"].Value);
        Assert.Equal(2L, outputs["lastConditionSampleIteration"].Value);
        Assert.Equal(false, outputs["lastConditionSampleExecuted"].Value);
        Assert.Contains("\"Executed\":false", outputs["conditionSamplesJson"].Require<string>("conditionSamplesJson"));
    }

    [Fact]
    public void LoopEnd_RejectsReplayedTokenAndALLowsNextGeneration()
    {
        using var data = new VisionWorkflowData { RunId = "run-token" };
        data.BeginLoop("loop", "repeat", 2);
        data.EnterLoopBodyIteration("loop", 0);
        var first = data.RegisterLoopEndToken("loop", 0);
        data.EnterLoopBodyIteration("loop", 1);
        _ = data.RegisterLoopEndToken("loop", 1);
        Assert.Throws<InvalidOperationException>(() => data.RegisterLoopEndToken("loop", 0));

        data.BeginLoop("loop", "repeat", 2);
        data.EnterLoopBodyIteration("loop", 0);
        var nextGeneration = data.RegisterLoopEndToken("loop", 0);
        Assert.NotEqual(first, nextGeneration);
    }

    [Fact]
    public void LoopEnd_WithoutBodyStartTokenIsRejectedBeforeSideEffects()
    {
        using var data = new VisionWorkflowData { RunId = "run-token" };
        data.BeginLoop("loop", "repeat", 2);
        var error = Assert.Throws<InvalidOperationException>(() => data.RegisterLoopEndToken("loop", 0));
        Assert.Contains("body-start token", error.Message);

        data.EnterLoopBodyIteration("loop", 0);
        Assert.Throws<InvalidOperationException>(() => data.EnterLoopBodyIteration("loop", 0));
    }

    [Fact]
    public void ParallelBranchRelease_DisposesOnlyTheCancelledBranchResources()
    {
        using var data = new VisionWorkflowData();
        data.ConfigureParallelDispositions(
        [
            new StructuredControlRegion("p", "Parallel", "join", 1,
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["branch1"] = ["a"],
                    ["branch2"] = ["b"]
                })
        ]);
        var imageA = VisionImage.Own(new Mat(2, 2, MatType.CV_8UC1));
        var imageB = VisionImage.Own(new Mat(2, 2, MatType.CV_8UC1));
        data.TrackOutputs("a", new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(imageA) });
        data.TrackOutputs("b", new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(imageB) });

        Assert.Equal(1, data.ReleaseBranchResources("p", "branch1"));
        Assert.Throws<ObjectDisposedException>(() => _ = imageA.Mat);
        Assert.Equal(2, imageB.Width);
    }

    // ===== 夹具 =====

    private static WorkflowDefinition ForEachWorkflow(bool continueOnError)
    {
        var loopParameters = JsonSerializer.Serialize(new { continueOnError });
        return new WorkflowDefinition("foreach-continue", "ForEach continue",
            [Node("source", "test.detections", """{"count":3}"""), Node("loop", "flow.forEach", loopParameters),
             Node("body", "test.failOnIndex", """{"failIndex":1}"""), Node("tail", "test.mark"),
             Node("loopEnd", "flow.loopEnd"), Node("sink", "test.intSink"), Node("after", "test.mark")],
            [C("source-loop", "source", "next", "loop", "exec"), D("list", "source", "detections", "loop", "detections"),
             C("loop-body", "loop", "body", "body", "exec"), D("index", "loop", "index", "body", "index"),
             C("body-tail", "body", "next", "tail", "exec"), C("tail-end", "tail", "next", "loopEnd", "exec"),
             C("end-loop", "loopEnd", "repeat", "loop", "repeat"), C("loop-done", "loop", "done", "sink", "exec"),
             D("failed-count", "loop", "failedCount", "sink", "value"),
             D("done-source-index", "loop", "sourceIndex", "sink", "sourceIndex"),
             D("done-valid", "loop", "itemValid", "sink", "itemValid"),
             C("sink-after", "sink", "next", "after", "exec")]);
    }

    private static WorkflowDefinition MergeWorkflow(string policy)
    {
        return new WorkflowDefinition("merge-" + policy, "Merge " + policy,
            [Node("start", "test.boolSource"), Node("if", "flow.ifBoolean", """{"trueLabel":"yes","falseLabel":"no"}"""),
             Node("trueTail", "test.mark"), Node("falseTail", "test.mark"), Node("merge", "flow.merge", JsonSerializer.Serialize(new { policy })),
             Node("after", "test.mark")],
            [C("s-if", "start", "next", "if", "exec"), D("cond", "start", "condition", "if", "condition"),
             C("if-t", "if", "true", "trueTail", "exec"), C("if-f", "if", "false", "falseTail", "exec"),
             C("t-m", "trueTail", "next", "merge", "case1"), C("f-m", "falseTail", "next", "merge", "case2"),
             C("m-a", "merge", "next", "after", "exec")]);
    }

    private static NodeDefinition Node(string id, string type, string? parametersJson = null)
        => new(id, type, id, null, parametersJson is null
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));

    private static NodeDefinition Definition(string type, object parameters)
        => new("node-1", type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters)));

    private static NodeExecutionContext Context(params (string Port, VisionValue Value)[] inputs)
        => new(inputs.ToDictionary(item => item.Port, item => item.Value, StringComparer.OrdinalIgnoreCase));

    private static EdgeDefinition C(string id, string source, string sourcePort, string target, string targetPort = "exec")
        => new(id, source, sourcePort, target, targetPort, "control");

    private static EdgeDefinition D(string id, string source, string sourcePort, string target, string targetPort)
        => new(id, source, sourcePort, target, targetPort);

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        services.AddWorkflowDSL();
        services.AddSingleton(Registry());
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();
        services.AddTransient<VisionLoopStep>();
        services.AddTransient<VisionForEachCompletionStep>();
        services.AddSingleton<WorkflowPlanCache>();
        services.AddTransient<WorkflowCoreVisionRunner>();
        services.AddSingleton<WorkflowDebugSessionService>();
        return services.BuildServiceProvider();
    }

    private static VisionNodeRegistry Registry()
    {
        var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require("flow.delay"), new DelayNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("flow.log"), new FlowLogNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("flow.fail"), new FlowFailNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("flow.ifBoolean"), new BooleanIfConditionNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("flow.merge"), new FlowMergeNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("flow.forEach"), new DetectionForEachNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("flow.loopEnd"), new LoopEndNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("flow.repeat"), new RepeatLoopNode(), "builtin");
        registry.Register(DetectionCatalog, new DetectionSource(), "test");
        registry.Register(FailOnIndexCatalog, new FailOnIndexNode(), "test");
        registry.Register(MarkCatalog, new MarkNode(), "test");
        registry.Register(IntSinkCatalog, new IntSinkNode(), "test");
        registry.Register(BoolSourceCatalog, new BoolSourceNode(), "test");
        return registry;
    }

    private static NodeCatalogItem DetectionCatalog { get; } = new("test.detections", "Detections", "Test",
        [new("exec", VisionDataType.Control)],
        [new("detections", VisionDataType.DetectionList), new("next", VisionDataType.Control)], [],
        Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore));

    private static NodeCatalogItem FailOnIndexCatalog { get; } = new("test.failOnIndex", "Fail On Index", "Test",
        [new("exec", VisionDataType.Control), new("index", VisionDataType.Integer)],
        [new("next", VisionDataType.Control)], [],
        Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore));

    private static NodeCatalogItem MarkCatalog { get; } = new("test.mark", "Mark", "Test",
        [new("exec", VisionDataType.Control)], [new("next", VisionDataType.Control)], [],
        Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore));

    private static NodeCatalogItem IntSinkCatalog { get; } = new("test.intSink", "Int Sink", "Test",
        [new("exec", VisionDataType.Control), new("value", VisionDataType.Integer),
         new("sourceIndex", VisionDataType.Integer, Required: false), new("itemValid", VisionDataType.Boolean, Required: false)],
        [new("next", VisionDataType.Control)], [],
        Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore));

    private static NodeCatalogItem BoolSourceCatalog { get; } = new("test.boolSource", "Bool Source", "Test",
        [new("exec", VisionDataType.Control)],
        [new("condition", VisionDataType.Boolean), new("next", VisionDataType.Control)], [],
        Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore));

    private sealed class DetectionSource : IVisionNodeExecutor
    {
        public string Type => "test.detections";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            var count = node.GetInt("count", 3);
            IReadOnlyList<VisionDetection> detections = Enumerable.Range(0, count)
                .Select(index => new VisionDetection(index, index + 1, 0, 1, 1, 10, 4, 1,
                    new VisionCircle(index + 1, 0, 1), new VisionRectangle2D(index + 1, 0, 1, 1), 0.9, 7, null, 100 + index))
                .ToArray();
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue> { ["detections"] = VisionValue.Detections(detections) },
                new Dictionary<string, object?> { ["count"] = count }));
        }
    }

    private sealed class FailOnIndexNode : IVisionNodeExecutor
    {
        public string Type => "test.failOnIndex";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            var index = context.Require<long>("index");
            if (index == node.GetInt("failIndex", -1))
                throw new InvalidOperationException("item exploded");
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(),
                new Dictionary<string, object?> { ["index"] = index }));
        }
    }

    private sealed class MarkNode : IVisionNodeExecutor
    {
        public string Type => "test.mark";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>(), new Dictionary<string, object?>()));
    }

    private sealed class IntSinkNode : IVisionNodeExecutor
    {
        public string Type => "test.intSink";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            var summary = new Dictionary<string, object?> { ["value"] = context.Require<long>("value") };
            if (context.TryGetValue("sourceIndex", out var sourceIndex)) summary["sourceIndex"] = sourceIndex.Require<long>("sourceIndex");
            if (context.TryGetValue("itemValid", out var valid)) summary["itemValid"] = valid.Require<bool>("itemValid");
            return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>(), summary));
        }
    }

    private sealed class BoolSourceNode : IVisionNodeExecutor
    {
        public string Type => "test.boolSource";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue> { ["condition"] = VisionValue.Boolean(true) },
                new Dictionary<string, object?> { ["condition"] = true }));
    }

    private sealed class ThrowingLogger : ILogger<FlowLogNode>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => throw new InvalidOperationException("logger exploded");
    }
}
