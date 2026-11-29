using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>flow P2 回归：开闭区间、分支标识、默认原因、日志采样、forEach 过滤、循环预算与 REVIEW 处置。</summary>
public sealed class FlowP2ContractTests
{
    [Fact]
    public async Task If_RangeSupportsOpenEndpointsAndDistance()
    {
        var node = new IfConditionNode();
        var definition = Definition("flow.if", new Dictionary<string, object>
        {
            ["mode"] = "range", ["rangeMin"] = 10, ["rangeMax"] = 20,
            ["includeMin"] = false, ["includeMax"] = false
        });

        var atMin = await node.ExecuteAsync(Context(("value", VisionValue.Double(10))), definition, CancellationToken.None);
        Assert.False(atMin.Outputs["condition"].Require<bool>("condition"));
        Assert.Equal(0d, atMin.Outputs["distanceToNearestBoundary"].Require<double>("distanceToNearestBoundary"));

        var inside = await node.ExecuteAsync(Context(("value", VisionValue.Double(15))), definition, CancellationToken.None);
        Assert.True(inside.Outputs["condition"].Require<bool>("condition"));
        Assert.Equal(5d, inside.Outputs["distanceToNearestBoundary"].Require<double>("distanceToNearestBoundary"));
    }

    [Fact]
    public async Task IfBoolean_BranchIdIsStableWhenLabelsChange()
    {
        var node = new BooleanIfConditionNode();
        var first = await node.ExecuteAsync(Context(("condition", VisionValue.Boolean(true))),
            Definition("flow.ifBoolean", new { trueLabel = "pass", falseLabel = "fail" }), CancellationToken.None);
        var second = await node.ExecuteAsync(Context(("condition", VisionValue.Boolean(true))),
            Definition("flow.ifBoolean", new { trueLabel = "renamed", falseLabel = "other" }), CancellationToken.None);

        Assert.Equal("true", first.Outputs["branchId"].Require<string>("branchId"));
        Assert.Equal("true", second.Outputs["branchId"].Require<string>("branchId"));
        Assert.Equal("n1", second.Outputs["parentNodeId"].Require<string>("parentNodeId"));
    }

    [Fact]
    public async Task Switch_ReportsWhyDefaultWasSelected()
    {
        var node = new SwitchNode();
        var definition = Definition("flow.switch", new { casesJson = "[\"OK\",\"NG\"]" });

        var empty = await node.ExecuteAsync(Context(("value", VisionValue.String(string.Empty))), definition, CancellationToken.None);
        Assert.Equal("empty-value", empty.Outputs["defaultReason"].Require<string>("defaultReason"));

        var unmatched = await node.ExecuteAsync(Context(("value", VisionValue.String("LOST"))), definition, CancellationToken.None);
        Assert.Equal("no-matching-case", unmatched.Outputs["defaultReason"].Require<string>("defaultReason"));
        Assert.Equal("LOST", unmatched.Outputs["valueSummary"].Require<string>("valueSummary"));
    }

    [Fact]
    public async Task Log_SamplesLoopIterationsButKeepsWarnings()
    {
        var node = new FlowLogNode();
        var definition = Definition("flow.log", new { level = "info", message = "tick", sampleEvery = 3 });

        var dropped = await node.ExecuteAsync(Context(("message", VisionValue.String("tick")), extra: 1), definition, CancellationToken.None);
        Assert.False(dropped.Outputs["logged"].Require<bool>("logged"));
        Assert.Equal(1L, dropped.Outputs["droppedCount"].Require<long>("droppedCount"));

        var kept = await node.ExecuteAsync(Context(("message", VisionValue.String("tick")), extra: 3), definition, CancellationToken.None);
        Assert.True(kept.Outputs["logged"].Require<bool>("logged"));
        Assert.Equal(0L, kept.Outputs["droppedCount"].Require<long>("droppedCount"));

        var warningDefinition = Definition("flow.log", new { level = "warning", message = "tick", sampleEvery = 3 });
        var warning = await node.ExecuteAsync(Context(("message", VisionValue.String("tick")), extra: 1), warningDefinition, CancellationToken.None);
        Assert.True(warning.Outputs["logged"].Require<bool>("logged"));
    }

    [Fact]
    public async Task ForEach_FilterStepAndCountsAreReported()
    {
        var node = new DetectionForEachNode();
        var definition = Definition("flow.forEach", new Dictionary<string, object>
        {
            ["maxItems"] = 100, ["step"] = 2, ["classIdFilter"] = 2, ["minConfidence"] = 0.5
        });
        var detections = new[]
        {
            Detection(0, 0.9, 2), Detection(1, 0.4, 2), Detection(2, 0.8, 2),
            Detection(3, 0.9, 1), Detection(4, 0.7, 2), Detection(5, 0.6, 2)
        };
        var result = await node.ExecuteAsync(Context(("detections", VisionValue.Detections(detections))), definition, CancellationToken.None);

        Assert.Equal(6L, result.Outputs["inputCount"].Value);
        Assert.Equal(2L, result.Outputs["count"].Value);
        Assert.Equal(4L, result.Outputs["skippedCount"].Value);
        var kept = result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
        Assert.Equal(new int?[] { 0, 4 }, kept.Select(item => item.SourceIndex).ToArray());
        Assert.Equal(new[] { 0, 1 }, kept.Select(item => item.Index).ToArray());
    }

    [Fact]
    public async Task Delay_JitterAndOvershootStayWithinContract()
    {
        var node = new DelayNode();
        var result = await node.ExecuteAsync(Context(), Definition("flow.delay", new { delayMs = 1, jitterMs = 5 }), CancellationToken.None);

        var effective = result.Outputs["effectiveDelayMs"].Require<double>("effectiveDelayMs");
        var jitter = result.Outputs["jitterAppliedMs"].Require<double>("jitterAppliedMs");
        var overshoot = result.Outputs["overshootMs"].Require<double>("overshootMs");
        Assert.InRange(effective, 1, 6);
        Assert.InRange(jitter, 0, 5);
        Assert.True(overshoot >= 0);
    }

    [Fact]
    public async Task Result_ReviewIsAThirdDispositionWithWarning()
    {
        var node = new ResultDispositionNode();
        var result = await node.ExecuteAsync(
            Context(("pass", VisionValue.Boolean(false)), ("review", VisionValue.Boolean(true))),
            Definition("flow.result", new { okLabel = "OK", ngLabel = "NG", reviewLabel = "REVIEW" }),
            CancellationToken.None);

        Assert.Equal("REVIEW", result.Outputs["disposition"].Require<string>("disposition"));
        Assert.True(result.Outputs["review"].Require<bool>("review"));
        Assert.Equal(1L, result.Outputs["warningCount"].Require<long>("warningCount"));
    }

    [Theory]
    [InlineData("break", "manualBreak", false)]
    [InlineData("iterationLimit", "iterationLimit", true)]
    [InlineData("timeBudgetExceeded", "timeBudgetExceeded", false)]
    public void LoopExitSource_IsMachineReadable(string reason, string expectedSource, bool limitReached)
    {
        using var data = new VisionWorkflowData();
        data.OutputsByNode["loop"] = new Dictionary<string, VisionValue> { ["diagnostics"] = VisionValue.String("{}") };
        data.BeginLoop("loop", "repeat", 2);
        data.PublishLoopExit("loop", 2, reason);

        var outputs = data.OutputsByNode["loop"];
        Assert.Equal(expectedSource, outputs["exitSource"].Value);
        Assert.Equal(limitReached, outputs["limitReached"].Value);
        Assert.True(outputs.ContainsKey("iterationTimingsJson"));
    }

    [Fact]
    public async Task Repeat_ExitsOnWallClockBudget()
    {
        await using var provider = Provider();
        var workflow = new WorkflowDefinition("repeat-budget", "Repeat budget",
            [Node("start", "test.mark"), Node("loop", "flow.repeat", """{"count":100,"maxWallClockMs":40}"""),
             Node("body", "test.sleep", """{"delayMs":20}"""), Node("loopEnd", "flow.loopEnd"), Node("sink", "test.loopSink")],
            [C("s-l", "start", "next", "loop", "exec"), C("l-b", "loop", "body", "body", "exec"),
             C("b-e", "body", "next", "loopEnd", "exec"), C("e-l", "loopEnd", "repeat", "loop", "repeat"),
             C("l-a", "loop", "done", "sink", "exec"), D("reason", "loop", "exitReason", "sink", "reason"),
             D("iterations", "loop", "iterations", "sink", "iterations"), D("source", "loop", "exitSource", "sink", "exitSource"),
             D("timings", "loop", "iterationTimingsJson", "sink", "timings"),
             D("elapsed", "loop", "totalElapsedMs", "sink", "elapsed")]);
        var result = await provider.GetRequiredService<WorkflowCoreVisionRunner>().RunAsync(workflow);

        Assert.True(result.Success, result.Error);
        var sink = Assert.Single(result.NodeReports, report => report.NodeId == "sink");
        Assert.Equal("timeBudgetExceeded", sink.Summary["reason"]);
        Assert.Equal("timeBudgetExceeded", sink.Summary["exitSource"]);
        var iterations = Convert.ToInt64(sink.Summary["iterations"]);
        Assert.InRange(iterations, 1, 99);
        Assert.Contains("[", Convert.ToString(sink.Summary["timings"]));
        Assert.True(Convert.ToDouble(sink.Summary["elapsed"]) >= 0);
    }

    // ===== 夹具 =====

    private static VisionDetection Detection(int sourceIndex, double confidence, int classId)
        => new(sourceIndex, sourceIndex + 1, 0, 1, 1, 10, 4, 1, new VisionCircle(sourceIndex + 1, 0, 1),
            new VisionRectangle2D(sourceIndex + 1, 0, 1, 1), confidence, classId, null, sourceIndex);

    private static NodeDefinition Node(string id, string type, string? parametersJson = null)
        => new(id, type, id, null, parametersJson is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));

    private static NodeDefinition Definition(string type, object parameters)
        => new("n1", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters)));

    private static NodeExecutionContext Context(params (string Port, VisionValue Value)[] inputs)
        => new(inputs.ToDictionary(item => item.Port, item => item.Value, StringComparer.OrdinalIgnoreCase));

    private static NodeExecutionContext Context((string Port, VisionValue Value) input, int extra)
        => new(new Dictionary<string, VisionValue> { [input.Port] = input.Value }, workflowScope: null, runId: null, modelAssets: null)
        {
            LoopIteration = extra
        };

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
        registry.Register(BuiltInNodeCatalog.Require("flow.repeat"), new RepeatLoopNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("flow.loopEnd"), new LoopEndNode(), "builtin");
        registry.Register(MarkCatalog, new MarkNode(), "test");
        registry.Register(SleepCatalog, new SleepNode(), "test");
        registry.Register(LoopSinkCatalog, new LoopSinkNode(), "test");
        return registry;
    }

    private static NodeCatalogItem MarkCatalog { get; } = new("test.mark", "Mark", "Test",
        [new("exec", VisionDataType.Control)], [new("next", VisionDataType.Control)], [],
        Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore));

    private static NodeCatalogItem SleepCatalog { get; } = new("test.sleep", "Sleep", "Test",
        [new("exec", VisionDataType.Control)], [new("next", VisionDataType.Control)], [],
        Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore));

    private static NodeCatalogItem LoopSinkCatalog { get; } = new("test.loopSink", "Loop Sink", "Test",
        [new("exec", VisionDataType.Control), new("reason", VisionDataType.String), new("exitSource", VisionDataType.String),
         new("iterations", VisionDataType.Integer), new("timings", VisionDataType.String), new("elapsed", VisionDataType.Double)],
        [], [], Capabilities: new VisionToolCapabilities(ExecutionMode: VisionExecutionMode.WorkflowCore));

    private sealed class MarkNode : IVisionNodeExecutor
    {
        public string Type => "test.mark";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>(), new Dictionary<string, object?>()));
    }

    private sealed class SleepNode : IVisionNodeExecutor
    {
        public string Type => "test.sleep";
        public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            await Task.Delay(node.GetInt("delayMs", 10), cancellationToken);
            return new NodeExecutorResult(new Dictionary<string, VisionValue>(), new Dictionary<string, object?>());
        }
    }

    private sealed class LoopSinkNode : IVisionNodeExecutor
    {
        public string Type => "test.loopSink";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>(), new Dictionary<string, object?>
            {
                ["reason"] = context.Require<string>("reason"),
                ["exitSource"] = context.Require<string>("exitSource"),
                ["iterations"] = context.Require<long>("iterations"),
                ["timings"] = context.Require<string>("timings"),
                ["elapsed"] = context.Require<double>("elapsed")
            }));
    }
}
