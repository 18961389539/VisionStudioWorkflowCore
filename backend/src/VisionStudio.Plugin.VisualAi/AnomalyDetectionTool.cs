using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Plugin.VisualAi;

/// <summary>
/// <c>ai.anomalyDetection</c> — Unsupervised / few-shot anomaly detection via ONNX Runtime.
/// When the configured model file is missing or unconfigured, returns structured failure
/// diagnostics (<c>success = false</c>, <c>errorCode = "E_MODEL_NOT_FOUND"</c>) and never
/// fabricates a passing detection result.
/// </summary>
public sealed class AnomalyDetectionTool : VisionToolBase, IDisposable
{
    public const string ErrorModelNotFound = "E_MODEL_NOT_FOUND";
    public const string ErrorModelLoadFailed = "E_MODEL_LOAD_FAILED";
    public const string ErrorInvalidInput = "E_INVALID_INPUT";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly object _gate = new();
    private InferenceSession? _session;
    private string _sessionKey = string.Empty;
    private int _disposed;

    public static NodeCatalogItem ToolDescriptor { get; } = new(
        "ai.anomalyDetection",
        "Anomaly Detection (AI)",
        "AI",
        [new("exec", VisionDataType.Control), new("image", VisionDataType.Image)],
        [
            new("success", VisionDataType.Boolean),
            new("errorCode", VisionDataType.String),
            new("isAnomaly", VisionDataType.Boolean),
            new("anomalyScore", VisionDataType.Double),
            new("heatmap", VisionDataType.Image),
            new("diagnostics", VisionDataType.String),
            new("next", VisionDataType.Control)
        ],
        [
            new("modelPath", "Model Path", "text", string.Empty, Group: "Model",
                Description: "Path to the ONNX anomaly detection model file."),
            new("anomalyThreshold", "Anomaly Threshold", "number", 0.5, 0.0, 100.0, 0.01, Group: "Detection",
                Description: "Score threshold at or above which the sample is classified as anomalous."),
            new("heatmapOutput", "Emit Heatmap", "boolean", true, Group: "Output",
                Description: "Generates a colorized anomaly heatmap image when spatial scores are available."),
            new("threads", "ONNX Threads", "number", 4, 1, 64, 1, Group: "Performance",
                Description: "Intra-op threads per ONNX Runtime session.")
        ],
        "Unsupervised / few-shot anomaly detection on ONNX Runtime (CPU). Returns structured diagnostics if the model is missing or unconfigured.",
        Capabilities: new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: true));

    public override NodeCatalogItem Descriptor => ToolDescriptor;

    public override ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var clock = Stopwatch.StartNew();

        var modelPath = GetStringParam(node, "modelPath", "ModelPath", string.Empty).Trim();
        var threshold = GetDoubleParam(node, "anomalyThreshold", "AnomalyThreshold", 0.5);
        var emitHeatmap = GetBoolParam(node, "heatmapOutput", "HeatmapOutput", true);
        var threads = Math.Clamp(GetIntParam(node, "threads", "Threads", 4), 1, 64);

        if (!context.Inputs.TryGetValue("image", out var imageValue) || imageValue.Value is not IVisionImage image)
            throw new InvalidOperationException("ai.anomalyDetection requires an image on the 'image' port.");

        if (image.NativeImage is not Mat mat || mat.Empty())
            throw new InvalidOperationException("ai.anomalyDetection received an image without OpenCvSharp pixels.");

        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return ValueTask.FromResult(BuildFailureResult(
                ErrorModelNotFound,
                "ModelPath is not configured.",
                modelPath,
                threshold,
                emitHeatmap,
                mat,
                clock.Elapsed.TotalMilliseconds));
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(modelPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ValueTask.FromResult(BuildFailureResult(
                ErrorModelNotFound,
                $"ModelPath '{modelPath}' is invalid: {ex.Message}",
                modelPath,
                threshold,
                emitHeatmap,
                mat,
                clock.Elapsed.TotalMilliseconds));
        }

        if (!File.Exists(fullPath))
        {
            return ValueTask.FromResult(BuildFailureResult(
                ErrorModelNotFound,
                $"Anomaly detection model file was not found at '{fullPath}'.",
                fullPath,
                threshold,
                emitHeatmap,
                mat,
                clock.Elapsed.TotalMilliseconds));
        }

        InferenceSession session;
        try
        {
            session = ResolveSession(fullPath, threads);
        }
        catch (Exception ex)
        {
            return ValueTask.FromResult(BuildFailureResult(
                ErrorModelLoadFailed,
                $"Failed to load ONNX model '{fullPath}': {ex.Message}",
                fullPath,
                threshold,
                emitHeatmap,
                mat,
                clock.Elapsed.TotalMilliseconds));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var (score, heatmapMat) = RunInference(session, mat, emitHeatmap);
        var isAnomaly = score >= threshold;

        var heatmapImage = heatmapMat is not null
            ? new PluginVisionImage(heatmapMat)
            : new PluginVisionImage(CreateBlankHeatmap(mat.Width, mat.Height));

        var diagnostics = JsonSerializer.Serialize(new
        {
            success = true,
            errorCode = string.Empty,
            message = "OK",
            modelPath = fullPath,
            anomalyThreshold = threshold,
            anomalyScore = Math.Round(score, 6),
            isAnomaly,
            heatmapOutput = emitHeatmap,
            source = $"{mat.Width}x{mat.Height}",
            threads,
            elapsedMs = Math.Round(clock.Elapsed.TotalMilliseconds, 2)
        }, JsonOptions);

        var outputs = new Dictionary<string, VisionValue>
        {
            ["success"] = VisionValue.Boolean(true),
            ["errorCode"] = VisionValue.String(string.Empty),
            ["isAnomaly"] = VisionValue.Boolean(isAnomaly),
            ["anomalyScore"] = VisionValue.Double(Math.Round(score, 6)),
            ["heatmap"] = VisionValue.Image(heatmapImage),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };

        var overlays = new List<VisionOverlay>
        {
            new(
                Id: $"anomaly-{node.Id}",
                Type: VisionOverlayType.Rectangle,
                NodeId: node.Id,
                Label: isAnomaly ? $"ANOMALY ({score:F3})" : $"NORMAL ({score:F3})",
                X: 0,
                Y: 0,
                Width: mat.Width,
                Height: mat.Height,
                Stroke: isAnomaly ? "#ff4d4f" : "#52c41a",
                StrokeWidth: 2)
        };

        return ValueTask.FromResult(new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["success"] = true,
                ["errorCode"] = string.Empty,
                ["isAnomaly"] = isAnomaly,
                ["anomalyScore"] = Math.Round(score, 6),
                ["executeMs"] = Math.Round(clock.Elapsed.TotalMilliseconds, 2)
            },
            overlays));
    }

    private static NodeExecutorResult BuildFailureResult(
        string errorCode,
        string message,
        string modelPath,
        double threshold,
        bool emitHeatmap,
        Mat sourceMat,
        double elapsedMs)
    {
        var diagnostics = JsonSerializer.Serialize(new
        {
            success = false,
            errorCode,
            message,
            modelPath,
            anomalyThreshold = threshold,
            heatmapOutput = emitHeatmap,
            source = $"{sourceMat.Width}x{sourceMat.Height}",
            elapsedMs = Math.Round(elapsedMs, 2)
        }, JsonOptions);

        var outputs = new Dictionary<string, VisionValue>
        {
            ["success"] = VisionValue.Boolean(false),
            ["errorCode"] = VisionValue.String(errorCode),
            ["isAnomaly"] = VisionValue.Boolean(false),
            ["anomalyScore"] = VisionValue.Double(0.0),
            ["heatmap"] = VisionValue.Image(new PluginVisionImage(CreateBlankHeatmap(sourceMat.Width, sourceMat.Height))),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };

        return new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["success"] = false,
                ["errorCode"] = errorCode,
                ["message"] = message,
                ["isAnomaly"] = false,
                ["executeMs"] = Math.Round(elapsedMs, 2)
            });
    }

    private InferenceSession ResolveSession(string fullPath, int threads)
    {
        var key = string.Concat(fullPath, '|', threads.ToString(CultureInfo.InvariantCulture));
        lock (_gate)
        {
            if (_session is not null && _sessionKey == key)
                return _session;

            _session?.Dispose();
            var options = new SessionOptions
            {
                IntraOpNumThreads = threads,
                InterOpNumThreads = 1
            };
            _session = new InferenceSession(fullPath, options);
            _sessionKey = key;
            return _session;
        }
    }

    private static (double Score, Mat? Heatmap) RunInference(InferenceSession session, Mat source, bool emitHeatmap)
    {
        var inputMeta = session.InputMetadata.First();
        var dims = inputMeta.Value.Dimensions;

        var targetH = dims.Length >= 4 && dims[2] > 0 ? dims[2] : 224;
        var targetW = dims.Length >= 4 && dims[3] > 0 ? dims[3] : 224;

        using var bgr = new Mat();
        switch (source.Channels())
        {
            case 1:
                Cv2.CvtColor(source, bgr, ColorConversionCodes.GRAY2BGR);
                break;
            case 4:
                Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
                break;
            default:
                source.CopyTo(bgr);
                break;
        }
        using var resized = new Mat();
        Cv2.Resize(bgr, resized, new Size(targetW, targetH));
        using var rgb = new Mat();
        Cv2.CvtColor(resized, rgb, ColorConversionCodes.BGR2RGB);

        var tensor = new DenseTensor<float>([1, 3, targetH, targetW]);
        for (var y = 0; y < targetH; y++)
        {
            for (var x = 0; x < targetW; x++)
            {
                var pixel = rgb.At<Vec3b>(y, x);
                tensor[0, 0, y, x] = pixel.Item0 / 255f;
                tensor[0, 1, y, x] = pixel.Item1 / 255f;
                tensor[0, 2, y, x] = pixel.Item2 / 255f;
            }
        }

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(inputMeta.Key, tensor)
        };

        using var results = session.Run(inputs);
        var firstOutput = results.First();
        var values = firstOutput.AsEnumerable<float>().ToArray();

        if (values.Length == 0)
            return (0.0, null);

        var maxScore = (double)values.Max();

        if (!emitHeatmap)
            return (maxScore, null);

        var outputDims = firstOutput.AsTensor<float>().Dimensions;
        if (outputDims.Length >= 2)
        {
            var mapH = outputDims[^2];
            var mapW = outputDims[^1];
            if (mapH > 1 && mapW > 1 && values.Length >= mapH * mapW)
            {
                using var rawMap = new Mat(mapH, mapW, MatType.CV_32FC1);
                for (var y = 0; y < mapH; y++)
                    for (var x = 0; x < mapW; x++)
                        rawMap.Set(y, x, values[y * mapW + x]);

                using var normalizedFloat = new Mat();
                Cv2.Normalize(rawMap, normalizedFloat, 0, 255, NormTypes.MinMax);
                using var normalized = new Mat();
                normalizedFloat.ConvertTo(normalized, MatType.CV_8UC1);
                using var resizedMap = new Mat();
                Cv2.Resize(normalized, resizedMap, new Size(source.Width, source.Height));
                var colorMap = new Mat();
                Cv2.ApplyColorMap(resizedMap, colorMap, ColormapTypes.Jet);
                return (maxScore, colorMap);
            }
        }

        return (maxScore, null);
    }

    private static Mat CreateBlankHeatmap(int width, int height)
        => new(Math.Max(1, height), Math.Max(1, width), MatType.CV_8UC3, Scalar.Black);

    private static string GetStringParam(NodeDefinition node, string camelName, string pascalName, string fallback)
    {
        if (TryGetParam(node, camelName, pascalName, out var el))
            return el.ValueKind == JsonValueKind.String ? el.GetString() ?? fallback : el.ToString();
        return fallback;
    }

    private static double GetDoubleParam(NodeDefinition node, string camelName, string pascalName, double fallback)
    {
        if (TryGetParam(node, camelName, pascalName, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var n)) return n;
            if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
        }
        return fallback;
    }

    private static int GetIntParam(NodeDefinition node, string camelName, string pascalName, int fallback)
    {
        if (TryGetParam(node, camelName, pascalName, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) return p;
        }
        return fallback;
    }

    private static bool GetBoolParam(NodeDefinition node, string camelName, string pascalName, bool fallback)
    {
        if (TryGetParam(node, camelName, pascalName, out var el))
        {
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out var p)) return p;
        }
        return fallback;
    }

    private static bool TryGetParam(NodeDefinition node, string camelName, string pascalName, out JsonElement element)
    {
        element = default;
        if (node.Parameters is null) return false;
        return node.Parameters.TryGetValue(camelName, out element)
            || node.Parameters.TryGetValue(pascalName, out element);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            _session?.Dispose();
            _session = null;
            _sessionKey = string.Empty;
        }
    }

    private sealed class PluginVisionImage(Mat mat) : IVisionImage, IDisposable
    {
        private Mat? _mat = mat;
        public int Width => _mat?.Width ?? 0;
        public int Height => _mat?.Height ?? 0;
        public object NativeImage => _mat ?? throw new ObjectDisposedException(nameof(PluginVisionImage));

        public void Dispose()
        {
            Interlocked.Exchange(ref _mat, null)?.Dispose();
        }
    }
}
