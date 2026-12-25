using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed record OnnxModelIdentity(
    string? ModelPackageId,
    string ModelVersion,
    string ModelSha256,
    string ModelPath);

internal sealed record OnnxPreprocessConfig(
    double Scale,
    double MeanB,
    double MeanG,
    double MeanR,
    double StdB,
    double StdG,
    double StdR,
    bool SwapRB,
    bool Letterbox,
    bool Crop,
    double PadValue,
    string InputLayout);

internal sealed record OnnxInferenceTiming(
    double PreprocessMs,
    double InferenceMs,
    double PostprocessMs,
    double TotalMs);

internal sealed record OnnxParityCheckResult(
    bool WithinTolerance,
    double MaxAbsDiff,
    double MeanAbsDiff,
    double RmsDiff,
    double MaxAbsDiffTolerance,
    double MeanAbsDiffTolerance,
    int ElementCount,
    string? FailureReason);

internal sealed record OnnxShadowComparison(
    bool Enabled,
    bool Success,
    string? Error,
    string? ShadowModelPath,
    string? ShadowModelVersion,
    string? ShadowModelSha256,
    string? ShadowPackageId,
    string? ShadowExecutionProvider,
    double ShadowLatencyMs,
    double LatencyDiffMs,
    double? PrimaryConfidence,
    double? ShadowConfidence,
    double? ConfidenceDiff,
    double? OutputMaxAbsDiff,
    double? OutputMeanAbsDiff,
    bool? OutputWithinTolerance,
    bool PrimaryMatch,
    [property: System.Text.Json.Serialization.JsonIgnore] float[]? ShadowRawValues = null);

internal sealed class OnnxConfidenceCalibrator
{
    public string Mode { get; }
    public double Temperature { get; }
    public IReadOnlyList<(double Raw, double Calibrated)> PiecewisePoints { get; }

    private OnnxConfidenceCalibrator(string mode, double temperature, IReadOnlyList<(double Raw, double Calibrated)> piecewisePoints)
    {
        Mode = mode;
        Temperature = temperature;
        PiecewisePoints = piecewisePoints;
    }

    public static OnnxConfidenceCalibrator Identity { get; } = new("none", 1.0, []);

    public static OnnxConfidenceCalibrator FromNode(NodeDefinition node)
    {
        var mode = node.GetString("calibrationMode", "auto").Trim().ToLowerInvariant();
        if (mode is not ("auto" or "none" or "temperature" or "piecewise"))
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                $"ONNX calibrationMode must be auto, none, temperature, or piecewise; received '{mode}'.");

        var temperature = node.GetDouble("confidenceTemperature", 1.0);
        if (!double.IsFinite(temperature) || temperature is < 0.05 or > 20)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                "ONNX confidenceTemperature must be a finite number within [0.05,20].");

        var pointsText = node.GetString("confidenceCalibrationPoints", string.Empty).Trim();
        if (pointsText.Length == 0)
            pointsText = node.GetString("calibrationPoints", string.Empty).Trim();

        var points = pointsText.Length > 0 ? ParsePiecewisePoints(pointsText) : [];

        if (mode == "piecewise" && points.Count < 2)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                "ONNX calibrationMode=piecewise requires at least 2 [raw, calibrated] points in confidenceCalibrationPoints.");

        var effectiveMode = mode switch
        {
            "none" => "none",
            "temperature" => Math.Abs(temperature - 1.0) < 1e-9 ? "none" : "temperature",
            "piecewise" => "piecewise",
            _ => points.Count >= 2 ? "piecewise" : (Math.Abs(temperature - 1.0) >= 1e-9 ? "temperature" : "none")
        };

        return new OnnxConfidenceCalibrator(effectiveMode, temperature, points);
    }

    public double Calibrate(double rawScore)
    {
        if (!double.IsFinite(rawScore)) return 0;
        if (Mode == "none") return rawScore;
        if (Mode == "temperature")
        {
            var p = Math.Clamp(rawScore, 1e-6, 1 - 1e-6);
            var logit = Math.Log(p / (1 - p)) / Temperature;
            return 1.0 / (1.0 + Math.Exp(-logit));
        }
        if (Mode == "piecewise" && PiecewisePoints.Count >= 2)
        {
            var x = Math.Clamp(rawScore, 0.0, 1.0);
            if (x <= PiecewisePoints[0].Raw) return PiecewisePoints[0].Calibrated;
            if (x >= PiecewisePoints[^1].Raw) return PiecewisePoints[^1].Calibrated;
            for (var i = 0; i < PiecewisePoints.Count - 1; i++)
            {
                var p0 = PiecewisePoints[i];
                var p1 = PiecewisePoints[i + 1];
                if (x <= p1.Raw)
                {
                    var span = p1.Raw - p0.Raw;
                    if (span <= 1e-12) return p1.Calibrated;
                    var t = (x - p0.Raw) / span;
                    return Math.Clamp(p0.Calibrated + t * (p1.Calibrated - p0.Calibrated), 0.0, 1.0);
                }
            }
            return PiecewisePoints[^1].Calibrated;
        }
        return rawScore;
    }

    private static List<(double Raw, double Calibrated)> ParsePiecewisePoints(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                $"ONNX confidenceCalibrationPoints is not valid JSON: {ex.Message}");
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                    "ONNX confidenceCalibrationPoints must be a JSON array of [raw, calibrated] pairs.");
            var points = new List<(double Raw, double Calibrated)>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                double raw, calibrated;
                if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 2)
                {
                    raw = item[0].GetDouble();
                    calibrated = item[1].GetDouble();
                }
                else if (item.ValueKind == JsonValueKind.Object &&
                         item.TryGetProperty("raw", out var rEl) &&
                         item.TryGetProperty("calibrated", out var cEl))
                {
                    raw = rEl.GetDouble();
                    calibrated = cEl.GetDouble();
                }
                else
                {
                    throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                        "Each entry in confidenceCalibrationPoints must be [raw, calibrated] or {\"raw\":...,\"calibrated\":...}.");
                }
                if (!double.IsFinite(raw) || raw is < 0 or > 1 || !double.IsFinite(calibrated) || calibrated is < 0 or > 1)
                    throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                        "All confidenceCalibrationPoints coordinates must be finite values within [0,1].");
                points.Add((raw, calibrated));
            }
            points.Sort((a, b) => a.Raw.CompareTo(b.Raw));
            return points;
        }
    }
}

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
    internal const string ModelChecksumMismatch = "model-checksum-mismatch";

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

    public static OnnxModelIdentity ResolveModelIdentity(NodeDefinition node, OnnxModelSession net)
    {
        var explicitPackageId = node.GetString("modelPackageId", string.Empty).Trim();
        string? packageId = explicitPackageId.Length > 0 ? explicitPackageId : null;
        if (packageId is null)
        {
            var packagePath = node.GetString("packagePath", string.Empty).Trim();
            if (packagePath.Length > 0)
            {
                var fullPkg = Path.GetFullPath(packagePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var dirName = Path.GetFileName(fullPkg);
                if (!string.IsNullOrWhiteSpace(dirName)) packageId = dirName;
            }
        }

        var version = node.GetString("modelVersion", string.Empty).Trim();
        if (version.Length == 0 && net.ModelMetadata.CustomMetadataMap is { } custom)
        {
            if (custom.TryGetValue("model_version", out var v1) && !string.IsNullOrWhiteSpace(v1)) version = v1.Trim();
            else if (custom.TryGetValue("modelVersion", out var v2) && !string.IsNullOrWhiteSpace(v2)) version = v2.Trim();
            else if (custom.TryGetValue("version", out var v3) && !string.IsNullOrWhiteSpace(v3)) version = v3.Trim();
        }
        if (version.Length == 0 && net.ModelMetadata.Version > 0)
            version = net.ModelMetadata.Version.ToString();
        if (version.Length == 0)
            version = net.ModelSha256.Length >= 12 ? net.ModelSha256[..12] : net.ModelSha256;

        return new OnnxModelIdentity(packageId, version, net.ModelSha256, net.ModelPath);
    }

    public static OnnxModelSession LoadNet(NodeDefinition node, string? executionProvider = null)
    {
        var requestedProvider = string.IsNullOrWhiteSpace(executionProvider)
            ? node.GetString("executionProvider", "cpu").Trim().ToLowerInvariant()
            : executionProvider.Trim().ToLowerInvariant();
        var fallbackToCpu = node.GetBool("fallbackToCpu", requestedProvider == "auto");
        var effectiveProvider = fallbackToCpu && requestedProvider is "cuda" or "dml"
            ? $"{requestedProvider}+cpu"
            : requestedProvider;

        var expectedSha256 = node.GetString("expectedSha256", string.Empty).Trim();
        if (expectedSha256.Length == 0)
            expectedSha256 = node.GetString("modelSha256", string.Empty).Trim();

        var packagePath = node.GetString("packagePath", string.Empty).Trim();
        if (packagePath.Length > 0)
        {
            var resolvedPackage = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ResolveRuntimePaths(packagePath);
            if (resolvedPackage.ModelPath is null)
                throw new InvalidOperationException($"Node '{node.Type}' packagePath must point to an ONNX external-train package (classification/anomaly/segmentation/instance/pose/obb).");
            var manifest = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ReadManifest(packagePath);
            var modelKey = manifest.ModelFile ?? "model.onnx";
            string? manifestSha = null;
            if (manifest.FileSha256 is not null && manifest.FileSha256.TryGetValue(modelKey, out var pkgSha) && !string.IsNullOrWhiteSpace(pkgSha))
                manifestSha = pkgSha.Trim();

            var session = LoadNetFromPath(resolvedPackage.ModelPath, effectiveProvider, expectedSha256.Length > 0 ? expectedSha256 : manifestSha);
            if (expectedSha256.Length > 0 && manifestSha is not null &&
                !string.Equals(session.ModelSha256, manifestSha, StringComparison.OrdinalIgnoreCase))
            {
                var actual = session.ModelSha256;
                session.Dispose();
                throw DetectionReasons.Error(ModelChecksumMismatch,
                    $"ONNX model '{resolvedPackage.ModelPath}' SHA256 mismatch against package manifest: expected '{manifestSha}', actual '{actual}'. The model file may have been replaced or tampered.");
            }
            return session;
        }
        var path = node.GetString("modelPath", string.Empty).Trim();
        if (path.Length == 0) throw new InvalidOperationException($"Node '{node.Type}' requires modelPath to an ONNX model file (or packagePath to an external-train package).");
        return LoadNetFromPath(path, effectiveProvider, expectedSha256.Length > 0 ? expectedSha256 : null);
    }

    public static OnnxModelSession LoadNetFromPath(string path, string executionProvider = "cpu", string? expectedSha256 = null)
    {
        var resolved = Path.GetFullPath(path);
        if (!File.Exists(resolved))
            throw DetectionReasons.Error(DetectionReasons.ModelNotFound, $"ONNX model '{resolved}' does not exist.");
        OnnxModelSession session;
        try { session = new OnnxModelSession(resolved, executionProvider); }
        catch (InvalidOperationException ex) when (
            ex.Message.StartsWith("[execution-provider-unavailable]", StringComparison.Ordinal) ||
            ex.Message.StartsWith("[algorithm-", StringComparison.Ordinal)) { throw; }
        catch (Exception ex) { throw DetectionReasons.Error(DetectionReasons.ModelLoadFailed, $"Could not load ONNX model '{resolved}': {ex.Message}"); }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var expected = expectedSha256.Trim();
            if (!string.Equals(session.ModelSha256, expected, StringComparison.OrdinalIgnoreCase))
            {
                var actual = session.ModelSha256;
                session.Dispose();
                throw DetectionReasons.Error(ModelChecksumMismatch,
                    $"ONNX model '{resolved}' SHA256 mismatch: expected '{expected}', actual '{actual}'. The model file may have been replaced or tampered.");
            }
        }
        return session;
    }

    public static void VerifySessionFileIntegrity(OnnxModelSession net, string? expectedSha256 = null)
    {
        var fullPath = Path.GetFullPath(net.ModelPath);
        if (!File.Exists(fullPath))
            throw DetectionReasons.Error(DetectionReasons.ModelNotFound, $"ONNX model '{fullPath}' no longer exists on disk.");
        string diskSha256;
        using (var stream = File.OpenRead(fullPath))
            diskSha256 = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(diskSha256, net.ModelSha256, StringComparison.OrdinalIgnoreCase))
            throw DetectionReasons.Error(ModelChecksumMismatch,
                $"ONNX model '{fullPath}' changed on disk since session load: expected '{net.ModelSha256}', actual '{diskSha256}'.");
        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
            !string.Equals(diskSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw DetectionReasons.Error(ModelChecksumMismatch,
                $"ONNX model '{fullPath}' SHA256 mismatch: expected '{expectedSha256.Trim()}', actual '{diskSha256}'.");
    }

    public static void ValidateModelInput(
        OnnxModelSession net,
        int inputWidth,
        int inputHeight,
        string inputLayout = "nchw",
        int expectedChannels = 3,
        bool allowDynamicBatch = false)
    {
        var layout = string.IsNullOrWhiteSpace(inputLayout) ? "nchw" : inputLayout.Trim().ToLowerInvariant();
        if (layout is not ("nchw" or "nhwc"))
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout, $"ONNX inputLayout must be nchw or nhwc; received '{inputLayout}'.");

        var (inputName, inputMetadata) = RequireSingleInput(net);
        if (!inputMetadata.IsTensor || inputMetadata.ElementType != typeof(float))
            throw DetectionReasons.Error(DetectionReasons.InputShapeMismatch,
                $"ONNX input '{inputName}' must be a float32 4-D image tensor; received element type '{inputMetadata.ElementType?.Name ?? "unknown"}' (IsTensor={inputMetadata.IsTensor}).");

        var dims = inputMetadata.Dimensions;
        if (dims.Length != 4)
            throw DetectionReasons.Error(DetectionReasons.InputShapeMismatch,
                $"ONNX input '{inputName}' must be a 4-D image tensor ({layout.ToUpperInvariant()}); received [{string.Join(',', dims)}].");

        var channels = layout == "nhwc" ? dims[3] : dims[1];
        var height = layout == "nhwc" ? dims[1] : dims[2];
        var width = layout == "nhwc" ? dims[2] : dims[3];

        if (!allowDynamicBatch && dims[0] > 1)
            throw DetectionReasons.Error(DetectionReasons.InputShapeMismatch,
                $"ONNX input '{inputName}' has fixed batch dimension {dims[0]}; single-image inference requires batch 1 or a dynamic batch dimension.");
        if (channels > 0 && channels != expectedChannels)
            throw DetectionReasons.Error(DetectionReasons.InputShapeMismatch,
                $"ONNX input '{inputName}' expects {channels} channels under inputLayout={layout} ([{string.Join(',', dims)}]); the node feeds {expectedChannels}-channel images.");
        if (width > 0 && width != inputWidth)
            throw DetectionReasons.Error(DetectionReasons.InputShapeMismatch,
                $"ONNX input '{inputName}' expects input width {width} under inputLayout={layout} ([{string.Join(',', dims)}]), but inputWidth is configured as {inputWidth}.");
        if (height > 0 && height != inputHeight)
            throw DetectionReasons.Error(DetectionReasons.InputShapeMismatch,
                $"ONNX input '{inputName}' expects input height {height} under inputLayout={layout} ([{string.Join(',', dims)}]), but inputHeight is configured as {inputHeight}.");
    }

    public static (OnnxPreparedInput Blob, string OutputName, int Width, int Height) PrepareInput(
        OnnxModelSession net, Mat source, NodeDefinition node, (int Width, int Height)? inputSize = null,
        bool? letterbox = null, bool? swapRB = null, string? inputLayout = null, double? padValue = null)
    {
        var effectiveLayout = string.IsNullOrWhiteSpace(inputLayout) ? node.GetString("inputLayout", "nchw") : inputLayout;
        var layout = string.IsNullOrWhiteSpace(effectiveLayout) ? "nchw" : effectiveLayout.Trim().ToLowerInvariant();
        if (layout is not ("nchw" or "nhwc"))
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout, $"ONNX inputLayout must be nchw or nhwc; received '{effectiveLayout}'.");
        var (width, height) = ResolveInputSize(node, inputSize);
        ValidateModelInput(net, width, height, layout, expectedChannels: 3, allowDynamicBatch: false);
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
        var layout = node.GetString("inputLayout", "nchw").Trim().ToLowerInvariant();
        if (layout is not ("nchw" or "nhwc"))
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout, $"ONNX inputLayout must be nchw or nhwc; received '{layout}'.");
        var (width, height) = ResolveInputSize(node);
        ValidateModelInput(net, width, height, layout, expectedChannels: 3, allowDynamicBatch: true);
        var channelsLast = layout == "nhwc";
        var viewLength = checked(3 * checked(width * height));
        var values = new float[checked(sources.Count * viewLength)];
        for (var index = 0; index < sources.Count; index++)
            NormalizeInto(values, index * viewLength, sources[index], width, height, node, channelsLast: channelsLast);
        var (inputName, _) = RequireSingleInput(net);
        var tensor = new OnnxPreparedTensor(values, channelsLast ? [sources.Count, height, width, 3] : [sources.Count, 3, height, width], inputName);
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

    internal static OnnxPreprocessConfig ResolvePreprocessConfig(
        NodeDefinition node,
        bool? letterbox = null,
        bool? swapRB = null,
        string? inputLayout = null,
        double? padValue = null)
    {
        var scale = node.GetDouble("scale", 1d / 255);
        var meanB = node.GetDouble("meanB", 0);
        var meanG = node.GetDouble("meanG", 0);
        var meanR = node.GetDouble("meanR", 0);
        var defaultStd = node.GetDouble("std", 1.0);
        var stdB = node.GetDouble("stdB", defaultStd);
        var stdG = node.GetDouble("stdG", defaultStd);
        var stdR = node.GetDouble("stdR", defaultStd);
        var pad = padValue ?? node.GetDouble("padValue", 114);
        if (!double.IsFinite(scale) ||
            !double.IsFinite(meanB) || !double.IsFinite(meanG) || !double.IsFinite(meanR))
            throw new InvalidOperationException("ONNX normalization scale and mean values must be finite.");
        if (!double.IsFinite(stdB) || stdB <= 0 ||
            !double.IsFinite(stdG) || stdG <= 0 ||
            !double.IsFinite(stdR) || stdR <= 0)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                "ONNX normalization std values (std, stdB, stdG, stdR) must be finite and greater than 0.");
        if (!double.IsFinite(pad) || pad < 0 || pad > 255)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "ONNX padValue must be a finite number within [0,255].");
        var useCrop = node.GetBool("crop", false);
        var useLetterbox = letterbox ?? node.GetBool("letterbox", false);
        if (useCrop && useLetterbox)
            throw new InvalidOperationException("ONNX preprocessing cannot enable crop and letterbox together.");
        var swap = swapRB ?? node.GetBool("swapRB", false);
        var effectiveLayout = string.IsNullOrWhiteSpace(inputLayout) ? node.GetString("inputLayout", "nchw") : inputLayout;
        var layout = string.IsNullOrWhiteSpace(effectiveLayout) ? "nchw" : effectiveLayout.Trim().ToLowerInvariant();
        if (layout is not ("nchw" or "nhwc"))
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout, $"ONNX inputLayout must be nchw or nhwc; received '{effectiveLayout}'.");
        return new OnnxPreprocessConfig(scale, meanB, meanG, meanR, stdB, stdG, stdR, swap, useLetterbox, useCrop, pad, layout);
    }

    internal static void NormalizeInto(float[] values, int offset, Mat source, int width, int height, NodeDefinition node,
        bool? letterbox = null, bool? swapRB = null, bool channelsLast = false, double? padValue = null)
    {
        if (source.Empty()) throw DetectionReasons.Error(DetectionReasons.InvalidImage, "ONNX inference requires a non-empty image.");
        if (source.Depth() != MatType.CV_8U) throw DetectionReasons.Error(DetectionReasons.InvalidImage, "ONNX preprocessing requires byte pixels.");
        if (source.Channels() is not (1 or 3 or 4))
            throw DetectionReasons.Error(DetectionReasons.InvalidImage, "ONNX inference supports 1, 3, or 4 channel images.");

        var cfg = ResolvePreprocessConfig(node, letterbox, swapRB, channelsLast ? "nhwc" : "nchw", padValue);
        var means = new[] { cfg.MeanB, cfg.MeanG, cfg.MeanR };
        var stds = new[] { cfg.StdB, cfg.StdG, cfg.StdR };
        var uniformStd = Math.Abs(cfg.StdB - cfg.StdG) < 1e-12 && Math.Abs(cfg.StdG - cfg.StdR) < 1e-12;
        var effectiveScale = uniformStd ? cfg.Scale / cfg.StdB : cfg.Scale;

        InferenceImageAlgorithms.NormalizeBgrTensorInto(
            values, offset, source, width, height, effectiveScale, means, cfg.PadValue, cfg.Crop, cfg.Letterbox, cfg.SwapRB, channelsLast);

        if (!uniformStd)
        {
            var pixels = checked(width * height);
            for (var channel = 0; channel < 3; channel++)
            {
                var invStd = (float)(1.0 / stds[channel]);
                if (channelsLast)
                {
                    for (var i = 0; i < pixels; i++)
                        values[offset + i * 3 + channel] *= invStd;
                }
                else
                {
                    var start = offset + channel * pixels;
                    for (var i = 0; i < pixels; i++)
                        values[start + i] *= invStd;
                }
            }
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

    public static string NormalizeActivationMode(string? activation, string defaultMode = "none")
    {
        var mode = string.IsNullOrWhiteSpace(activation) ? defaultMode : activation.Trim().ToLowerInvariant();
        if (mode is not ("none" or "sigmoid" or "softmax"))
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                $"ONNX activation must be none, sigmoid, or softmax; received '{activation}'.");
        return mode;
    }

    public static float[] ApplyActivation(ReadOnlySpan<float> values, string mode)
    {
        var output = values.ToArray();
        if (mode == "none" || output.Length == 0) return output;
        if (mode == "sigmoid")
        {
            for (var i = 0; i < output.Length; i++)
                output[i] = (float)(1.0 / (1.0 + Math.Exp(-output[i])));
            return output;
        }
        if (mode == "softmax")
        {
            var max = output[0];
            for (var i = 1; i < output.Length; i++)
                if (output[i] > max) max = output[i];
            var sum = 0d;
            for (var i = 0; i < output.Length; i++)
            {
                var e = Math.Exp(output[i] - max);
                output[i] = (float)e;
                sum += e;
            }
            if (sum > 0 && double.IsFinite(sum))
            {
                for (var i = 0; i < output.Length; i++)
                    output[i] = (float)(output[i] / sum);
            }
            return output;
        }
        return output;
    }

    public static double ApplyScalarActivation(double value, string mode) => mode switch
    {
        "sigmoid" => 1.0 / (1.0 + Math.Exp(-value)),
        _ => value
    };

    public static OnnxParityCheckResult CompareProviderOutputs(
        ReadOnlySpan<float> cpuValues,
        ReadOnlySpan<float> gpuValues,
        double maxAbsDiffTolerance = 1e-3,
        double maxMeanAbsDiffTolerance = 1e-4)
    {
        if (!double.IsFinite(maxAbsDiffTolerance) || maxAbsDiffTolerance < 0 ||
            !double.IsFinite(maxMeanAbsDiffTolerance) || maxMeanAbsDiffTolerance < 0)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                "CPU/GPU diff tolerances must be finite non-negative numbers.");

        if (cpuValues.Length != gpuValues.Length)
            return new OnnxParityCheckResult(
                false, double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity,
                maxAbsDiffTolerance, maxMeanAbsDiffTolerance, Math.Min(cpuValues.Length, gpuValues.Length),
                $"Element count mismatch: cpu={cpuValues.Length}, gpu={gpuValues.Length}.");

        if (cpuValues.Length == 0)
            return new OnnxParityCheckResult(true, 0, 0, 0, maxAbsDiffTolerance, maxMeanAbsDiffTolerance, 0, null);

        var maxAbs = 0d;
        var sumAbs = 0d;
        var sumSq = 0d;
        for (var i = 0; i < cpuValues.Length; i++)
        {
            var a = cpuValues[i];
            var b = gpuValues[i];
            if (!float.IsFinite(a) || !float.IsFinite(b))
                return new OnnxParityCheckResult(
                    false, double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity,
                    maxAbsDiffTolerance, maxMeanAbsDiffTolerance, cpuValues.Length,
                    $"Non-finite tensor value at index {i} (cpu={a}, gpu={b}).");
            var diff = Math.Abs((double)a - b);
            if (diff > maxAbs) maxAbs = diff;
            sumAbs += diff;
            sumSq += diff * diff;
        }

        var meanAbs = sumAbs / cpuValues.Length;
        var rms = Math.Sqrt(sumSq / cpuValues.Length);
        var within = maxAbs <= maxAbsDiffTolerance && meanAbs <= maxMeanAbsDiffTolerance;
        var reason = within
            ? null
            : $"CPU vs GPU output diff exceeds tolerance (maxAbsDiff={maxAbs:G6} <= {maxAbsDiffTolerance:G6}, meanAbsDiff={meanAbs:G6} <= {maxMeanAbsDiffTolerance:G6}).";

        return new OnnxParityCheckResult(within, maxAbs, meanAbs, rms, maxAbsDiffTolerance, maxMeanAbsDiffTolerance, cpuValues.Length, reason);
    }

    public static bool IsShadowEnabled(NodeDefinition node)
    {
        var explicitEnabled = node.GetBool("shadowEnabled", true);
        if (!explicitEnabled) return false;
        var shadowModelPath = node.GetString("shadowModelPath", string.Empty).Trim();
        var shadowPackagePath = node.GetString("shadowPackagePath", string.Empty).Trim();
        return shadowModelPath.Length > 0 || shadowPackagePath.Length > 0;
    }

    public static Task<OnnxShadowComparison> StartShadowRunAsync(
        NodeDefinition node,
        Mat source,
        Func<OnnxModelSession, OnnxOutputTensor[], (double? Confidence, float[]? RawValues)> extractSummary,
        double primaryTotalMs,
        double? primaryConfidence,
        float[]? primaryRawValues,
        CancellationToken cancellationToken)
    {
        if (!IsShadowEnabled(node))
        {
            return Task.FromResult(new OnnxShadowComparison(
                false, false, null, null, null, null, null, null, 0, 0,
                primaryConfidence, null, null, null, null, null, true));
        }

        // Clone source so parallel shadow execution never races with primary Mat disposal or mutation.
        var shadowMat = source.Clone();
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using (shadowMat)
                {
                    var shadowProvider = node.GetString("shadowExecutionProvider", string.Empty).Trim();
                    if (shadowProvider.Length == 0)
                        shadowProvider = node.GetString("executionProvider", "cpu").Trim();
                    var shadowExpectedSha = node.GetString("shadowExpectedSha256", string.Empty).Trim();
                    var shadowPackagePath = node.GetString("shadowPackagePath", string.Empty).Trim();
                    var shadowModelPath = node.GetString("shadowModelPath", string.Empty).Trim();
                    var shadowPackageId = node.GetString("shadowPackageId", string.Empty).Trim();

                    string resolvedModelPath;
                    string? manifestSha = null;
                    if (shadowPackagePath.Length > 0)
                    {
                        var resolvedPkg = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ResolveRuntimePaths(shadowPackagePath);
                        resolvedModelPath = resolvedPkg.ModelPath
                            ?? throw new InvalidOperationException("shadowPackagePath does not contain an ONNX model.");
                        var manifest = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ReadManifest(shadowPackagePath);
                        manifest.FileSha256?.TryGetValue(manifest.ModelFile ?? "model.onnx", out manifestSha);
                        if (shadowPackageId.Length == 0)
                        {
                            var fullPkg = Path.GetFullPath(shadowPackagePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                            shadowPackageId = Path.GetFileName(fullPkg);
                        }
                    }
                    else
                    {
                        resolvedModelPath = Path.GetFullPath(shadowModelPath);
                    }

                    using var shadowSession = LoadNetFromPath(
                        resolvedModelPath,
                        shadowProvider,
                        shadowExpectedSha.Length > 0 ? shadowExpectedSha : manifestSha);

                    var shadowVersion = node.GetString("shadowModelVersion", string.Empty).Trim();
                    if (shadowVersion.Length == 0)
                        shadowVersion = shadowSession.ModelSha256.Length >= 12 ? shadowSession.ModelSha256[..12] : shadowSession.ModelSha256;

                    var inputLayout = node.GetString("inputLayout", "nchw").Trim().ToLowerInvariant();
                    var outputName = node.GetString("shadowOutputName", string.Empty).Trim();
                    if (outputName.Length == 0) outputName = node.GetString("outputName", string.Empty).Trim();

                    var (prepared, _, _, _) = PrepareInput(shadowSession, shadowMat, node, inputLayout: inputLayout);
                    using var _ = prepared;
                    var outputs = ForwardOutputs(
                        shadowSession,
                        string.IsNullOrEmpty(outputName) ? null : [outputName],
                        resolvedModelPath,
                        cancellationToken);
                    try
                    {
                        var (shadowConf, shadowValues) = extractSummary(shadowSession, outputs);
                        sw.Stop();
                        var shadowMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
                        var latencyDiff = Math.Round(shadowMs - primaryTotalMs, 3);
                        double? confDiff = primaryConfidence.HasValue && shadowConf.HasValue
                            ? Math.Abs(primaryConfidence.Value - shadowConf.Value)
                            : null;

                        double? maxAbsDiff = null, meanAbsDiff = null;
                        bool? withinTolerance = null;
                        if (primaryRawValues is not null && shadowValues is not null && primaryRawValues.Length == shadowValues.Length)
                        {
                            var parity = CompareProviderOutputs(primaryRawValues, shadowValues);
                            maxAbsDiff = parity.MaxAbsDiff;
                            meanAbsDiff = parity.MeanAbsDiff;
                            withinTolerance = parity.WithinTolerance;
                        }

                        var match = (confDiff is null || confDiff <= 0.05) && (withinTolerance ?? true);
                        return new OnnxShadowComparison(
                            Enabled: true,
                            Success: true,
                            Error: null,
                            ShadowModelPath: resolvedModelPath,
                            ShadowModelVersion: shadowVersion,
                            ShadowModelSha256: shadowSession.ModelSha256,
                            ShadowPackageId: shadowPackageId.Length > 0 ? shadowPackageId : null,
                            ShadowExecutionProvider: shadowSession.ExecutionProvider,
                            ShadowLatencyMs: shadowMs,
                            LatencyDiffMs: latencyDiff,
                            PrimaryConfidence: primaryConfidence,
                            ShadowConfidence: shadowConf,
                            ConfidenceDiff: confDiff,
                            OutputMaxAbsDiff: maxAbsDiff,
                            OutputMeanAbsDiff: meanAbsDiff,
                            OutputWithinTolerance: withinTolerance,
                            PrimaryMatch: match,
                            ShadowRawValues: shadowValues);
                    }
                    finally
                    {
                        foreach (var o in outputs) o.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                var shadowMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
                return new OnnxShadowComparison(
                    Enabled: true,
                    Success: false,
                    Error: ex.Message,
                    ShadowModelPath: null,
                    ShadowModelVersion: null,
                    ShadowModelSha256: null,
                    ShadowPackageId: null,
                    ShadowExecutionProvider: null,
                    ShadowLatencyMs: shadowMs,
                    LatencyDiffMs: Math.Round(shadowMs - primaryTotalMs, 3),
                    PrimaryConfidence: primaryConfidence,
                    ShadowConfidence: null,
                    ConfidenceDiff: null,
                    OutputMaxAbsDiff: null,
                    OutputMeanAbsDiff: null,
                    OutputWithinTolerance: null,
                    PrimaryMatch: false);
            }
        }, CancellationToken.None);
    }

    public static OnnxShadowComparison FinalizeShadowComparison(
        OnnxShadowComparison shadow,
        double primaryTotalMs,
        double? primaryConfidence,
        float[]? primaryRawValues,
        double? shadowConfidenceOverride = null)
    {
        if (!shadow.Enabled || !shadow.Success)
            return shadow with { LatencyDiffMs = Math.Round(shadow.ShadowLatencyMs - primaryTotalMs, 3), PrimaryConfidence = primaryConfidence };

        var shadowConf = shadowConfidenceOverride ?? shadow.ShadowConfidence;
        var confDiff = primaryConfidence.HasValue && shadowConf.HasValue
            ? Math.Abs(primaryConfidence.Value - shadowConf.Value)
            : (double?)null;

        double? maxAbsDiff = shadow.OutputMaxAbsDiff;
        double? meanAbsDiff = shadow.OutputMeanAbsDiff;
        bool? withinTolerance = shadow.OutputWithinTolerance;
        if (primaryRawValues is not null && shadow.ShadowRawValues is not null && primaryRawValues.Length == shadow.ShadowRawValues.Length)
        {
            var parity = CompareProviderOutputs(primaryRawValues, shadow.ShadowRawValues);
            maxAbsDiff = parity.MaxAbsDiff;
            meanAbsDiff = parity.MeanAbsDiff;
            withinTolerance = parity.WithinTolerance;
        }

        var match = (confDiff is null || confDiff <= 0.05) && (withinTolerance ?? true);
        return shadow with
        {
            LatencyDiffMs = Math.Round(shadow.ShadowLatencyMs - primaryTotalMs, 3),
            PrimaryConfidence = primaryConfidence,
            ShadowConfidence = shadowConf,
            ConfidenceDiff = confDiff,
            OutputMaxAbsDiff = maxAbsDiff,
            OutputMeanAbsDiff = meanAbsDiff,
            OutputWithinTolerance = withinTolerance,
            PrimaryMatch = match
        };
    }
}
