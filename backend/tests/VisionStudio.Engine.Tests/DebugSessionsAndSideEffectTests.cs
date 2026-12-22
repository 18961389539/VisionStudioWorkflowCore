using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Debug side-effect guard (SupportsRunNode wiring) and stateful debug sessions:
/// start halts at the first breakpoint, continue skips completed nodes without re-running
/// predecessors (cached outputs feed downstream inputs), and run-node executes a single node
/// from cached inputs while the halt is preserved.
/// </summary>
public sealed class DebugSessionsAndSideEffectTests
{
    [Fact]
    public async Task RunNode_ImplicitPrefixWithSideEffectNode_IsRejected_UnlessAllowed()
    {
        EffectExecutor.Reset();
        ProduceExecutor.Reset();
        await using var provider = BuildProvider();
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var workflow = EffectThenProduceWorkflow("guard-runnode");

        var blocked = await runner.RunAsync(workflow, new VisionRunOptions(DebugRunMode.RunNode, "compute"));

        Assert.False(blocked.Success);
        Assert.Contains("external side effects", blocked.Error);
        Assert.Contains("AllowSideEffects", blocked.Error);
        Assert.Equal(0, EffectExecutor.Invocations);

        var allowed = await runner.RunAsync(workflow, new VisionRunOptions(DebugRunMode.RunNode, "compute", [], AllowSideEffects: true));

        Assert.True(allowed.Success, allowed.Error);
        Assert.Equal(1, EffectExecutor.Invocations);
        Assert.Equal(1, ProduceExecutor.Count("compute"));
    }

    [Fact]
    public async Task RunNode_OnSideEffectTargetItself_IsAlwaysAllowed()
    {
        EffectExecutor.Reset();
        ProduceExecutor.Reset();
        await using var provider = BuildProvider();
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var workflow = new WorkflowDefinition(
            "guard-target",
            "Guard Target",
            [new NodeDefinition("effect", EffectExecutor.NodeType, "effect", null, null)],
            []);

        var result = await runner.RunAsync(workflow, new VisionRunOptions(DebugRunMode.RunNode, "effect"));

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, EffectExecutor.Invocations);
    }

    [Fact]
    public async Task BreakpointsWithSideEffectNode_AreRejected_UnlessAllowed()
    {
        EffectExecutor.Reset();
        ProduceExecutor.Reset();
        await using var provider = BuildProvider();
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var workflow = EffectThenProduceWorkflow("guard-breakpoints");

        var blocked = await runner.RunAsync(workflow, new VisionRunOptions(DebugRunMode.Breakpoints, null, ["compute"]));
        Assert.False(blocked.Success);
        Assert.Contains("external side effects", blocked.Error);
        Assert.Equal(0, EffectExecutor.Invocations);

        var allowed = await runner.RunAsync(workflow, new VisionRunOptions(DebugRunMode.Breakpoints, null, ["compute"], AllowSideEffects: true));
        Assert.True(allowed.Success, allowed.Error);
        Assert.Equal("Breakpoint", allowed.DebugState);
        Assert.Equal("compute", allowed.HaltNodeId);
    }

    [Fact]
    public async Task RunFromNode_PrefixGuard_IsRejected_UnlessAllowed()
    {
        EffectExecutor.Reset();
        ProduceExecutor.Reset();
        await using var provider = BuildProvider();
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var workflow = EffectThenProduceWorkflow("guard-runfrom");

        var blocked = await runner.RunAsync(workflow, new VisionRunOptions(DebugRunMode.RunFromNode, "compute"));
        Assert.False(blocked.Success);
        Assert.Contains("external side effects", blocked.Error);

        var allowed = await runner.RunAsync(workflow, new VisionRunOptions(DebugRunMode.RunFromNode, "compute", [], AllowSideEffects: true));
        Assert.True(allowed.Success, allowed.Error);
        Assert.Equal(1, EffectExecutor.Invocations);
    }

    [Fact]
    public async Task Session_Continue_ResumesFromHalt_WithoutReRunningPredecessors()
    {
        ProduceExecutor.Reset();
        await using var provider = BuildProvider();
        var sessions = provider.GetRequiredService<WorkflowDebugSessionService>();
        var workflow = ProduceChain("session-resume", ("a", 1), ("b", 10), ("c", 100));

        var (session, seg1) = await sessions.StartAsync(workflow, new VisionRunOptions(DebugRunMode.Breakpoints, null, ["b", "c"]));

        Assert.Equal("Breakpoint", seg1.DebugState);
        Assert.Equal("b", seg1.HaltNodeId);
        Assert.Single(seg1.NodeReports);
        Assert.Equal(1, ProduceExecutor.Count("a"));

        var seg2 = await sessions.ContinueAsync(session, default);

        Assert.Equal("Breakpoint", seg2.DebugState);
        Assert.Equal("c", seg2.HaltNodeId);
        Assert.Equal(2, seg2.NodeReports.Count);
        Assert.Equal(1, ProduceExecutor.Count("a"));
        Assert.Equal(11, ProduceExecutor.Value("b")); // input came from a's cached output

        var seg3 = await sessions.ContinueAsync(session, default);

        Assert.Equal("Complete", seg3.DebugState);
        Assert.Equal(3, seg3.NodeReports.Count);
        Assert.Equal(111, ProduceExecutor.Value("c")); // input came from b's cached output
        foreach (var id in new[] { "a", "b", "c" })
            Assert.Equal(1, ProduceExecutor.Count(id));

        session.Dispose();
    }

    [Fact]
    public async Task Session_RunNodeWithCachedInputs_ExecutesSingleNode_ThenContinueSkipsIt()
    {
        ProduceExecutor.Reset();
        await using var provider = BuildProvider();
        var sessions = provider.GetRequiredService<WorkflowDebugSessionService>();
        var workflow = ProduceChain("session-run-node", ("a", 1), ("b", 10), ("c", 100));

        var (session, seg1) = await sessions.StartAsync(workflow, new VisionRunOptions(DebugRunMode.Breakpoints, null, ["c"]));
        Assert.Equal("c", seg1.HaltNodeId);
        Assert.Equal(1, ProduceExecutor.Count("a"));
        Assert.Equal(1, ProduceExecutor.Count("b"));

        var nodeRun = await sessions.RunNodeWithCachedInputsAsync(session, "c", default);

        Assert.True(nodeRun.Success, nodeRun.Error);
        Assert.Equal(111, ProduceExecutor.Value("c")); // input came from b's cached output
        Assert.Equal(3, nodeRun.NodeReports.Count); // a, b (segment) + c (node run)
        Assert.Equal("Breakpoint", nodeRun.DebugState); // halt state is preserved
        Assert.Equal("c", nodeRun.HaltNodeId);
        Assert.Equal("Halted", session.Snapshot().State);
        Assert.Equal(1, ProduceExecutor.Count("a"));
        Assert.Equal(1, ProduceExecutor.Count("b"));

        var seg2 = await sessions.ContinueAsync(session, default);

        Assert.Equal("Complete", seg2.DebugState);
        Assert.Equal(1, ProduceExecutor.Count("c")); // already executed via run-node, not re-run

        session.Dispose();
    }

    [Fact]
    public async Task Session_Start_WithSideEffectPrefix_IsRejected_UnlessAllowed()
    {
        EffectExecutor.Reset();
        await using var provider = BuildProvider();
        var sessions = provider.GetRequiredService<WorkflowDebugSessionService>();
        var workflow = EffectThenProduceWorkflow("session-guard");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sessions.StartAsync(workflow, new VisionRunOptions(DebugRunMode.Breakpoints, null, ["compute"])));
        Assert.Contains("external side effects", ex.Message);
        Assert.Equal(0, EffectExecutor.Invocations);

        var (session, result) = await sessions.StartAsync(
            workflow,
            new VisionRunOptions(DebugRunMode.Breakpoints, null, ["compute"], AllowSideEffects: true));
        Assert.Equal("Breakpoint", result.DebugState);
        Assert.Equal("compute", result.HaltNodeId);
        Assert.Equal(1, EffectExecutor.Invocations);
        session.Dispose();
    }

    [Fact]
    public async Task Session_BreakOnNg_HaltsAfterNgNode_AndContinueSkipsIt()
    {
        DecisionExecutor.Reset();
        ProduceExecutor.Reset();
        await using var provider = BuildProvider();
        var sessions = provider.GetRequiredService<WorkflowDebugSessionService>();
        var workflow = new WorkflowDefinition(
            "ng-breakpoint",
            "NG Breakpoint",
            [
                new NodeDefinition("ok", DecisionExecutor.NodeType, "ok", null, Decision("OK")),
                new NodeDefinition("ng", DecisionExecutor.NodeType, "ng", null, Decision("NG")),
                new NodeDefinition("tail", ProduceExecutor.NodeType, "tail", null, Param("increment", 1))
            ],
            [
                new EdgeDefinition("c1", "ok", "next", "ng", "exec", "control"),
                new EdgeDefinition("c2", "ng", "next", "tail", "exec", "control")
            ]);

        var (session, seg1) = await sessions.StartAsync(workflow,
            new VisionRunOptions(DebugRunMode.Breakpoints, null, ["ok"], BreakOnNg: true));
        Assert.True(seg1.Success, seg1.Error);
        Assert.Equal("Breakpoint", seg1.DebugState);
        Assert.Equal("ok", seg1.HaltNodeId);
        Assert.Equal(0, DecisionExecutor.Count("ok"));

        var seg2 = await sessions.ContinueAsync(session, default);
        Assert.True(seg2.Success, seg2.Error);
        Assert.Equal("Breakpoint", seg2.DebugState);
        Assert.Equal("ng", seg2.HaltNodeId);
        Assert.Contains("NG breakpoint", seg2.HaltReason);
        Assert.Equal(1, DecisionExecutor.Count("ok"));
        Assert.Equal(1, DecisionExecutor.Count("ng"));
        Assert.Equal(0, ProduceExecutor.Count("tail"));

        var seg3 = await sessions.ContinueAsync(session, default);
        Assert.True(seg3.Success, seg3.Error);
        Assert.Equal("Complete", seg3.DebugState);
        Assert.Equal(1, DecisionExecutor.Count("ng"));
        Assert.Equal(1, ProduceExecutor.Count("tail"));
        session.Dispose();
    }

    [Fact]
    public async Task Session_RequiresBreakpointsMode()
    {
        await using var provider = BuildProvider();
        var sessions = provider.GetRequiredService<WorkflowDebugSessionService>();
        var workflow = ProduceChain("session-mode", ("a", 1));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sessions.StartAsync(workflow, new VisionRunOptions(DebugRunMode.RunNode, "a")));
    }

    [Fact]
    public async Task Session_ConcurrentRelease_AllCallersAwaitTheSameReleaseTask()
    {
        BlockingExecutor.Reset();
        ProduceExecutor.Reset();
        await using var provider = BuildProvider();
        var sessions = provider.GetRequiredService<WorkflowDebugSessionService>();
        var workflow = new VisionStudio.Abstractions.WorkflowDefinition(
            "session-concurrent-release",
            "Concurrent Release",
            [
                new NodeDefinition("a", ProduceExecutor.NodeType, "a", null, null),
                new NodeDefinition("b", BlockingExecutor.NodeType, "b", null, null)
            ],
            [new VisionStudio.Abstractions.EdgeDefinition("c1", "a", "next", "b", "exec", "control")]);

        var (session, seg1) = await sessions.StartAsync(workflow, new VisionRunOptions(DebugRunMode.Breakpoints, null, ["a"]));
        Assert.Equal("a", seg1.HaltNodeId);

        // Continue 进入阻塞节点 b：Gate 被执行持住，释放无法立即完成（复现删除请求与宿主清理交错的窗口）
        var continueTask = sessions.ContinueAsync(session, default);
        await BlockingExecutor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var first = session.ReleaseAsync();
        var second = session.ReleaseAsync();

        // 关键回归点：并发释放必须共享同一个释放任务——第二个调用等待第一个完成后再返回，
        // 否则调用方会在执行仍在运行、资源尚未释放时就释放硬件租约。
        Assert.Same(first, second);
        Assert.False(second.IsCompleted);

        BlockingExecutor.ReleaseGate.TrySetResult();
        await continueTask.ContinueWith(_ => { }, TaskScheduler.Default); // 正常返回或取消都属于预期收尾
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(session.Disposed);
    }

    private static Dictionary<string, System.Text.Json.JsonElement> Decision(string disposition)
        => new() { ["disposition"] = System.Text.Json.JsonSerializer.SerializeToElement(disposition) };

    private sealed class DecisionExecutor : IVisionNodeExecutor
    {
        public const string NodeType = "test.disposition";
        public string Type => NodeType;
        private static readonly ConcurrentQueue<(string Node, string Disposition)> Decisions = new();

        public static void Reset() { while (Decisions.TryDequeue(out _)) { } }
        public static int Count(string nodeId) => Decisions.Count(x => x.Node == nodeId);

        public static NodeCatalogItem Catalog { get; } = new(
            NodeType, "Disposition", "Test",
            [new PortDescriptor("exec", VisionDataType.Control)],
            [new PortDescriptor("next", VisionDataType.Control), new PortDescriptor("disposition", VisionDataType.String)],
            [new ParameterDescriptor("disposition", "Disposition", "string", "OK")]);

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            var disposition = node.GetString("disposition", "OK");
            Decisions.Enqueue((node.Id, disposition));
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue> { ["disposition"] = VisionValue.String(disposition) },
                new Dictionary<string, object?> { ["disposition"] = disposition }));
        }
    }

    private static WorkflowDefinition EffectThenProduceWorkflow(string id)
    {
        var workflow = ProduceChain(id, ("compute", 5));
        var nodes = workflow.Nodes.Prepend(new NodeDefinition("effect", EffectExecutor.NodeType, "effect", null, null)).ToArray();
        var edges = workflow.Edges.Prepend(new EdgeDefinition("ce", "effect", "next", "compute", "exec", "control")).ToArray();
        return workflow with { Nodes = nodes, Edges = edges };
    }

    private static WorkflowDefinition ProduceChain(string id, params (string NodeId, double Increment)[] nodes)
    {
        var definitions = nodes
            .Select(x => new NodeDefinition(x.NodeId, ProduceExecutor.NodeType, x.NodeId, null, new Dictionary<string, System.Text.Json.JsonElement>
            {
                ["increment"] = System.Text.Json.JsonSerializer.SerializeToElement(x.Increment)
            }))
            .ToArray();
        var edges = new List<VisionStudio.Abstractions.EdgeDefinition>();
        for (var i = 0; i < nodes.Length - 1; i++)
            edges.Add(new VisionStudio.Abstractions.EdgeDefinition($"c{i}", nodes[i].NodeId, "next", nodes[i + 1].NodeId, "exec", "control"));
        for (var i = 1; i < nodes.Length; i++)
            edges.Add(new VisionStudio.Abstractions.EdgeDefinition($"d{i}", nodes[i - 1].NodeId, "value", nodes[i].NodeId, "value"));
        return new VisionStudio.Abstractions.WorkflowDefinition(id, "Debug Chain", definitions, edges);
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        services.AddWorkflowDSL();

        var registry = new VisionNodeRegistry();
        registry.Register(ProduceExecutor.Catalog, new ProduceExecutor(), "test");
        registry.Register(EffectExecutor.Catalog, new EffectExecutor(), "test");
        registry.Register(BlockingExecutor.Catalog, new BlockingExecutor(), "test");
        registry.Register(DecisionExecutor.Catalog, new DecisionExecutor(), "test");
        services.AddSingleton(registry);
        services.AddSingleton<WorkflowPlanCache>();
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();
        services.AddTransient<WorkflowCoreVisionRunner>();
        services.AddSingleton<WorkflowDebugSessionService>();
        return services.BuildServiceProvider();
    }

    private sealed class ProduceExecutor : IVisionNodeExecutor
    {
        public const string NodeType = "test.produce";
        public string Type => NodeType;
        public static readonly ConcurrentQueue<(string Node, double Value)> Produces = new();

        public static void Reset()
        {
            while (Produces.TryDequeue(out _)) { }
        }

        public static int Count(string nodeId) => Produces.Count(x => x.Node == nodeId);

        public static double Value(string nodeId) => Produces.Last(x => x.Node == nodeId).Value;

        public static NodeCatalogItem Catalog { get; } = new(
            NodeType, "Produce", "Test",
            [new PortDescriptor("exec", VisionDataType.Control), new PortDescriptor("value", VisionDataType.Double, Required: false)],
            [new PortDescriptor("value", VisionDataType.Double), new PortDescriptor("next", VisionDataType.Control)],
            [new ParameterDescriptor("increment", "Increment", "number", 1)]);

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            var input = context.TryGetValue("value", out var incoming) && incoming.Value is not null
                ? Convert.ToDouble(incoming.Value)
                : 0d;
            var result = input + node.GetDouble("increment", 0);
            Produces.Enqueue((node.Id, result));
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue> { ["value"] = VisionValue.Double(result) },
                new Dictionary<string, object?> { ["value"] = result }));
        }
    }

    private sealed class EffectExecutor : IVisionNodeExecutor
    {
        public const string NodeType = "test.effect";
        public string Type => NodeType;
        public static int Invocations;

        public static void Reset() => Invocations = 0;

        public static NodeCatalogItem Catalog { get; } = new(
            NodeType, "Effect", "Test",
            [new PortDescriptor("exec", VisionDataType.Control)],
            [new PortDescriptor("next", VisionDataType.Control)],
            [],
            Capabilities: new VisionToolCapabilities(SupportsRunNode: false));

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Invocations);
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(),
                new Dictionary<string, object?> { ["executed"] = node.Id }));
        }
    }

    /// <summary>
    /// 可控阻塞节点：进入后挂起直到测试放行，且故意忽略取消——用于复现“执行已进入但尚未收尾”的窗口，
    /// 让并发释放必须真正等待执行退出（而不是提前返回）才能完成。
    /// </summary>
    private sealed class BlockingExecutor : IVisionNodeExecutor
    {
        public const string NodeType = "test.blocking";
        public string Type => NodeType;

        public static TaskCompletionSource Entered { get; private set; } = NewTcs();
        public static TaskCompletionSource ReleaseGate { get; private set; } = NewTcs();

        private static TaskCompletionSource NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static void Reset()
        {
            Entered = NewTcs();
            ReleaseGate = NewTcs();
        }

        public static NodeCatalogItem Catalog { get; } = new(
            NodeType, "Blocking", "Test",
            [new PortDescriptor("exec", VisionDataType.Control)],
            [new PortDescriptor("next", VisionDataType.Control)],
            []);

        public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await ReleaseGate.Task;
            return new NodeExecutorResult(
                new Dictionary<string, VisionValue>(),
                new Dictionary<string, object?> { ["released"] = node.Id });
        }
    }

    [Fact]
    public async Task Session_BreakpointsInsideParallelBranches_HaltAndResumeToCompleteJoin()
    {
        ProduceExecutor.Reset();
        await using var provider = BuildFlowProvider();
        var sessions = provider.GetRequiredService<WorkflowDebugSessionService>();
        var workflow = new WorkflowDefinition(
            "parallel-debug",
            "Parallel Debug",
            [
                new NodeDefinition("par", BuiltInNodeTypes.FlowParallel, "par", null, null),
                new NodeDefinition("a1", ProduceExecutor.NodeType, "a1", null, Param("increment", 2)),
                new NodeDefinition("a2", ProduceExecutor.NodeType, "a2", null, Param("increment", 3)),
                new NodeDefinition("b1", ProduceExecutor.NodeType, "b1", null, Param("increment", 5)),
                new NodeDefinition("b2", ProduceExecutor.NodeType, "b2", null, Param("increment", 7)),
                new NodeDefinition("join", BuiltInNodeTypes.FlowJoin, "join", null, null)
            ],
            [
                new EdgeDefinition("c1", "par", "branch1", "a1", "exec", "control"),
                new EdgeDefinition("c2", "a1", "next", "a2", "exec", "control"),
                new EdgeDefinition("c3", "a2", "next", "join", "branch1", "control"),
                new EdgeDefinition("c4", "par", "branch2", "b1", "exec", "control"),
                new EdgeDefinition("c5", "b1", "next", "b2", "exec", "control"),
                new EdgeDefinition("c6", "b2", "next", "join", "branch2", "control"),
                new EdgeDefinition("d1", "a1", "value", "a2", "value"),
                new EdgeDefinition("d2", "b1", "value", "b2", "value")
            ]);

        var (session, seg1) = await sessions.StartAsync(workflow, new VisionRunOptions(DebugRunMode.Breakpoints, null, ["b2"]));
        Assert.True(seg1.Success, seg1.Error);
        Assert.Equal("Breakpoint", seg1.DebugState);
        Assert.Equal("b2", seg1.HaltNodeId);
        Assert.Equal(1, ProduceExecutor.Count("b1"));
        Assert.Equal(0, ProduceExecutor.Count("b2"));

        var seg2 = await sessions.ContinueAsync(session, default);
        Assert.True(seg2.Success, seg2.Error);
        Assert.Equal("Complete", seg2.DebugState);
        Assert.Equal(5, ProduceExecutor.Value("a2"));
        Assert.Equal(12, ProduceExecutor.Value("b2"));
        var joinReport = Assert.Single(seg2.NodeReports, r => r.NodeId == "join");
        Assert.Equal(2L, Convert.ToInt64(joinReport.Outputs!["completedCount"].Value));
        var completedBranches = Assert.IsAssignableFrom<IReadOnlyList<string>>(joinReport.Summary[NodeSummaryKeys.BranchCompleted]);
        Assert.Equal(2, completedBranches.Count);
        session.Dispose();
    }

    [Fact]
    public async Task DebugRun_DryRunSideEffects_SkipsHardwareWritesAndNeverAppliesInFullMode()
    {
        EffectExecutor.Reset();
        ProduceExecutor.Reset();
        await using var provider = BuildFlowProvider();
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var workflow = new WorkflowDefinition(
            "dry-run-debug",
            "DryRun Debug",
            [
                new NodeDefinition("eff", EffectWithOutputExecutor.NodeType, "eff", null, null),
                new NodeDefinition("compute", ProduceExecutor.NodeType, "compute", null, Param("increment", 4))
            ],
            [
                new EdgeDefinition("c1", "eff", "next", "compute", "exec", "control"),
                new EdgeDefinition("d1", "eff", "value", "compute", "value")
            ]);

        var dry = await runner.RunAsync(workflow, new VisionRunOptions(DebugRunMode.RunNode, "compute") { DryRunSideEffects = true });
        Assert.True(dry.Success, dry.Error);
        Assert.Equal(0, EffectWithOutputExecutor.Invocations);
        var effReport = Assert.Single(dry.NodeReports, r => r.NodeId == "eff");
        Assert.Equal(true, effReport.Summary["dryRun"]);
        Assert.Equal(true, effReport.Summary["sideEffectSkipped"]);
        Assert.Equal(4d, ProduceExecutor.Value("compute"));

        // Full mode MUST NEVER skip real side-effect writes even if DryRunSideEffects=true.
        var full = await runner.RunAsync(workflow, new VisionRunOptions(DebugRunMode.Full) { DryRunSideEffects = true });
        Assert.True(full.Success, full.Error);
        Assert.Equal(1, EffectWithOutputExecutor.Invocations);
        Assert.Equal(104d, ProduceExecutor.Value("compute"));
    }

    [Fact]
    public async Task DebugRun_ConditionalSideEffect_UntakenBranchAllowed_TakenBranchBlockedAtRuntime()
    {
        EffectExecutor.Reset();
        ProduceExecutor.Reset();
        await using var provider = BuildFlowProvider();
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();

        WorkflowDefinition BuildConditional(bool branchTrue) => new(
            "cond-guard",
            "Conditional Guard",
            [
                new NodeDefinition("flag", BoolConstExecutor.NodeType, "flag", null, Param("value", branchTrue)),
                new NodeDefinition("ifn", BuiltInNodeTypes.FlowIf, "ifn", null, Param("mode", "boolean")),
                new NodeDefinition("safe", ProduceExecutor.NodeType, "safe", null, Param("increment", 1)),
                new NodeDefinition("risky", EffectExecutor.NodeType, "risky", null, null),
                new NodeDefinition("merge", BuiltInNodeTypes.FlowMerge, "merge", null, null),
                new NodeDefinition("tail", ProduceExecutor.NodeType, "tail", null, Param("increment", 2))
            ],
            [
                new EdgeDefinition("c1", "flag", "next", "ifn", "exec", "control"),
                new EdgeDefinition("d1", "flag", "result", "ifn", "condition"),
                new EdgeDefinition("c2", "ifn", "true", "safe", "exec", "control"),
                new EdgeDefinition("c3", "ifn", "false", "risky", "exec", "control"),
                new EdgeDefinition("c4", "safe", "next", "merge", "case1", "control"),
                new EdgeDefinition("c5", "risky", "next", "merge", "case2", "control"),
                new EdgeDefinition("c6", "merge", "next", "tail", "exec", "control")
            ]);

        // False branch has side-effect node, but runtime takes True branch -> succeeds without AllowSideEffects!
        var untaken = await runner.RunAsync(BuildConditional(true), new VisionRunOptions(DebugRunMode.RunNode, "tail"));
        Assert.True(untaken.Success, untaken.Error);
        Assert.Equal(0, EffectExecutor.Invocations);

        // Runtime actually takes False branch -> blocked at runtime before executing risky!
        var taken = await runner.RunAsync(BuildConditional(false), new VisionRunOptions(DebugRunMode.RunNode, "tail"));
        Assert.False(taken.Success);
        Assert.Contains("external side effects", taken.Error);
        Assert.Equal(0, EffectExecutor.Invocations);
    }

    private static Dictionary<string, System.Text.Json.JsonElement> Param(string key, object value)
        => new() { [key] = System.Text.Json.JsonSerializer.SerializeToElement(value) };

    private static ServiceProvider BuildFlowProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        services.AddWorkflowDSL();

        var registry = new VisionNodeRegistry();
        registry.Register(ProduceExecutor.Catalog, new ProduceExecutor(), "test");
        registry.Register(EffectExecutor.Catalog, new EffectExecutor(), "test");
        registry.Register(EffectWithOutputExecutor.Catalog, new EffectWithOutputExecutor(), "test");
        registry.Register(BoolConstExecutor.Catalog, new BoolConstExecutor(), "test");
        registry.Register(BuiltInNodeCatalog.Require(BuiltInNodeTypes.FlowParallel), new VisionStudio.Engine.Nodes.ParallelMarkerNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require(BuiltInNodeTypes.FlowJoin), new VisionStudio.Engine.Nodes.JoinNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require(BuiltInNodeTypes.FlowIf), new VisionStudio.Engine.Nodes.IfConditionNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require(BuiltInNodeTypes.FlowMerge), new VisionStudio.Engine.Nodes.FlowMergeNode(), "builtin");
        services.AddSingleton(registry);
        services.AddSingleton<WorkflowPlanCache>();
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();
        services.AddTransient<WorkflowCoreVisionRunner>();
        services.AddSingleton<WorkflowDebugSessionService>();
        return services.BuildServiceProvider();
    }

    private sealed class EffectWithOutputExecutor : IVisionNodeExecutor
    {
        public const string NodeType = "test.effectOutput";
        public string Type => NodeType;
        public static int Invocations;

        public static NodeCatalogItem Catalog { get; } = new(
            NodeType, "EffectOutput", "Test",
            [new PortDescriptor("exec", VisionDataType.Control)],
            [
                new PortDescriptor("written", VisionDataType.Boolean),
                new PortDescriptor("value", VisionDataType.Double),
                new PortDescriptor("diagnostics", VisionDataType.String),
                new PortDescriptor("next", VisionDataType.Control)
            ],
            [],
            Actions: [new NodeActionDeclaration(NodeActionKind.DeviceWrite, NodeActionCompletion.Synchronous)]);

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Invocations);
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["written"] = VisionValue.Boolean(true),
                    ["value"] = VisionValue.Double(100),
                    ["diagnostics"] = VisionValue.String("{}")
                },
                new Dictionary<string, object?> { ["executed"] = node.Id }));
        }
    }

    private sealed class BoolConstExecutor : IVisionNodeExecutor
    {
        public const string NodeType = "test.boolConst";
        public string Type => NodeType;

        public static NodeCatalogItem Catalog { get; } = new(
            NodeType, "BoolConst", "Test",
            [new PortDescriptor("exec", VisionDataType.Control)],
            [new PortDescriptor("result", VisionDataType.Boolean), new PortDescriptor("next", VisionDataType.Control)],
            [new ParameterDescriptor("value", "Value", "boolean", true)]);

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            var value = node.GetBool("value", true);
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue> { ["result"] = VisionValue.Boolean(value) },
                new Dictionary<string, object?> { ["value"] = value }));
        }
    }
}
