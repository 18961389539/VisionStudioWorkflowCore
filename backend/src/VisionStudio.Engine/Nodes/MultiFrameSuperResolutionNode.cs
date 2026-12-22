using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.OpenCv.Fusion;

namespace VisionStudio.Engine.Nodes;

public sealed class MultiFrameSuperResolutionNode : IVisionNodeExecutor
{
    public string Type => "image.multiFrameSuperResolution";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var frameSet = context.Require<IVisionFrameSet>("frameSet");
        var mats = frameSet.Images
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Value)
            .OfType<VisionImage>()
            .Where(vi => !vi.Mat.Empty())
            .Select(vi => vi.Mat)
            .ToArray();

        var transformsJson = context.TryGetValue("transformsJson", out var txVal) && txVal.Value is string txStr
            ? txStr : node.GetString("transformsJson", "");
        var knownShifts = ParseShifts(transformsJson);

        var maxIterations = node.GetInt("maxIterations", 8);
        var minPhaseSpread = node.GetDouble("minPhaseSpread", 0.15);
        var maxMotionOutlierRatio = node.GetDouble("maxMotionOutlierRatio", 0.25);
        var maxPixelsBudget = node.GetInt("maxPixelsBudget", 4_000_000);

        using var res = MultiFrameReconstruction.Reconstruct2x(
            mats,
            knownShifts,
            maxIterations,
            minPhaseSpread,
            maxMotionOutlierRatio,
            maxPixelsBudget,
            cancellationToken);

        const string coordNote = "experimental-2x-grid: pixel size halved (0.5x original); do not reuse original pixel-to-mm scale.";
        var diag = CoordinateValidation.Diagnostics(
            Type,
            ("scaleFactor", 2),
            ("acceptedFrameCount", res.AcceptedFrameCount),
            ("backProjectionResidual", res.BackProjectionResidual),
            ("degraded", res.Degraded),
            ("degradeReason", res.DegradeReason),
            ("coordinateScaleNote", coordNote));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(res.Reconstructed.Clone())),
            ["samplingCoverageMap"] = VisionValue.Image(VisionImage.Own(res.SamplingCoverageMap.Clone())),
            ["validMask"] = VisionValue.Image(VisionImage.Own(res.ValidMask.Clone())),
            ["backProjectionResidual"] = VisionValue.Double(double.IsFinite(res.BackProjectionResidual) ? res.BackProjectionResidual : -1.0),
            ["degraded"] = VisionValue.Boolean(res.Degraded),
            ["degradeReason"] = VisionValue.String(res.DegradeReason),
            ["coordinateScaleNote"] = VisionValue.String(coordNote),
            ["diagnostics"] = VisionValue.String(diag)
        };

        var summary = new Dictionary<string, object?>
        {
            ["scaleFactor"] = 2,
            ["acceptedFrameCount"] = res.AcceptedFrameCount,
            ["backProjectionResidual"] = res.BackProjectionResidual,
            ["degraded"] = res.Degraded,
            ["degradeReason"] = res.DegradeReason
        };

        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    private static List<(double Dx, double Dy)>? ParseShifts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        var list = new List<(double Dx, double Dy)>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var dx = el.TryGetProperty("dx", out var xEl) ? xEl.GetDouble() : 0.0;
            var dy = el.TryGetProperty("dy", out var yEl) ? yEl.GetDouble() : 0.0;
            list.Add((dx, dy));
        }
        return list;
    }
}
