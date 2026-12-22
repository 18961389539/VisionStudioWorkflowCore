using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionDxfExportNode : IVisionNodeExecutor
{
    public string Type => "jlvision.dxfExport";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionDxfOperations.Export(context, node, cancellationToken, Type));
}
