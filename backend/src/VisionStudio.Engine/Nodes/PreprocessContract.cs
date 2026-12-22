using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal readonly record struct PreprocessOptions(
    int[]? AllowedChannels = null,
    MatType[]? AllowedDepths = null,
    bool AllowRoi = true,
    bool SpatialTransform = false,
    string DefaultBackend = "opencv",
    string? DefaultOutputColorSpace = null);

internal sealed class PreprocessContext : IDisposable
{
    public required string NodeType { get; init; }
    public required VisionImage Source { get; init; }
    public required Mat SourceMat { get; init; }
    public required int InputBitDepth { get; init; }
    public required int? ExplicitInputBitDepth { get; init; }
    public required string OutputBitDepthSetting { get; init; }
    public required string InputColorSpace { get; init; }
    public required string InputFrame { get; init; }
    public required string OutputFrame { get; init; }
    public required VisionRoi? Roi { get; init; }
    public Mat? RoiMask { get; init; }
    public required long RoiPixelCount { get; init; }
    public required Rect RoiBounds { get; init; }
    public required int PixelBudget { get; init; }
    public required long NonFinitePixelCount { get; init; }
    public required bool ReportQualityDelta { get; init; }
    public PreprocessP1Diagnostics.QualitySnapshot? QualityBefore { get; init; }
    public required string AlgorithmBackend { get; init; }

    public void Dispose() => RoiMask?.Dispose();
}

internal static class PreprocessContract
{
    public const int MaxImageDimension = 65535;
    public const int DefaultPixelBudget = 64_000_000;

    public static PreprocessContext Prepare(
        NodeExecutionContext context,
        NodeDefinition node,
        string nodeType,
        PreprocessOptions? options = null,
        string imagePort = "image",
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException($"{nodeType} requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return PrepareFromImage(context, node, nodeType, context.RequireImage(imagePort), options, cancellationToken);
    }

    public static PreprocessContext PrepareFromImage(
        NodeExecutionContext context,
        NodeDefinition node,
        string nodeType,
        VisionImage source,
        PreprocessOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException($"{nodeType} requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var opts = options ?? new PreprocessOptions();
        var sourceMat = source.Mat;

        ValidateImageGeometry(nodeType, sourceMat);
        ValidateChannelsAndDepth(nodeType, sourceMat, opts.AllowedChannels, opts.AllowedDepths);

        var pixelBudget = ResolvePixelBudget(node, nodeType);
        CheckPixelBudget(nodeType, sourceMat.Width, sourceMat.Height, pixelBudget);

        var explicitInputBitDepth = ReadOptionalInputBitDepth(node, nodeType);
        var inputBitDepth = ResolveBitDepthBits(sourceMat.Depth(), explicitInputBitDepth);
        var outputBitDepthSetting = ReadOutputBitDepth(node, nodeType);
        var inputColorSpace = ResolveInputColorSpace(node, source, sourceMat);

        var nonFinitePixelCount = CountNonFinite(sourceMat);
        var nonFinitePolicy = node.GetString("nonFinitePolicy", "report").Trim().ToLowerInvariant();
        if (nonFinitePolicy is not ("report" or "fail" or "zero"))
            throw new InvalidOperationException($"{nodeType} nonFinitePolicy '{nonFinitePolicy}' is unsupported (report | fail | zero).");
        if (nonFinitePixelCount > 0 && nonFinitePolicy == "fail")
            throw new InvalidOperationException($"{nodeType}.nonFinitePixels: input contains {nonFinitePixelCount} NaN/Infinity pixel sample(s).");

        var roi = opts.AllowRoi ? PreprocessP1Diagnostics.ResolveRoi(context, node) : null;
        Mat? roiMask = null;
        try
        {
            if (roi is not null)
            {
                roiMask = roi.BuildMask(sourceMat.Size(), cancellationToken);
                var stats = PreprocessP1Diagnostics.Roi(roiMask, sourceMat.Size());
                if (stats.Count <= 0)
                    throw new InvalidOperationException(
                        $"{nodeType}.emptyRoi: {roi.Type} ROI covers no pixels in {sourceMat.Width}x{sourceMat.Height} image.");
                var reportQuality = node.GetBool("reportQualityDelta", false);
                var qBefore = reportQuality
                    ? PreprocessP1Diagnostics.MeasureQuality(sourceMat, roiMask, cancellationToken)
                    : (PreprocessP1Diagnostics.QualitySnapshot?)null;
                var inputFrame = string.IsNullOrWhiteSpace(source.CoordinateFrame) ? "CurrentImage" : source.CoordinateFrame;
                var outputFrame = opts.SpatialTransform ? $"image:{node.Id}:spatial" : inputFrame;
                var backend = NodeContractCatalog.ResolveBackend(nodeType);
                if (string.Equals(backend, "unspecified", StringComparison.OrdinalIgnoreCase))
                    backend = opts.DefaultBackend;

                return new PreprocessContext
                {
                    NodeType = nodeType,
                    Source = source,
                    SourceMat = sourceMat,
                    InputBitDepth = inputBitDepth,
                    ExplicitInputBitDepth = explicitInputBitDepth,
                    OutputBitDepthSetting = outputBitDepthSetting,
                    InputColorSpace = inputColorSpace,
                    InputFrame = inputFrame,
                    OutputFrame = outputFrame,
                    Roi = roi,
                    RoiMask = roiMask,
                    RoiPixelCount = stats.Count,
                    RoiBounds = stats.Bounds,
                    PixelBudget = pixelBudget,
                    NonFinitePixelCount = nonFinitePixelCount,
                    ReportQualityDelta = reportQuality,
                    QualityBefore = qBefore,
                    AlgorithmBackend = backend
                };
            }
            else
            {
                var reportQuality = node.GetBool("reportQualityDelta", false);
                var qBefore = reportQuality
                    ? PreprocessP1Diagnostics.MeasureQuality(sourceMat, null, cancellationToken)
                    : (PreprocessP1Diagnostics.QualitySnapshot?)null;
                var inputFrame = string.IsNullOrWhiteSpace(source.CoordinateFrame) ? "CurrentImage" : source.CoordinateFrame;
                var outputFrame = opts.SpatialTransform ? $"image:{node.Id}:spatial" : inputFrame;
                var backend = NodeContractCatalog.ResolveBackend(nodeType);
                if (string.Equals(backend, "unspecified", StringComparison.OrdinalIgnoreCase))
                    backend = opts.DefaultBackend;

                return new PreprocessContext
                {
                    NodeType = nodeType,
                    Source = source,
                    SourceMat = sourceMat,
                    InputBitDepth = inputBitDepth,
                    ExplicitInputBitDepth = explicitInputBitDepth,
                    OutputBitDepthSetting = outputBitDepthSetting,
                    InputColorSpace = inputColorSpace,
                    InputFrame = inputFrame,
                    OutputFrame = outputFrame,
                    Roi = null,
                    RoiMask = null,
                    RoiPixelCount = (long)sourceMat.Width * sourceMat.Height,
                    RoiBounds = new Rect(0, 0, sourceMat.Width, sourceMat.Height),
                    PixelBudget = pixelBudget,
                    NonFinitePixelCount = nonFinitePixelCount,
                    ReportQualityDelta = reportQuality,
                    QualityBefore = qBefore,
                    AlgorithmBackend = backend
                };
            }
        }
        catch
        {
            roiMask?.Dispose();
            throw;
        }
    }

    public static void ValidateImageGeometry(string nodeType, Mat mat)
    {
        if (mat is null || mat.Empty() || mat.Width < 1 || mat.Height < 1 || mat.Total() <= 0)
            throw new InvalidOperationException($"{nodeType}.imageEmpty: requires a non-empty image.");
        if (mat.Width > MaxImageDimension || mat.Height > MaxImageDimension)
            throw new InvalidOperationException(
                $"{nodeType}.invalidDimensions: image dimensions {mat.Width}x{mat.Height} exceed maximum {MaxImageDimension}.");
    }

    public static void ValidateChannelsAndDepth(string nodeType, Mat mat, int[]? allowedChannels, MatType[]? allowedDepths)
    {
        var ch = mat.Channels();
        if (allowedChannels is { Length: > 0 })
        {
            if (Array.IndexOf(allowedChannels, ch) < 0)
                throw new InvalidOperationException(
                    $"{nodeType}.unsupportedChannelCount: expected {string.Join("/", allowedChannels)} channel(s), got {ch}.");
        }
        else if (ch is not (1 or 3 or 4))
        {
            throw new InvalidOperationException(
                $"{nodeType}.unsupportedChannelCount: expected 1, 3 or 4 channels, got {ch}.");
        }

        var depth = mat.Depth();
        if (allowedDepths is { Length: > 0 })
        {
            if (Array.IndexOf(allowedDepths, depth) < 0)
                throw new InvalidOperationException(
                    $"{nodeType}.unsupportedBitDepth: depth {PreprocessP1Diagnostics.DepthName(depth)} is not supported.");
        }
        else if (depth != MatType.CV_8U && depth != MatType.CV_16U && depth != MatType.CV_32F && depth != MatType.CV_64F)
        {
            throw new InvalidOperationException(
                $"{nodeType}.unsupportedBitDepth: depth {PreprocessP1Diagnostics.DepthName(depth)} is not supported; use 8-bit, 16-bit or 32/64-bit float.");
        }
    }

    public static int ResolvePixelBudget(NodeDefinition node, string nodeType)
    {
        var hasBudget = node.Parameters is not null && node.Parameters.ContainsKey("pixelBudget");
        var budget = hasBudget
            ? node.GetInt("pixelBudget", DefaultPixelBudget)
            : node.GetInt("maxPixels", DefaultPixelBudget);
        if (budget is < 1000 or > 500_000_000)
            throw new InvalidOperationException($"{nodeType} pixelBudget/maxPixels must be within 1000..500000000.");
        return budget;
    }

    public static void CheckPixelBudget(string nodeType, int width, int height, int pixelBudget)
    {
        if (width < 1 || height < 1)
            throw new InvalidOperationException($"{nodeType}.invalidDimensions: {width}x{height} must be positive.");
        var pixels = (long)width * height;
        if (pixels > pixelBudget)
            throw new InvalidOperationException(
                $"{nodeType}.pixelBudgetExceeded: image is {width}x{height} ({pixels} px), above maxPixels/pixelBudget={pixelBudget}; downscale upstream or raise the budget.");
    }

    public static void RequireFinite(double value, string nodeType, string parameterName)
    {
        if (!double.IsFinite(value))
            throw new InvalidOperationException($"{nodeType} {parameterName} must be finite (got {value}).");
    }

    public static long CountNonFinite(Mat mat)
    {
        if (mat.Empty()) return 0;
        var depth = mat.Depth();
        if (depth != MatType.CV_32F && depth != MatType.CV_64F) return 0;
        using var copy = mat.IsContinuous() ? null : mat.Clone();
        var source = copy ?? mat;
        using var flat = source.Channels() == 1 ? null : source.Reshape(1);
        var target = flat ?? source;
        if (depth == MatType.CV_32F)
        {
            target.GetArray(out float[] values);
            long count = 0;
            foreach (var v in values)
                if (!float.IsFinite(v)) count++;
            return count;
        }
        else
        {
            target.GetArray(out double[] values);
            long count = 0;
            foreach (var v in values)
                if (!double.IsFinite(v)) count++;
            return count;
        }
    }

    /// <summary>
    /// Replaces NaN/Infinity in a CV_32F or CV_64F Mat with 0 in a newly owned clone, or returns the original if none.
    /// Prevents OpenCV/native crashes or silent undefined behavior on non-finite pixels.
    /// </summary>
    public static Mat SanitizeNonFinite(Mat mat, out long replacedCount)
    {
        replacedCount = 0;
        var depth = mat.Depth();
        if (mat.Empty() || (depth != MatType.CV_32F && depth != MatType.CV_64F)) return mat;
        replacedCount = CountNonFinite(mat);
        if (replacedCount == 0) return mat;

        var sanitized = mat.Clone();
        using var flat = sanitized.Channels() == 1 ? null : sanitized.Reshape(1);
        var target = flat ?? sanitized;
        if (depth == MatType.CV_32F)
        {
            target.GetArray(out float[] values);
            for (var i = 0; i < values.Length; i++)
                if (!float.IsFinite(values[i])) values[i] = 0f;
            target.SetArray(values);
        }
        else
        {
            target.GetArray(out double[] values);
            for (var i = 0; i < values.Length; i++)
                if (!double.IsFinite(values[i])) values[i] = 0d;
            target.SetArray(values);
        }
        return sanitized;
    }

    public static int? ReadOptionalInputBitDepth(NodeDefinition node, string nodeType)
    {
        var text = node.GetString("inputBitDepth", "auto").Trim();
        if (text.Length == 0 || text.Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;
        if (text.Equals("32f", StringComparison.OrdinalIgnoreCase) || text.Equals("32", StringComparison.OrdinalIgnoreCase)) return 32;
        if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var bits)
            && bits is 8 or 10 or 12 or 14 or 16)
            return bits;
        throw new InvalidOperationException($"{nodeType} inputBitDepth '{text}' is unsupported; use auto, 8, 10, 12, 14, 16 or 32f.");
    }

    public static string ReadOutputBitDepth(NodeDefinition node, string nodeType)
    {
        var text = node.GetString("outputBitDepth", "auto").Trim().ToLowerInvariant();
        if (text is "" or "auto" or "8" or "16" or "32f" or "32") return text.Length == 0 ? "auto" : text;
        throw new InvalidOperationException($"{nodeType} outputBitDepth '{text}' is unsupported; use auto, 8, 16 or 32f.");
    }

    public static int ResolveBitDepthBits(MatType depth, int? explicitBits = null)
    {
        if (depth == MatType.CV_8U) return 8;
        if (depth == MatType.CV_16U) return explicitBits is >= 8 and <= 16 ? explicitBits.Value : 16;
        if (depth == MatType.CV_32F) return 32;
        if (depth == MatType.CV_64F) return 64;
        return 8;
    }

    public static string ResolveInputColorSpace(NodeDefinition node, VisionImage source, Mat sourceMat)
    {
        var declared = node.GetString("inputColorSpace", "auto").Trim().ToLowerInvariant();
        if (declared is not ("" or "auto")) return declared;
        if (source.Metadata.TryGetValue("colorSpace", out var metaSpace) && !string.IsNullOrWhiteSpace(metaSpace))
            return metaSpace.Trim().ToLowerInvariant();
        return sourceMat.Channels() switch
        {
            1 => "gray",
            3 => "srgb",
            4 => "bgra",
            _ => "unknown"
        };
    }

    public static string ResolveOutputColorSpace(NodeDefinition node, Mat? outputMat, string fallback)
    {
        var declared = node.GetString("outputColorSpace", "auto").Trim().ToLowerInvariant();
        if (declared is not ("" or "auto")) return declared;
        if (outputMat is null || outputMat.Empty()) return fallback;
        return outputMat.Channels() switch
        {
            1 => "gray",
            3 => fallback is "hsv" or "lab" or "linear" ? fallback : "srgb",
            4 => "bgra",
            _ => fallback
        };
    }

    public static NodeExecutorResult Finish(
        PreprocessContext ctx,
        NodeExecutorResult raw,
        VisionImage? outputImage = null,
        VisionImage? validMaskImage = null,
        string? outputColorSpace = null,
        string? algorithmBackend = null,
        IReadOnlyList<string>? warnings = null)
    {
        var outMat = outputImage?.Mat;
        if (outputImage is not null && (outMat is null || outMat.Empty()))
            throw new InvalidOperationException($"{ctx.NodeType}.emptyOutput: node produced an empty output image.");

        // Propagate metadata & coordinate frame to output images (preserves calibration & provenance).
        if (outputImage is not null && !ReferenceEquals(outputImage, ctx.Source))
        {
            outputImage.InheritMetadataFrom(ctx.Source);
            outputImage.SetCoordinateFrame(ctx.OutputFrame);
        }
        if (validMaskImage is not null && !ReferenceEquals(validMaskImage, ctx.Source))
        {
            validMaskImage.InheritMetadataFrom(ctx.Source);
            validMaskImage.SetCoordinateFrame(ctx.OutputFrame);
        }

        var outputBitDepth = outMat is not null ? ResolveBitDepthBits(outMat.Depth()) : ctx.InputBitDepth;
        var resolvedOutColorSpace = outputColorSpace ?? ResolveOutputColorSpace(
            new NodeDefinition(ctx.NodeType, ctx.NodeType, null, null, null), outMat, ctx.InputColorSpace);
        var backend = algorithmBackend ?? ctx.AlgorithmBackend;
        var platform = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows" : "linux";

        PreprocessP1Diagnostics.QualitySnapshot? qualityAfter = null;
        if (ctx.ReportQualityDelta && outMat is not null)
        {
            Mat? afterMask = ctx.RoiMask is not null && ctx.RoiMask.Size() == outMat.Size() ? ctx.RoiMask : null;
            qualityAfter = PreprocessP1Diagnostics.MeasureQuality(outMat, afterMask, CancellationToken.None);
        }

        var outputs = new Dictionary<string, VisionValue>(raw.Outputs, StringComparer.OrdinalIgnoreCase);
        var summary = new Dictionary<string, object?>(raw.Summary, StringComparer.OrdinalIgnoreCase);

        if (validMaskImage is not null && !outputs.ContainsKey("validMask"))
            outputs["validMask"] = VisionValue.Image(validMaskImage);
        else if (validMaskImage is null && ctx.RoiMask is not null && !outputs.ContainsKey("validMask"))
        {
            var roiMaskImg = VisionImage.Own(ctx.RoiMask.Clone());
            roiMaskImg.InheritMetadataFrom(ctx.Source);
            roiMaskImg.SetCoordinateFrame(ctx.OutputFrame);
            outputs["validMask"] = VisionValue.Image(roiMaskImg);
        }

        var qualityBeforeJson = SerializeQuality(ctx.QualityBefore);
        var qualityAfterJson = SerializeQuality(qualityAfter);
        var qualityDeltaJson = SerializeQualityDelta(ctx.QualityBefore, qualityAfter);

        // Merge unified fields into diagnostics JSON
        var diagObj = ParseDiagnosticsObject(outputs, summary, ctx.NodeType);
        diagObj["inputBitDepth"] = ctx.InputBitDepth;
        diagObj["outputBitDepth"] = outputBitDepth;
        diagObj["inputColorSpace"] = ctx.InputColorSpace;
        diagObj["outputColorSpace"] = resolvedOutColorSpace;
        diagObj["inputFrame"] = ctx.InputFrame;
        diagObj["outputFrame"] = ctx.OutputFrame;
        diagObj["roiApplied"] = ctx.Roi is not null;
        diagObj["roiPixelCount"] = ctx.RoiPixelCount;
        diagObj["roiBounds"] = $"{ctx.RoiBounds.X},{ctx.RoiBounds.Y},{ctx.RoiBounds.Width},{ctx.RoiBounds.Height}";
        diagObj["hasValidMask"] = validMaskImage is not null || outputs.ContainsKey("validMask");
        diagObj["pixelBudget"] = ctx.PixelBudget;
        diagObj["nonFinitePixelCount"] = ctx.NonFinitePixelCount;
        diagObj["algorithmBackend"] = backend;
        diagObj["platform"] = platform;
        diagObj["metadataKeyCount"] = outputImage?.Metadata.Count ?? ctx.Source.Metadata.Count;
        if (ctx.QualityBefore is { } qb)
            diagObj["qualityBefore"] = JsonNode.Parse(qualityBeforeJson!);
        if (qualityAfter is { } qa)
            diagObj["qualityAfter"] = JsonNode.Parse(qualityAfterJson!);
        if (qualityDeltaJson is not null)
            diagObj["qualityDelta"] = JsonNode.Parse(qualityDeltaJson);
        if (warnings is { Count: > 0 })
        {
            var arr = new JsonArray();
            foreach (var w in warnings) arr.Add(w);
            diagObj["warnings"] = arr;
        }

        var unifiedJson = diagObj.ToJsonString();

        // Populate declared catalog ports if present on the node's catalog entry
        if (BuiltInNodeCatalog.Items.FirstOrDefault(i => i.Type.Equals(ctx.NodeType, StringComparison.OrdinalIgnoreCase)) is { } catalog)
        {
            var declared = catalog.Outputs.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            void SetIfDeclared(string name, VisionValue val)
            {
                if (declared.Contains(name) && !outputs.ContainsKey(name))
                    outputs[name] = val;
            }
            SetIfDeclared("inputBitDepth", VisionValue.Integer(ctx.InputBitDepth));
            SetIfDeclared("outputBitDepth", VisionValue.Integer(outputBitDepth));
            SetIfDeclared("inputColorSpace", VisionValue.String(ctx.InputColorSpace));
            SetIfDeclared("outputColorSpace", VisionValue.String(resolvedOutColorSpace));
            SetIfDeclared("inputFrame", VisionValue.String(ctx.InputFrame));
            SetIfDeclared("outputFrame", VisionValue.String(ctx.OutputFrame));
            SetIfDeclared("algorithmBackend", VisionValue.String(backend));
            SetIfDeclared("diagnostics", VisionValue.String(unifiedJson));
            SetIfDeclared("diagnosticsJson", VisionValue.String(unifiedJson));
            if (qualityBeforeJson is not null) SetIfDeclared("qualityBefore", VisionValue.String(qualityBeforeJson));
            if (qualityAfterJson is not null) SetIfDeclared("qualityAfter", VisionValue.String(qualityAfterJson));
            if (qualityDeltaJson is not null) SetIfDeclared("qualityDelta", VisionValue.String(qualityDeltaJson));
        }
        else if (outputs.ContainsKey("diagnostics"))
        {
            outputs["diagnostics"] = VisionValue.String(unifiedJson);
        }

        // Always update existing diagnostics/diagnosticsJson if already present
        if (outputs.ContainsKey("diagnostics")) outputs["diagnostics"] = VisionValue.String(unifiedJson);
        if (outputs.ContainsKey("diagnosticsJson")) outputs["diagnosticsJson"] = VisionValue.String(unifiedJson);

        summary["inputBitDepth"] = summary.TryGetValue("inputBitDepth", out var existingInBits) && existingInBits is not null
            ? existingInBits : ctx.InputBitDepth;
        summary["outputBitDepth"] = outputBitDepth;
        summary["inputColorSpace"] = ctx.InputColorSpace;
        summary["outputColorSpace"] = resolvedOutColorSpace;
        summary["inputFrame"] = ctx.InputFrame;
        summary["outputFrame"] = ctx.OutputFrame;
        summary["pixelBudget"] = ctx.PixelBudget;
        summary["algorithmBackend"] = backend;
        summary["diagnostics"] = unifiedJson;
        summary["diagnosticsJson"] = unifiedJson;
        if (qualityBeforeJson is not null) summary["qualityBefore"] = qualityBeforeJson;
        if (qualityAfterJson is not null) summary["qualityAfter"] = qualityAfterJson;
        if (qualityDeltaJson is not null) summary["qualityDelta"] = qualityDeltaJson;

        return raw with { Outputs = outputs, Summary = summary };
    }

    private static JsonObject ParseDiagnosticsObject(
        IReadOnlyDictionary<string, VisionValue> outputs,
        IReadOnlyDictionary<string, object?> summary,
        string nodeType)
    {
        string? rawJson = null;
        if (outputs.TryGetValue("diagnosticsJson", out var dj) && dj.Value is string s1 && !string.IsNullOrWhiteSpace(s1))
            rawJson = s1;
        else if (outputs.TryGetValue("diagnostics", out var d) && d.Value is string s2 && !string.IsNullOrWhiteSpace(s2))
            rawJson = s2;
        else if (summary.TryGetValue("diagnostics", out var sd) && sd is string s3 && !string.IsNullOrWhiteSpace(s3))
            rawJson = s3;

        if (rawJson is not null)
        {
            try
            {
                if (JsonNode.Parse(rawJson) is JsonObject obj) return obj;
            }
            catch (JsonException)
            {
                // 诊断对象不是合法 JSON 时退回最小诊断结构，不阻断主流程。
            }
        }
        return new JsonObject { ["node"] = nodeType, ["valid"] = true };
    }

    private static string? SerializeQuality(PreprocessP1Diagnostics.QualitySnapshot? snapshot)
    {
        if (snapshot is not { } s) return null;
        return JsonSerializer.Serialize(new
        {
            brightness = Math.Round(s.Brightness, 4),
            contrast = Math.Round(s.Contrast, 4),
            sharpness = Math.Round(s.Sharpness, 4),
            noiseSigma = Math.Round(s.NoiseSigma, 4),
            saturationRatio = Math.Round(s.SaturationRatio, 6)
        });
    }

    private static string? SerializeQualityDelta(
        PreprocessP1Diagnostics.QualitySnapshot? before,
        PreprocessP1Diagnostics.QualitySnapshot? after)
    {
        if (before is not { } b || after is not { } a) return null;
        return JsonSerializer.Serialize(new
        {
            brightnessDelta = Math.Round(a.Brightness - b.Brightness, 4),
            contrastDelta = Math.Round(a.Contrast - b.Contrast, 4),
            sharpnessDelta = Math.Round(a.Sharpness - b.Sharpness, 4),
            noiseSigmaDelta = Math.Round(a.NoiseSigma - b.NoiseSigma, 4),
            saturationDelta = Math.Round(a.SaturationRatio - b.SaturationRatio, 6)
        });
    }
}
