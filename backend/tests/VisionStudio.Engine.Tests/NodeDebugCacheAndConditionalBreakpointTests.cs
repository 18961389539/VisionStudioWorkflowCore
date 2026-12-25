using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class NodeDebugCacheAndConditionalBreakpointTests
{
    private sealed class CountingSyntheticExecutor : IVisionNodeExecutor
    {
        public int Calls;
        public string Type => "image.synthetic";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var mat = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(100));
            var img = VisionImage.Own(mat);
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(img)
                },
                new Dictionary<string, object?> { ["width"] = 160, ["height"] = 160 },
                []));
        }
    }

    private sealed class CountingFilterExecutor : IVisionNodeExecutor
    {
        public int Calls;
        public string Type => "image.filter";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var src = context.Inputs["image"].Require<VisionImage>("image");
            var img = VisionImage.Own(src.Mat.Clone());
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) },
                new Dictionary<string, object?> { ["filtered"] = true },
                []));
        }
    }

    private sealed class CountingThresholdExecutor : IVisionNodeExecutor
    {
        public int Calls;
        public string Type => "image.threshold";
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var src = context.Inputs["image"].Require<VisionImage>("image");
            var img = VisionImage.Own(src.Mat.Clone());
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) },
                new Dictionary<string, object?> { ["threshold"] = node.GetInt("threshold", 100) },
                []));
        }
    }

    private static (ServiceProvider Provider, CountingSyntheticExecutor Src, CountingFilterExecutor Flt, CountingThresholdExecutor Thr) BuildRunnerProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        services.AddWorkflowDSL();

        var src = new CountingSyntheticExecutor();
        var flt = new CountingFilterExecutor();
        var thr = new CountingThresholdExecutor();

        var registry = new VisionNodeRegistry();
        registry.Register(new NodeCatalogItem(
            "image.synthetic", "Synthetic", "Test",
            [],
            [new PortDescriptor("next", VisionDataType.Control), new PortDescriptor("image", VisionDataType.Image)],
            [new ParameterDescriptor("width", "Width", "int", 160), new ParameterDescriptor("height", "Height", "int", 160)]), src, "test");
        registry.Register(new NodeCatalogItem(
            "image.filter", "Filter", "Test",
            [new PortDescriptor("exec", VisionDataType.Control), new PortDescriptor("image", VisionDataType.Image)],
            [new PortDescriptor("next", VisionDataType.Control), new PortDescriptor("image", VisionDataType.Image)],
            [new ParameterDescriptor("method", "Method", "string", "gaussian"), new ParameterDescriptor("kernelSize", "Kernel", "int", 3)]), flt, "test");
        registry.Register(new NodeCatalogItem(
            "image.threshold", "Threshold", "Test",
            [new PortDescriptor("exec", VisionDataType.Control), new PortDescriptor("image", VisionDataType.Image)],
            [new PortDescriptor("next", VisionDataType.Control), new PortDescriptor("image", VisionDataType.Image)],
            [new ParameterDescriptor("threshold", "Threshold", "int", 100)]), thr, "test");

        services.AddSingleton(registry);
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddSingleton<WorkflowPlanCache>();
        services.AddSingleton<WorkflowCoreVisionRunner>();
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<WorkflowCore.Interface.IWorkflowHost>().Start();
        return (sp, src, flt, thr);
    }

    private static Dictionary<string, JsonElement> Params(object obj)
    {
        var json = JsonSerializer.SerializeToElement(obj);
        var dict = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in json.EnumerateObject())
            dict[prop.Name] = prop.Value.Clone();
        return dict;
    }

    [Fact]
    public void NodeExecutionCacheKey_IsStableAcrossParamOrder_AndDetectsChanges()
    {
        var n1 = new NodeDefinition("n1", "image.threshold", "Threshold", null, Params(new { threshold = 100, invert = false }));
        var n2 = new NodeDefinition("n1", "image.threshold", "Threshold", null, Params(new { invert = false, threshold = 100 }));
        var n3 = new NodeDefinition("n1", "image.threshold", "Threshold", null, Params(new { threshold = 120, invert = false }));

        var inputs = new Dictionary<string, VisionValue>();
        var h1 = NodeExecutionCacheKey.Compute(n1, inputs);
        var h2 = NodeExecutionCacheKey.Compute(n2, inputs);
        var h3 = NodeExecutionCacheKey.Compute(n3, inputs);

        Assert.Equal(h1, h2);
        Assert.NotEqual(h1, h3);
    }

    [Fact]
    public void FindAffectedSubgraph_ReturnsOnlyChangedNodeAndDownstreamClosure()
    {
        var wf = new WorkflowDefinition("wf", "WF",
            [
                new("src", "image.synthetic", null, null, null),
                new("a", "image.filter", null, null, null),
                new("b", "image.threshold", null, null, null),
                new("side", "image.blur", null, null, null)
            ],
            [
                new("e1", "src", "image", "a", "image"),
                new("e2", "a", "image", "b", "image"),
                new("e3", "src", "image", "side", "image")
            ]);

        var affected = NodeExecutionCacheKey.FindAffectedSubgraph(wf, ["a"]);
        Assert.Contains("a", affected);
        Assert.Contains("b", affected);
        Assert.DoesNotContain("src", affected);
        Assert.DoesNotContain("side", affected);
    }

    [Fact]
    public async Task IntermediateCache_ReusesUnaffectedUpstreamNodes_WhenDownstreamParamChanges()
    {
        var (provider, src, flt, thr) = BuildRunnerProvider();
        await using var _ = provider;
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        using var cache = new NodeIntermediateCache();

        WorkflowDefinition BuildWorkflow(int threshold) => new("cache-test", "CacheTest",
            [
                new("src", "image.synthetic", "Src", null, Params(new { width = 160, height = 160 })),
                new("flt", "image.filter", "Filter", null, Params(new { method = "gaussian", kernelSize = 3 })),
                new("thr", "image.threshold", "Threshold", null, Params(new { threshold }))
            ],
            [
                new("e1", "src", "image", "flt", "image"),
                new("e2", "flt", "image", "thr", "image"),
                new("c1", "src", "next", "flt", "exec", "control"),
                new("c2", "flt", "next", "thr", "exec", "control")
            ]);

        var first = await runner.RunAsync(BuildWorkflow(100), new VisionRunOptions(DebugRunMode.RunNode, "thr") { IntermediateCache = cache });
        Assert.True(first.Success, first.Error);
        Assert.Equal(3, cache.Count);
        Assert.Equal(1, src.Calls);
        Assert.Equal(1, flt.Calls);
        Assert.Equal(1, thr.Calls);

        var second = await runner.RunAsync(BuildWorkflow(140), new VisionRunOptions(DebugRunMode.RunNode, "thr") { IntermediateCache = cache });
        Assert.True(second.Success, second.Error);

        Assert.Equal(1, src.Calls);
        Assert.Equal(1, flt.Calls);
        Assert.Equal(2, thr.Calls);

        var srcReport = second.NodeReports.Single(r => r.NodeId == "src");
        var fltReport = second.NodeReports.Single(r => r.NodeId == "flt");
        var thrReport = second.NodeReports.Single(r => r.NodeId == "thr");

        Assert.True(srcReport.Summary.TryGetValue("__cached", out var srcCached) && Equals(srcCached, true));
        Assert.True(fltReport.Summary.TryGetValue("__cached", out var fltCached) && Equals(fltCached, true));
        Assert.False(thrReport.Summary.ContainsKey("__cached"));
    }

    [Fact]
    public async Task ConditionalBreakpoint_HaltsOnlyWhenFieldConditionMatches()
    {
        var (provider, _, _, _) = BuildRunnerProvider();
        await using var _ = provider;
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();

        var wf = new WorkflowDefinition("cond-bp", "CondBp",
            [
                new("src", "image.synthetic", "Src", null, Params(new { width = 160, height = 160 })),
                new("thr", "image.threshold", "Threshold", null, Params(new { threshold = 100 }))
            ],
            [
                new("e1", "src", "image", "thr", "image"),
                new("c1", "src", "next", "thr", "exec", "control")
            ]);

        var nonMatching = await runner.RunAsync(wf, new VisionRunOptions(
            DebugRunMode.Breakpoints,
            Breakpoints: [],
            ConditionalBreakpoints: [new BreakpointCondition("src", "width", ">", "9999")]));
        Assert.True(nonMatching.Success, nonMatching.Error);
        Assert.Null(nonMatching.HaltNodeId);

        var matching = await runner.RunAsync(wf, new VisionRunOptions(
            DebugRunMode.Breakpoints,
            Breakpoints: [],
            ConditionalBreakpoints: [new BreakpointCondition("src", "width", ">", "64")]));
        Assert.True(matching.Success, matching.Error);
        Assert.Equal("src", matching.HaltNodeId);
        Assert.Contains("Conditional breakpoint matched", matching.HaltReason);
    }

    [Fact]
    public void NodeExecutionCacheKey_IncludesAllEightDimensions()
    {
        var baseNode = new NodeDefinition("n1", "image.threshold", "Threshold", null, Params(new { threshold = 100 }));
        var baseInputs = new Dictionary<string, VisionValue>();
        var baseCtx = new NodeCacheContext("1.0", "cal-v1", "model-v1", "opencv-4.9", "win-x64");

        var baseKey = NodeExecutionCacheKey.Compute(baseNode, baseInputs, null, baseCtx);
        var diffNodeType = NodeExecutionCacheKey.Compute(baseNode with { Type = "image.filter" }, baseInputs, null, baseCtx);
        var diffNodeVer = NodeExecutionCacheKey.Compute(baseNode, baseInputs, null, baseCtx with { NodeVersion = "2.0" });
        var diffParam = NodeExecutionCacheKey.Compute(baseNode with { Parameters = Params(new { threshold = 101 }) }, baseInputs, null, baseCtx);
        var diffCal = NodeExecutionCacheKey.Compute(baseNode, baseInputs, null, baseCtx with { CalibrationVersion = "cal-v2" });
        var diffModel = NodeExecutionCacheKey.Compute(baseNode, baseInputs, null, baseCtx with { ModelVersion = "model-v2" });
        var diffBackend = NodeExecutionCacheKey.Compute(baseNode, baseInputs, null, baseCtx with { BackendVersion = "onnx-1.19" });
        var diffEnv = NodeExecutionCacheKey.Compute(baseNode, baseInputs, null, baseCtx with { RuntimeEnvironment = "linux-x64" });

        var all = new[] { baseKey, diffNodeType, diffNodeVer, diffParam, diffCal, diffModel, diffBackend, diffEnv };
        Assert.Equal(all.Length, all.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("result.confidence < 0.8", "*", "result.confidence", "<", "0.8")]
    [InlineData("edgeCount < 2", "*", "edgeCount", "<", "2")]
    [InlineData("nodeId == thr", "thr", "nodeId", "==", "thr")]
    [InlineData("output == NG", "*", "output", "==", "NG")]
    public void BreakpointCondition_TryParseExpression_ParsesSupportedForms(
        string expr, string expectedNode, string expectedField, string expectedOp, string expectedValue)
    {
        Assert.True(BreakpointCondition.TryParseExpression(expr, out var cond));
        Assert.NotNull(cond);
        Assert.Equal(expectedNode, cond!.NodeId);
        Assert.Equal(expectedField, cond.Field);
        Assert.Equal(expectedOp, cond.Operator);
        Assert.Equal(expectedValue, cond.Value);
    }
}
