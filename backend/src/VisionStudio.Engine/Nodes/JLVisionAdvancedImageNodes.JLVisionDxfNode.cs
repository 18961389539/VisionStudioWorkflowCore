using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 旧版 jlvision.dxf 别名执行器：只服务拆分前保存的流程，按 operator 分发到导入/导出实现。
/// 新文档在编译/加载入口由 NodeTypeMigration 改写为 jlvision.dxfImport / jlvision.dxfExport。
/// </summary>
public sealed class JLVisionDxfNode : IVisionNodeExecutor
{
    public string Type => "jlvision.dxf";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "read", "read", "write");
        return ValueTask.FromResult(operation == "write"
            ? JLVisionDxfOperations.Export(context, node, cancellationToken, Type)
            : JLVisionDxfOperations.Import(node, cancellationToken, Type));
    }
}
