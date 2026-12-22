using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class TransformCoordinatePoseNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformCoordinatePose";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => CoordinatePoseTransformImplementation.ExecuteAsync(context, node, cancellationToken);
}
