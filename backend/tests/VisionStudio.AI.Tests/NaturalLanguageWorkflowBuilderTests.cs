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
    [InlineData("测量十个圆孔", 10)]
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
        for (var i = 1; i <= 4; i++)
        {
            Assert.Contains(draft.Workflow.Edges, e =>
                e.SourceNodeId == $"hole-{i}" && e.SourcePort == "found");
        }
    }

    [Fact]
    public void DiameterMmWithoutPlc_ParsesSpec_UsesDiameterMultiply_PromptsCalibration_AndOmitsPlc()
    {
        var draft = new NaturalLanguageWorkflowBuilder().Build(new WorkflowDraftRequest(
            "检测四个直径为 10±0.2 mm 的圆孔，检测孔间距，不需要写入 PLC。"));

        Assert.NotNull(draft.RequirementSpec);
        Assert.Equal("circle", draft.RequirementSpec!.Feature);
        Assert.Equal(4, draft.RequirementSpec.Count);
        Assert.Equal("diameter", draft.RequirementSpec.Measurement);
        Assert.Equal(10, draft.RequirementSpec.Nominal);
        Assert.Equal(0.2, draft.RequirementSpec.Tolerance);
        Assert.Equal("mm", draft.RequirementSpec.Unit);
        Assert.True(draft.RequirementSpec.CheckSpacing);
        Assert.False(draft.RequirementSpec.WritePLC);
        Assert.True(draft.RequirementSpec.RequireCalibration);

        // 禁止生成 PLC 写入节点
        Assert.DoesNotContain(draft.Workflow.Nodes, node => node.Type == "device.writeTag");

        // 缺少标定时提示补充标定
        Assert.Contains(draft.Assumptions, item => item.Code == "missing-calibration");
        Assert.Contains(draft.RequiredConfirmations, item => item.Contains("缺少标定", StringComparison.Ordinal));
        Assert.Contains(draft.Validation.Warnings, item => item.Contains("缺少标定", StringComparison.Ordinal));

        // 直径判定必须通过 radius * 2 换算，而不是直接把 radius 接入孔径判定
        var arithmeticNodes = draft.Workflow.Nodes.Where(node => node.Type == "value.arithmetic").ToArray();
        Assert.Equal(4, arithmeticNodes.Length);
        Assert.All(arithmeticNodes, node => Assert.Equal("multiply", node.Parameters!["op"].GetString()));
        for (var i = 1; i <= 4; i++)
        {
            Assert.Contains(draft.Workflow.Edges, e =>
                e.SourceNodeId == $"hole-{i}" && e.SourcePort == "radius"
                && e.TargetNodeId == $"diameter-{i}" && e.TargetPort == "a");
            Assert.Contains(draft.Workflow.Edges, e =>
                e.SourceNodeId == $"diameter-{i}" && e.SourcePort == "result"
                && e.TargetNodeId == $"diameter-check-{i}" && e.TargetPort == "value");

            var rangeNode = Assert.Single(draft.Workflow.Nodes, node => node.Id == $"diameter-check-{i}");
            var min = rangeNode.Parameters!["min"].GetDouble();
            var max = rangeNode.Parameters!["max"].GetDouble();
            Assert.Equal(9.8, min, 6);
            Assert.Equal(10.2, max, 6);
            Assert.Equal("inclusive", rangeNode.Parameters!["boundPolicy"].GetString());
            // 10.00 mm 合格，10.21 mm 超差
            Assert.True(10.00 >= min && 10.00 <= max);
            Assert.False(10.21 >= min && 10.21 <= max);
        }

        var compiled = Compile(draft.Workflow);
        Assert.Equal(draft.Workflow.Nodes.Count, compiled.OrderedNodeIds.Count);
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