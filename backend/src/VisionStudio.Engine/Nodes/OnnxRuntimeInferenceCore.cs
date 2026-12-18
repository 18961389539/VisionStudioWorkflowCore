using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed class OnnxModelSession : IDisposable
{
    public IOnnxSessionHandle Handle { get; }
    public OnnxPreparedTensor? Input { get; set; }
    public string ExecutionProvider => Handle.ExecutionProvider;
    public string? ProviderFallbackReason => Handle.ProviderFallbackReason;
    public string ModelPath => Handle.ModelPath;
    public string ModelSha256 => Handle.ModelSha256;
    public long ModelSizeBytes => Handle.ModelSizeBytes;
    public DateTime ModelLastWriteUtc => Handle.ModelLastWriteUtc;
    public IReadOnlyDictionary<string, OnnxTensorMetadata> InputMetadata => Handle.InputMetadata;
    public IReadOnlyDictionary<string, OnnxTensorMetadata> OutputMetadata => Handle.OutputMetadata;
    public OnnxModelMetadataInfo ModelMetadata => Handle.ModelMetadata;

    public OnnxModelSession(string path, string executionProvider = "cpu")
    {
        var backend = AlgorithmPackageRegistry.Default.RequireBackend<IOnnxInferenceBackend>(AlgorithmPackageIds.Onnx);
        Handle = backend.LoadSession(path, executionProvider);
    }

    public void Dispose() { Input = null; Handle.Dispose(); }
}
internal sealed record OnnxPreparedInput(OnnxPreparedTensor Tensor) : IDisposable { public void Dispose() { } }
internal sealed record OnnxOutputTensor(float[] Values, int[] Dimensions, string Name) : IDisposable { public void Dispose() { } }

/// <summary>ONNX Runtime inference. Image normalization preserves BGR/RGB, means and NCHW node contracts.</summary>
internal static class OnnxInferenceHelpers
{
    public static string[] ResolveLabels(NodeDefinition node)
    {
        var explicitText = node.GetString("labels", string.Empty).Trim();
        if (explicitText.Length > 0)
            return explicitText.Split(',', StringSplitOptions.TrimEntries);
        var packagePath = node.GetString("packagePath", string.Empty).Trim();
        if (packagePath.Length == 0) return [];
        var labelsCsv = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ResolveRuntimePaths(packagePath).LabelsCsv;
        return string.IsNullOrWhiteSpace(labelsCsv) ? [] : labelsCsv.Split(',', StringSplitOptions.TrimEntries);
    }

    public static OnnxModelSession LoadNet(NodeDefinition node, string executionProvider = "cpu")
    {
        var packagePath = node.GetString("packagePath", string.Empty).Trim();
        if (packagePath.Length > 0)
        {
            var resolvedPackage = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ResolveRuntimePaths(packagePath);
            if (resolvedPackage.ModelPath is null)
                throw new InvalidOperationException($"Node '{node.Type}' packagePath must point to an ONNX external-train package (classification/anomaly/segmentation/instance/pose/obb).");
            return LoadNetFromPath(resolvedPackage.ModelPath, executionProvider);
        }
        var path = node.GetString("modelPath", string.Empty).Trim();
        if (path.Length == 0) throw new InvalidOperationException($"Node '{node.Type}' requires modelPath to an ONNX model file (or packagePath to an external-train package).");
        return LoadNetFromPath(path, executionProvider);
    }

    public static OnnxModelSession LoadNetFromPath(string path, string executionProvider = "cpu")
    {
        var resolved = Path.GetFullPath(path);
        if (!File.Exists(resolved))
            throw DetectionReasons.Error(DetectionReasons.ModelNotFound, $"ONNX model '{resolved}' does not exist.");
        try { return new OnnxModelSession(resolved, executionProvider); }
        catch (InvalidOperationException ex) when (
            ex.Message.StartsWith("[execution-provider-unavailable]", StringComparison.Ordinal) ||
            ex.Message.StartsWith("[algorithm-", StringComparison.Ordinal)) { throw; }
        catch (Exception ex) { throw DetectionReasons.Error(DetectionReasons.ModelLoadFailed, $"Could not load ONNX model '{resolved}': {ex.Message}"); }
    }

    public static (OnnxPreparedInput Blob, string OutputName, int Width, int Height) PrepareInput(
        OnnxModelSession net, Mat source, NodeDefinition node, (int Width, int Height)? inputSize = null,
        bool? letterbox = null, bool? swapRB = null, string inputLayout = "nchw", double? padValue = null)
    {
        var layout = string.IsNullOrWhiteSpace(inputLayout) ? "nchw" : inputLayout.Trim().ToLowerInvariant();
        if (layout is not ("nchw" or "nhwc"))
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout, $"ONNX inputLayout must be nchw or nhwc; received '{inputLayout}'.");
        var (width, height) = ResolveInputSize(node, inputSize);
        var channelsLast = layout == "nhwc";
        var values = new float[checked(3 * width * height)];
        NormalizeInto(values, 0, source, width, height, node, letterbox, swapRB, channelsLast, padValue);
        var (inputName, _) = RequireSingleInput(net);
        var tensor = new OnnxPreparedTensor(values, channelsLast ? [1, height, width, 3] : [1, 3, height, width], inputName);
        net.Input = tensor;
        return (new(tensor), node.GetString("outputName", string.Empty).Trim(), width, height);
    }

    /// <summary>True when one run can process <paramref name="count"/> views (dynamic or matching batch dimension).</summary>
    public static bool SupportsBatch(OnnxModelSession net, int count)
    {
        if (count < 2) return false;
        var metadata = net.InputMetadata;
        if (metadata.Count != 1) return false;
        var dimensions = metadata.Single().Value.Dimensions;
        return dimensions.Length == 4 && (dimensions[0] <= 0 || dimensions[0] == count);
    }

    /// <summary>
    /// Packs several views into one [N,3,H,W] tensor so test-time augmentation costs one session
    /// run instead of N. Callers must check <see cref="SupportsBatch"/> first; a model with a
    /// fixed batch dimension of one cannot be fed here.
    /// </summary>
    public static OnnxPreparedInput PrepareBatchInput(OnnxModelSession net, IReadOnlyList<Mat> sources, NodeDefinition node)
    {
        if (sources.Count == 0) throw new InvalidOperationException("ONNX batch inference requires at least one image.");
        var (width, height) = ResolveInputSize(node);
        var viewLength = checked(3 * checked(width * height));
        var values = new float[checked(sources.Count * viewLength)];
        for (var index = 0; index < sources.Count; index++)
            NormalizeInto(values, index * viewLength, sources[index], width, height, node);
        var (inputName, _) = RequireSingleInput(net);
        var tensor = new OnnxPreparedTensor(values, [sources.Count, 3, height, width], inputName);
        net.Input = tensor;
        return new(tensor);
    }

    private static (int Width, int Height) ResolveInputSize(NodeDefinition node, (int Width, int Height)? inputSize = null)
    {
        var (width, height) = inputSize ?? (node.GetInt("inputWidth", 224), node.GetInt("inputHeight", 224));
        if (width is < 1 or > 4096 || height is < 1 or > 4096) throw new InvalidOperationException("ONNX inputWidth and inputHeight must be between 1 and 4096.");
        return (width, height);
    }

    /// <summary>
    /// Build the source→spatial-output mapping for a letterboxed run. A mask or anomaly map
    /// may be a uniform downsample (stride) of the model input; a non-uniform stride cannot
    /// preserve the letterbox padding, so it is rejected instead of cropping an arbitrary region.
    /// </summary>
    public static LetterboxMapping ResolveLetterboxMapMapping(
        int sourceWidth, int sourceHeight, int mapWidth, int mapHeight, int inputWidth, int inputHeight)
    {
        if (sourceWidth < 1 || sourceHeight < 1 || mapWidth < 1 || mapHeight < 1 || inputWidth < 1 || inputHeight < 1)
            throw new InvalidOperationException("Letterbox map mapping sizes must be positive.");
        var strideX = (double)inputWidth / mapWidth;
        var strideY = (double)inputHeight / mapHeight;
        var tolerance = 1e-6 * Math.Max(1d, Math.Max(strideX, strideY));
        if (Math.Abs(strideX - strideY) > tolerance)
            throw new InvalidOperationException(
                $"Spatial output {mapWidth}x{mapHeight} is not a uniform downsample of the {inputWidth}x{inputHeight} letterbox input " +
                $"(strideX={strideX:0.###}, strideY={strideY:0.###}); letterbox padding cannot be mapped. " +
                "Export a square-stride output or disable letterbox.");
        return new LetterboxMapping(sourceWidth, sourceHeight, mapWidth, mapHeight, letterbox: true);
    }

    public static KeyValuePair<string, OnnxTensorMetadata> RequireSingleInput(OnnxModelSession net)
    {
        var inputs = net.InputMetadata;
        if (inputs.Count != 1) throw new InvalidOperationException("Image inference requires a model with exactly one input tensor.");
        return inputs.Single();
    }

    internal static void NormalizeInto(float[] values, int offset, Mat source, int width, int height, NodeDefinition node,
        bool? letterbox = null, bool? swapRB = null, bool channelsLast = false, double? padValue = null)
    {
        if (source.Empty()) throw DetectionReasons.Error(DetectionReasons.InvalidImage, "ONNX inference requires a non-empty image.");
        if (source.Depth() != MatType.CV_8U) throw DetectionReasons.Error(DetectionReasons.InvalidImage, "ONNX preprocessing requires byte pixels.");
        var scale = node.GetDouble("scale", 1d / 255);
        var means = new[] { node.GetDouble("meanB", 0), node.GetDouble("meanG", 0), node.GetDouble("meanR", 0) };
        var pad = padValue ?? node.GetDouble("padValue", 114);
        if (!double.IsFinite(scale) || means.Any(x => !double.IsFinite(x))) throw new InvalidOperationException("ONNX normalization scale and mean values must be finite.");
        if (!double.IsFinite(pad) || pad < 0 || pad > 255)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "ONNX padValue must be a finite number within [0,255].");
        using var bgr = new Mat();
        if (source.Channels() == 3) source.CopyTo(bgr);
        else JLVisionOperators.CvtColor(source, bgr, source.Channels() switch
        {
            1 => ColorConversionCodes.GRAY2BGR,
            4 => ColorConversionCodes.BGRA2BGR,
            _ => throw DetectionReasons.Error(DetectionReasons.InvalidImage, "ONNX inference supports 1, 3, or 4 channel images.")
        });
        using var resized = new Mat();
        var useLetterbox = letterbox ?? node.GetBool("letterbox", false);
        if (node.GetBool("crop", false))
        {
            if (useLetterbox)
                throw new InvalidOperationException("ONNX preprocessing cannot enable crop and letterbox together.");
            var factor = Math.Max((double)width / bgr.Width, (double)height / bgr.Height);
            using var scaled = new Mat();
            JLVisionOperators.Resize(bgr, scaled, new Size(Math.Max(width, (int)Math.Round(bgr.Width * factor)), Math.Max(height, (int)Math.Round(bgr.Height * factor))));
            using var cropped = new Mat(scaled, new Rect((scaled.Width - width) / 2, (scaled.Height - height) / 2, width, height));
            cropped.CopyTo(resized);
        }
        else if (useLetterbox)
        {
            // Ultralytics-style letterbox: preserve aspect, pad with the configured fill value (default 114 gray), centered.
            var factor = Math.Min((double)width / bgr.Width, (double)height / bgr.Height);
            var newW = Math.Max(1, (int)Math.Round(bgr.Width * factor));
            var newH = Math.Max(1, (int)Math.Round(bgr.Height * factor));
            using var scaled = new Mat();
            JLVisionOperators.Resize(bgr, scaled, new Size(newW, newH));
            resized.Create(height, width, MatType.CV_8UC3);
            resized.SetTo(new Scalar(pad, pad, pad));
            var padX = (width - newW) / 2;
            var padY = (height - newH) / 2;
            using var roi = new Mat(resized, new Rect(padX, padY, newW, newH));
            scaled.CopyTo(roi);
        }
        else JLVisionOperators.Resize(bgr, resized, new Size(width, height));
        var pixels = checked(width * height);
        var swap = swapRB ?? node.GetBool("swapRB", false);
        // Split once and normalize each plane natively; per-pixel At<Vec3b> costs one managed/native
        // transition per pixel (~1.2M at 640x640) for the same arithmetic.
        Cv2.Split(resized, out var planes);
        try
        {
            for (var channel = 0; channel < 3; channel++)
            {
                var plane = planes[swap ? 2 - channel : channel];
                using var normalized = new Mat();
                plane.ConvertTo(normalized, MatType.CV_32FC1, scale, -means[channel] * scale);
                normalized.GetArray(out float[] channelValues);
                for (var index = 0; index < pixels; index++)
                {
                    var value = channelValues[index];
                    if (!float.IsFinite(value)) throw new InvalidOperationException("ONNX normalized input contains a non-finite value.");
                    values[channelsLast ? offset + index * 3 + channel : offset + channel * pixels + index] = value;
                }
            }
        }
        finally
        {
            foreach (var plane in planes) plane.Dispose();
        }
    }

    public static OnnxOutputTensor Forward(OnnxModelSession net, string outputName, string modelPath, CancellationToken cancellationToken = default)
    {
        var outputs = ForwardOutputs(net, string.IsNullOrEmpty(outputName) ? null : [outputName], modelPath, cancellationToken);
        return outputs[0];
    }

    /// <summary>
    /// Run the session and return one or more outputs. When <paramref name="outputNames"/> is null or empty,
    /// every graph output is returned in model order (needed for YOLO-Seg dual heads).
    /// </summary>
    public static OnnxOutputTensor[] ForwardOutputs(OnnxModelSession net, IReadOnlyList<string>? outputNames, string modelPath, CancellationToken cancellationToken = default)
    {
        if (net.Input is null) throw new InvalidOperationException("ONNX image input has not been prepared.");
        var backend = AlgorithmPackageRegistry.Default.RequireBackend<IOnnxInferenceBackend>(AlgorithmPackageIds.Onnx);
        var raw = backend.RunInference(net.Handle, net.Input, outputNames, modelPath, cancellationToken);
        return raw.Select(x => new OnnxOutputTensor(x.Values, x.Dimensions, x.Name)).ToArray();
    }
    public static float[] ReadFloatTensor(OnnxOutputTensor tensor, string contract)
    {
        if (tensor.Values.Length == 0) throw new InvalidOperationException($"ONNX output for {contract} is empty.");
        if (tensor.Values.Any(x => !float.IsFinite(x))) throw new InvalidOperationException($"ONNX output for {contract} contains a non-finite value.");
        return tensor.Values;
    }
    public static int[] Shape(OnnxOutputTensor tensor) => tensor.Dimensions;
    public static string ResolvePath(NodeDefinition node)
    {
        var packagePath = node.GetString("packagePath", string.Empty).Trim();
        if (packagePath.Length > 0)
        {
            var resolved = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ResolveRuntimePaths(packagePath);
            if (resolved.ModelPath is not null) return resolved.ModelPath;
        }
        var path = node.GetString("modelPath", string.Empty).Trim();
        return path.Length > 0 ? Path.GetFullPath(path) : "(missing modelPath)";
    }
}
