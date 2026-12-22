using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionDxfImportNode : IVisionNodeExecutor
{
    public string Type => "jlvision.dxfImport";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionDxfOperations.Import(node, cancellationToken, Type));
}
