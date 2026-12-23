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
        var frameImages = new Dictionary<string, VisionImage>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in frameSet.Images)
        {
            if (kv.Value is VisionImage vi && !vi.Mat.Empty())
            {
                frames[kv.Key] = vi.Mat;
                frameImages[kv.Key] = vi;
            }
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
        var configuredBitDepth = node.GetInt("bitDepth", 0);
        var configuredAlignment = (node.GetString("uint16Alignment", "auto") ?? "auto").Trim().ToLowerInvariant();
        if (configuredAlignment is not ("auto" or "low" or "high"))
            throw new InvalidOperationException("surface.photometricStereo uint16Alignment must be auto, low or high.");
        var format = ResolveInputFormat(frameSet.Frames, frameImages, lights, configuredBitDepth, configuredAlignment);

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
            format.BitDepth,
            highBitAligned: format.HighBitAligned);

        var diag = CoordinateValidation.Diagnostics(
            Type,
            ("lightCount", lights.Length),
            ("conditionNumber", res.ConditionNumber),
            ("validRatio", res.ValidRatio),
            ("effectiveBitDepth", res.EffectiveBitDepth),
            ("effectiveMaxValue", res.EffectiveMaxValue),
            ("uint16Alignment", res.HighBitAligned ? "high" : "low"),
            ("inputFormatSource", format.Source),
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
            ["validRatio"] = res.ValidRatio,
            ["effectiveBitDepth"] = res.EffectiveBitDepth,
            ["uint16Alignment"] = res.HighBitAligned ? "high" : "low"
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

    private sealed record ResolvedInputFormat(int BitDepth, bool HighBitAligned, string Source);

    private static ResolvedInputFormat ResolveInputFormat(
        IReadOnlyDictionary<string, VisionFrameSetFrameInfo> frameInfoMap,
        IReadOnlyDictionary<string, VisionImage> frameImages,
        PhotometricLight[] lights,
        int configuredBitDepth,
        string configuredAlignment)
    {
        if (configuredBitDepth != 0 && configuredBitDepth is not (8 or 10 or 12 or 16))
            throw new InvalidOperationException("surface.photometricStereo bitDepth must be 0, 8, 10, 12 or 16.");

        int? cameraBits = null;
        int? imageBits = null;
        bool? imageHigh = null;
        bool pixelFormatHigh = false;

        foreach (var light in lights)
        {
            if (!frameImages.TryGetValue(light.FrameKey, out var image)) continue;
            if (TryGetFrameInfo(frameInfoMap, light.FrameKey, out var info))
            {
                var format = info.PixelFormat ?? "";
                if (TryParsePixelFormatBits(format, out var bits))
                {
                    if (cameraBits is not null && cameraBits != bits)
                        throw new InvalidOperationException(
                            $"surface.photometricStereo frame metadata disagrees on bit depth ({cameraBits} vs {bits}).");
                    cameraBits = bits;
                }
                pixelFormatHigh |= format.Contains("HIGH", StringComparison.OrdinalIgnoreCase) ||
                    format.Contains("MSB", StringComparison.OrdinalIgnoreCase) ||
                    format.Contains("LEFT", StringComparison.OrdinalIgnoreCase);
            }

            foreach (var (key, value) in image.Metadata)
            {
                if (key.Equals("bitDepth", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("sensorBitDepth", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("validBits", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(value, out var bits) && bits is 8 or 10 or 12 or 16)
                    {
                        if (imageBits is not null && imageBits != bits)
                            throw new InvalidOperationException("surface.photometricStereo image metadata disagrees on bit depth.");
                        imageBits = bits;
                    }
                }
                else if (key.Equals("uint16Alignment", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("bitAlignment", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseHighAlignment(value, out var high))
                    {
                        if (imageHigh is not null && imageHigh != high)
                            throw new InvalidOperationException("surface.photometricStereo image metadata disagrees on uint16 alignment.");
                        imageHigh = high;
                    }
                }
            }
        }

        var metadataBits = cameraBits ?? imageBits;
        var resolvedBits = configuredBitDepth != 0 ? configuredBitDepth : metadataBits ?? 0;
        if (resolvedBits > 0)
        {
            foreach (var image in frameImages.Values)
            {
                var containerBits = image.Mat.Depth() switch
                {
                    MatType.CV_8U => 8,
                    MatType.CV_16U => 16,
                    _ => 32
                };
                if (resolvedBits > containerBits)
                    throw new InvalidOperationException(
                        $"surface.photometricStereo resolved bit depth {resolvedBits} exceeds the {containerBits}-bit frame container.");
            }
        }

        var highAligned = configuredAlignment switch
        {
            "high" => true,
            "low" => false,
            _ => imageHigh ?? pixelFormatHigh
        };

        var source = configuredBitDepth != 0
            ? "configured:bitDepth"
            : cameraBits is not null
                ? "frameSet:pixelFormat"
                : imageBits is not null
                    ? "image:metadata"
                    : "container:default";
        return new ResolvedInputFormat(resolvedBits, highAligned, source);
    }

    private static bool TryGetFrameInfo(
        IReadOnlyDictionary<string, VisionFrameSetFrameInfo> frameInfoMap,
        string key,
        out VisionFrameSetFrameInfo info)
    {
        if (frameInfoMap.TryGetValue(key, out info!)) return true;
        foreach (var pair in frameInfoMap)
        {
            if (!string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            info = pair.Value;
            return true;
        }
        info = null!;
        return false;
    }

    private static bool TryParsePixelFormatBits(string pixelFormat, out int bits)
    {
        bits = 0;
        if (string.IsNullOrWhiteSpace(pixelFormat)) return false;
        var upper = pixelFormat.ToUpperInvariant();
        if (!upper.Contains("MONO", StringComparison.Ordinal) &&
            !upper.Contains("BAYER", StringComparison.Ordinal) &&
            !upper.Contains("RGB", StringComparison.Ordinal) &&
            !upper.Contains("BGR", StringComparison.Ordinal))
            return false;

        for (var i = 0; i < upper.Length; i++)
        {
            if (!char.IsDigit(upper[i])) continue;
            var start = i;
            while (i < upper.Length && char.IsDigit(upper[i])) i++;
            if (int.TryParse(upper.AsSpan(start, i - start), out var value) && value is 8 or 10 or 12 or 14 or 16)
            {
                bits = value;
                return true;
            }
            i--;
        }
        return false;
    }

    private static bool TryParseHighAlignment(string value, out bool high)
    {
        var normalized = value.Trim().ToLowerInvariant();
        if (normalized is "high" or "msb" or "left" or "leftaligned" or "left-aligned" or "highaligned")
        {
            high = true;
            return true;
        }
        if (normalized is "low" or "lsb" or "right" or "rightaligned" or "right-aligned" or "lowaligned")
        {
            high = false;
            return true;
        }
        high = false;
        return false;
    }
}
