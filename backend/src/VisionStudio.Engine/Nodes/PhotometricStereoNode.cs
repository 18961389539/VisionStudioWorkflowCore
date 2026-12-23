using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.OpenCv.Surface;

namespace VisionStudio.Engine.Nodes;

public sealed class PhotometricStereoNode : IVisionNodeExecutor
{
    public string Type => "surface.photometricStereo";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var frameSet = context.Require<IVisionFrameSet>("frameSet");
        var lightsJson = context.TryGetValue("lightsJson", out var lVal) && lVal.Value is string lStr && !string.IsNullOrWhiteSpace(lStr)
            ? lStr : node.GetString("lightsJson", "");
        if (string.IsNullOrWhiteSpace(lightsJson))
            throw new InvalidOperationException("surface.photometricStereo requires lightsJson calibration.");

        var lights = ParseLights(lightsJson);
        var frames = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in frameSet.Images)
        {
            if (kv.Value is VisionImage vi && !vi.Mat.Empty())
                frames[kv.Key] = vi.Mat;
        }

        var darkField = context.TryGetValue("darkField", out var dfVal) && dfVal.Value is VisionImage dfImg && !dfImg.Mat.Empty()
            ? dfImg.Mat : null;

        var roi = ContourNodesHelper.ResolveRoi(context, node);
        var firstMat = frames.Values.FirstOrDefault() ?? throw new InvalidOperationException("frameSet contains no valid images.");
        using var roiMask = roi?.BuildMaskForMeasurement(firstMat.Size(), cancellationToken);

        var satThresh = node.GetDouble("saturationThreshold", 250.0);
        var shadowThresh = node.GetDouble("shadowThreshold", 5.0);
        var maxResidual = node.GetDouble("maxResidual", 0.20);
        var minValidDirs = node.GetInt("minValidDirections", 3);
        var maxCond = node.GetDouble("maxConditionNumber", 50.0);
        var bitDepth = node.GetInt("bitDepth", 0);

        using var res = PhotometricStereo.Reconstruct(
            frames,
            lights,
            darkField,
            roiMask,
            satThresh,
            shadowThresh,
            maxResidual,
            minValidDirs,
            maxCond,
            cancellationToken,
            bitDepth);

        var diag = CoordinateValidation.Diagnostics(
            Type,
            ("lightCount", lights.Length),
            ("conditionNumber", res.ConditionNumber),
            ("validRatio", res.ValidRatio),
            ("heightCalibrated", false));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["normalX"] = VisionValue.Image(VisionImage.Own(res.TakeNormalX())),
            ["normalY"] = VisionValue.Image(VisionImage.Own(res.TakeNormalY())),
            ["normalZ"] = VisionValue.Image(VisionImage.Own(res.TakeNormalZ())),
            ["albedo"] = VisionValue.Image(VisionImage.Own(res.TakeAlbedo())),
            ["residual"] = VisionValue.Image(VisionImage.Own(res.TakeResidual())),
            ["validMask"] = VisionValue.Image(VisionImage.Own(res.TakeValidMask())),
            ["confidenceMap"] = VisionValue.Image(VisionImage.Own(res.TakeConfidenceMap())),
            ["conditionNumber"] = VisionValue.Double(res.ConditionNumber),
            ["validRatio"] = VisionValue.Double(res.ValidRatio),
            ["diagnostics"] = VisionValue.String(diag)
        };

        var summary = new Dictionary<string, object?>
        {
            ["lightCount"] = lights.Length,
            ["conditionNumber"] = res.ConditionNumber,
            ["validRatio"] = res.ValidRatio
        };

        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    private static PhotometricLight[] ParseLights(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("lightsJson must be a JSON array.");
        var list = new List<PhotometricLight>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var key = el.GetProperty("frameKey").GetString() ?? "";
            var lx = el.GetProperty("lx").GetDouble();
            var ly = el.GetProperty("ly").GetDouble();
            var lz = el.GetProperty("lz").GetDouble();
            var intensity = el.TryGetProperty("intensity", out var iEl) && iEl.ValueKind == JsonValueKind.Number
                ? iEl.GetDouble() : 1.0;
            list.Add(new PhotometricLight(key, lx, ly, lz, intensity));
        }
        return list.ToArray();
    }
}
