using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Workflow;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.AI.Tests;

public sealed class NaturalLanguageWorkflowBuilderTests
{
    [Fact]
    public void FourHolesWithSpacingAndPlc_ProducesExpectedSkeletonAndCompiles()
    {
        var builder = new NaturalLanguageWorkflowBuilder();
        var draft = builder.Build(new WorkflowDraftRequest(
            "我需要检测一个金属零件上的四个圆孔，测量孔径和孔间距，判断是否超差，并将结果发送给PLC。"));

        Assert.Equal(4, draft.Workflow.Nodes.Count(node => node.Type == "measure.caliperCircle"));
        Assert.Equal(3, draft.Workflow.Nodes.Count(node => node.Type == "measure.circleSpacing"));
        Assert.Contains(draft.Workflow.Nodes, node => node.Type == "device.writeTag");
        Assert.Contains(draft.RequiredConfirmations, item => item.Contains("PLC", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(draft.Assumptions, item => item.Code == "pixel-units");
        Assert.Equal("PendingCompile", draft.Validation.Status);

        var compiled = Compile(draft.Workflow);
        Assert.Equal(draft.Workflow.Nodes.Count, compiled.OrderedNodeIds.Count);
    }

    [Theory]
    [InlineData("检测两个圆孔", 2)]
    [InlineData("检测4个孔", 4)]
    [InlineData("测量十个圆孔", 8)]
    public void HoleCount_IsParsedFromRequirement(string requirement, int expected)
    {
        var draft = new NaturalLanguageWorkflowBuilder().Build(new WorkflowDraftRequest(requirement));

        Assert.Equal(expected, draft.Workflow.Nodes.Count(node => node.Type == "measure.caliperCircle"));
    }

    [Fact]
    public void NoDimensionChecks_StillProducesACompilableResultPath()
    {
        var draft = new NaturalLanguageWorkflowBuilder().Build(new WorkflowDraftRequest(
            "定位四个圆孔，只输出结果，不测孔径"));

        var compiled = Compile(draft.Workflow);
        Assert.Contains("result-pass", compiled.OrderedNodeIds);
    }

    [Fact]
    public void EmptyRequirement_IsRejected()
    {
        var builder = new NaturalLanguageWorkflowBuilder();

        Assert.Throws<ArgumentException>(() => builder.Build(new WorkflowDraftRequest("  ")));
    }

    [Fact]
    public void ParameterDiff_ShowsCurrentAndSuggestedValues()
    {
        var node = new NodeDefinition(
            "circle-1",
            "measure.caliperCircle",
            null,
            null,
            new Dictionary<string, System.Text.Json.JsonElement>
            {
                ["minContrast"] = System.Text.Json.JsonSerializer.SerializeToElement(8),
                ["caliperCount"] = System.Text.Json.JsonSerializer.SerializeToElement(72)
            });
        var recommendations = new[]
        {
            new CircleParameterRecommendation("minContrast", "8", "5", "low contrast", 0.8, "Medium"),
            new CircleParameterRecommendation("caliperCount", "72", "144", "sparse points", 0.9, "Low")
        };

        var diff = ParameterDiffBuilder.FromRecommendations(node, recommendations);

        Assert.Equal(2, diff.Count);
        Assert.Equal("8", diff[0].CurrentValue);
        Assert.Equal("5", diff[0].SuggestedValue);
        var updated = ParameterDiffBuilder.Apply(node, recommendations);
        Assert.Equal(5, updated.Parameters!["minContrast"].GetDouble());
        Assert.Equal(144, updated.Parameters!["caliperCount"].GetDouble());
    }

    private static CompiledWorkflow Compile(WorkflowDefinition workflow)
    {
        var registry = new VisionNodeRegistry();
        foreach (var catalog in BuiltInNodeCatalog.Items)
            registry.Register(catalog, new NoopExecutor(catalog.Type), "test-catalog");
        return new VisionWorkflowCompiler(registry).Compile(workflow);
    }

    private sealed class NoopExecutor(string type) : IVisionNodeExecutor
    {
        public string Type => type;

        public ValueTask<NodeExecutorResult> ExecuteAsync(
            NodeExecutionContext context,
            NodeDefinition node,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(),
                new Dictionary<string, object?>()));
    }
}