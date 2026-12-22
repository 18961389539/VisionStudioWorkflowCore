using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using System.Text.Json;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class FlatFieldCorrectNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "image.flatFieldCorrect";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        var mode = node.GetString("referenceMode", "gainOffset");
        if (mode != "offset" && !connectedInputs.Contains("bright"))
            throw new InvalidOperationException($"Node '{node.Id}' gain correction requires a bright reference.");
        if (mode != "gain" && node.GetString("darkPolicy", "skip") == "fail" && !connectedInputs.Contains("dark"))
            throw new InvalidOperationException($"Node '{node.Id}' requires a dark reference under its current policy.");
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => FlatFieldCorrection.ExecuteAsync(context, node, cancellationToken);
}
