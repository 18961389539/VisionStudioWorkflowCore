using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;
using Xunit;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 发布前坐标链完整性（coordinate.point 部分）：像素来源 + 物理帧名必须在 compile/publish 阶段被拒绝，
/// 防止"界面标了工件坐标系、实际按像素执行"的配方进入产线。这是运行期 CoordinatePointNode 校验的发布期镜像。
/// </summary>
public sealed class CoordinateChainPublishValidationTests
{
    [Fact]
    public void Publish_RejectsPixelSourceWithPhysicalFrame()
    {
        var compiler = Compiler();
        var node = new NodeDefinition("pt", "coordinate.point", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"sourceMode":"detection","frame":"Workpiece","unit":"mm"}"""));
        var error = Assert.Throws<InvalidOperationException>(() =>
            compiler.Compile(new WorkflowDefinition("wf", "wf", [node], [])));
        Assert.Contains("physical/mechanical coordinate frame", error.Message);
    }

    [Fact]
    public void Publish_RejectsManualPixelUnitWithPhysicalFrame()
    {
        var compiler = Compiler();
        var node = new NodeDefinition("pt", "coordinate.point", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"sourceMode":"manual","frame":"World","unit":"px"}"""));
        var error = Assert.Throws<InvalidOperationException>(() =>
            compiler.Compile(new WorkflowDefinition("wf", "wf", [node], [])));
        Assert.Contains("physical/mechanical coordinate frame", error.Message);
    }

    [Fact]
    public void Publish_AllowsManualPhysicalPoint()
    {
        var compiler = Compiler();
        var node = new NodeDefinition("pt", "coordinate.point", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"sourceMode":"manual","frame":"Workpiece","unit":"mm","valid":true}"""));
        var compiled = compiler.Compile(new WorkflowDefinition("wf", "wf", [node], []));
        Assert.Contains("pt", compiled.OrderedNodeIds);
    }

    [Fact]
    public void Publish_AllowsDetectionWithCameraFrame()
    {
        var compiler = Compiler();
        var node = new NodeDefinition("pt", "coordinate.point", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"sourceMode":"detection","frame":"CamLeft","unit":"px","coordinateSpace":"pixel"}"""));
        var compiled = compiler.Compile(new WorkflowDefinition("wf", "wf", [node], []));
        Assert.Contains("pt", compiled.OrderedNodeIds);
    }

    private static VisionWorkflowCompiler Compiler()
    {
        var registry = new VisionNodeRegistry();
        foreach (var item in BuiltInNodeCatalog.Items)
            registry.Register(item, new NoopExecutor(item.Type), "test-catalog");
        return new VisionWorkflowCompiler(registry);
    }

    private sealed class NoopExecutor(string type) : IVisionNodeExecutor
    {
        public string Type { get; } = type;

        public ValueTask<NodeExecutorResult> ExecuteAsync(
            NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(), new Dictionary<string, object?>()));
    }
}