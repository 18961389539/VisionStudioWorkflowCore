using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static partial class LineTransformImplementation
{
    public static ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException("coordinate.transformLine requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard("coordinate.transformLine", () => ExecuteCore(context, node, cancellationToken));
    }

    private static ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var options = LineTransformOptionsReader.Read(node);
        var hasLine = context.TryGetValue("line", out var lineValue);
        var hasLine3D = context.TryGetValue("line3D", out var line3DValue);
        var hasLineJson = options.LineJson.Length > 0;
        var inputCount = (hasLine ? 1 : 0) + (hasLine3D ? 1 : 0) + (hasLineJson ? 1 : 0);
        if (inputCount == 0)
            throw new InvalidOperationException("coordinate.transformLine.lineRequired: connect exactly one of line (Line2D), line3D (CoordinateLine3D) or provide a non-empty lineJson.");
        if (inputCount > 1)
            throw new InvalidOperationException("coordinate.transformLine.conflictingInputs: connect exactly one of line (Line2D), line3D (CoordinateLine3D) or lineJson; do not combine them.");

        ParsedLineJson? parsed = hasLineJson ? LineJsonParser.ParseLine(options.LineJson, options.LineKind) : null;
        var is3D = hasLine3D || (parsed is not null && parsed.Geometry.Dimension == 3);
        var hasTransform = context.TryGetValue("transform", out var transformValue);
        var hasTransform3D = context.TryGetValue("transform3D", out var transform3DValue);
        if (is3D)
        {
            if (hasTransform)
                throw new InvalidOperationException("coordinate.transformLine.conflictingInputs: 3D line input requires transform3D (Transform3D), not transform (Transform2D).");
            if (!hasTransform3D)
                throw new InvalidOperationException("coordinate.transformLine.transformRequired: connect transform3D (Transform3D) for line3D or a 3D lineJson.");
            return Execute3D(context, node, options, hasLine3D, line3DValue, parsed, transform3DValue);
        }
        if (hasTransform3D)
            throw new InvalidOperationException("coordinate.transformLine.conflictingInputs: 2D line input requires transform (Transform2D), not transform3D (Transform3D).");
        if (!hasTransform)
            throw new InvalidOperationException("coordinate.transformLine.transformRequired: connect transform (Transform2D) for line or a 2D lineJson.");
        return Execute2D(context, node, options, hasLine, lineValue, parsed, transformValue);
    }

    private static LineGeometry PrepareSource2D(LineTransformOptions options, VisionTransform2D transform, bool hasLine, VisionValue lineValue, ParsedLineJson? parsed)
    {
        if (!hasLine)
            return LineGeometryConvert.FromParsedLineJson(parsed!, transform.SourceFrame, transform.SourceUnit);
        var raw = lineValue.Require<VisionLine2D>("line");
        var length = CoordinateValidation.RequireLine(raw, "line");
        var start = new LineVec3(raw.Start.X, raw.Start.Y, 0);
        var end = new LineVec3(raw.End.X, raw.End.Y, 0);
        var delta = end - start;
        var sourceFrame = string.IsNullOrWhiteSpace(transform.SourceFrame) ? "ImagePixel" : transform.SourceFrame;
        return options.LineKind == "infiniteLine"
            ? LineGeometry.CreateInfinite(2, start, delta, length, sourceFrame, transform.SourceUnit)
            : LineGeometry.CreateSegment(2, start, end, length, sourceFrame, transform.SourceUnit);
    }

    private static LineGeometry PrepareSource3D(LineTransformOptions options, VisionTransform3D transform, bool hasLine3D, VisionValue line3DValue, ParsedLineJson? parsed)
    {
        var source = hasLine3D
            ? LineGeometryConvert.FromCoordinateLine3D(line3DValue.Require<VisionCoordinateLine3D>("line3D"), options.LineKind == "infiniteLine")
            : LineGeometryConvert.FromParsedLineJson(parsed!, transform.SourceFrame, transform.Unit);
        return source;
    }
}
