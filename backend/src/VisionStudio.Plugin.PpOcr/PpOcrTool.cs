using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Plugin.PpOcr;

/// <summary>
/// <c>recognition.ppocr</c> — PP-OCRv3 mobile text detection and recognition.
/// The engine (two ONNX sessions) is cached per node instance and rebuilt when the
/// parameters that affect the sessions change.
/// </summary>
public sealed class PpOcrTool : VisionToolBase, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly object _gate = new();
    private PpOcrEnginePool.Lease? _lease;
    private string _leaseKey = string.Empty;
    private int _disposed;

    public static NodeCatalogItem ToolDescriptor { get; } = new(
        "recognition.ppocr",
        "PP-OCR Text (AI)",
        "Recognition",
        [new("exec", VisionDataType.Control), new("image", VisionDataType.Image)],
        [
            new("text", VisionDataType.String),
            new("found", VisionDataType.Boolean),
            new("count", VisionDataType.Integer),
            new("confidence", VisionDataType.Double),
            new("lines", VisionDataType.String),
            new("diagnostics", VisionDataType.String),
            new("next", VisionDataType.Control)
        ],
        [
            new("modelDir", "Model Directory", "text", string.Empty, Group: "Model",
                Description: "Folder containing ch_PP-OCRv3_det_infer.onnx and ch_PP-OCRv3_rec_infer.onnx. Empty uses the plugin's own models folder."),
            new("maxSideLen", "Detection Short Side (px)", "number", 736, 320, 1920, 32, Group: "Detection",
                Description: "Short side is upscaled to this length before detection. Larger finds smaller text and costs more time; detection time scales with area."),
            new("resizeMode", "Detection Resize Mode", "select", "short", Group: "Detection",
                Options:
                [
                    new("Short side up to limit (reference)", "short"),
                    new("Long side down to limit (faster)", "long"),
                    new("No resize", "none")
                ],
                Description: "short matches the PaddleOCR reference: the short side is raised to the limit, which finds small print but upscales a plain 960x640 frame to 1088x736 for nothing. long only shrinks, so ordinary frames are detected at their native size (about 45% faster on the bundled label: 129 ms to 70 ms with identical text). none sends the frame unchanged."),
            new("detThresh", "Detection Threshold", "number", 0.3, 0.05, 0.95, 0.01, Group: "Detection",
                Description: "Probability threshold for the text mask. Lower keeps faint strokes but merges neighbours."),
            new("boxThresh", "Box Score Threshold", "number", 0.5, 0.05, 0.99, 0.01, Group: "Detection",
                Description: "Minimum mean probability inside a candidate box. Raise it to drop low-contrast clutter."),
            new("unclipRatio", "Unclip Ratio", "number", 1.6, 1.0, 3.0, 0.1, Group: "Detection",
                Description: "Expands each box before cropping. Too small clips edge characters; too large pulls in background."),
            new("maxCandidates", "Max Candidate Boxes", "number", 1000, 1, 5000, 1, Group: "Detection",
                Description: "Hard cap on contour candidates decoded per frame."),
            new("minScore", "Minimum Line Confidence (0=off)", "number", 0, 0, 1, 0.01, Group: "Output",
                Description: "Drops recognized lines below this average CTC confidence."),
            new("threads", "ONNX Threads", "number", 4, 1, 64, 1, Group: "Performance",
                Description: "Intra-op threads per session. On a shared IPC set this to physical cores divided by concurrent stations; leaving it at the ONNX default causes thread oversubscription and much worse latency.")
        ],
        "PaddleOCR PP-OCRv3 mobile on ONNX Runtime (CPU). DB text detection then CTC recognition; the character dictionary is read from the model metadata. lines/count/confidence match recognition.ocr: lines is a JSON array of {text, confidence, score, x, y, width, height, quad} in source pixels (score repeats confidence; quad is TL, TR, BR, BL; the box is the quad's axis-aligned bounds), and count is the line count, so a workflow can switch to Tesseract OCR without rewiring those ports. Also returns joined text and detection overlays.",
        Capabilities: new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: true));

    public override NodeCatalogItem Descriptor => ToolDescriptor;

    public override ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var executeClock = System.Diagnostics.Stopwatch.StartNew();

        if (!context.Inputs.TryGetValue("image", out var imageValue) || imageValue.Value is not IVisionImage image)
            throw new InvalidOperationException("recognition.ppocr requires an image on the 'image' port.");

        // NativeImage is the OpenCvSharp Mat owned by the host/worker image wrapper.
        if (image.NativeImage is not Mat mat || mat.Empty())
            throw new InvalidOperationException("recognition.ppocr received an image without OpenCvSharp pixels.");

        var options = PpOcrOptions.From(node);
        var engine = ResolveEngine(node.GetString("modelDir", string.Empty).Trim(), options);

        var engineStart = executeClock.Elapsed.TotalMilliseconds;
        var result = engine.Run(mat, options);
        var engineWallMs = executeClock.Elapsed.TotalMilliseconds - engineStart;
        var outputStart = executeClock.Elapsed.TotalMilliseconds;
        cancellationToken.ThrowIfCancellationRequested();

        var joined = string.Join("\n", result.Lines.Select(line => line.Text));
        var averageScore = result.Lines.Count == 0 ? 0 : result.Lines.Average(line => line.Score);
        var linesJson = OcrTextLineContract.Serialize(result.Lines.Select(line =>
            OcrTextLineContract.FromQuad(line.Text, line.Score, line.Quad.Select(point => (point.X, point.Y)).ToArray())));

        var diagnostics = JsonSerializer.Serialize(new
        {
            normalizeMs = Math.Round(result.NormalizeMs, 1),
            detPrepMs = Math.Round(result.DetPrepMs, 1),
            detRunMs = Math.Round(result.DetRunMs, 1),
            detMs = Math.Round(result.DetMs, 1),
            postMs = Math.Round(result.PostMs, 1),
            cropMs = Math.Round(result.CropMs, 1),
            recMs = Math.Round(result.RecMs, 1),
            totalMs = Math.Round(result.TotalMs, 1),
            detInput = $"{result.DetWidth}x{result.DetHeight}",
            source = $"{mat.Width}x{mat.Height}",
            lineCount = result.Lines.Count,
            threads = options.Threads,
            resizeMode = options.ResizeMode,
            classCount = engine.ClassCount
        }, JsonOptions);

        var outputs = new Dictionary<string, VisionValue>
        {
            ["text"] = VisionValue.String(joined),
            ["found"] = VisionValue.Boolean(result.Lines.Count > 0),
            ["count"] = VisionValue.Integer(result.Lines.Count),
            ["confidence"] = VisionValue.Double(Math.Round(averageScore, 4)),
            ["lines"] = VisionValue.String(linesJson),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };

        var overlays = result.Lines
            .Select((line, index) => new VisionOverlay(
                Id: $"ppocr-{node.Id}-{index}",
                Type: VisionOverlayType.Polygon,
                NodeId: node.Id,
                Label: line.Text,
                Points: [.. line.Quad.Select(p => new VisionOverlayPoint(p.X, p.Y))],
                Stroke: "#52c41a",
                StrokeWidth: 2))
            .ToArray();

        return ValueTask.FromResult(new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["lineCount"] = result.Lines.Count,
                ["text"] = joined,
                ["confidence"] = Math.Round(averageScore, 4),
                ["totalMs"] = Math.Round(result.TotalMs, 1),
                // engineWallMs is the measured call into the engine; totalMs is what the engine
                // itself accumulated. The gap is allocation / disposal outside the timed sections.
                ["engineWallMs"] = Math.Round(engineWallMs, 1),
                ["executeMs"] = Math.Round(executeClock.Elapsed.TotalMilliseconds, 1)
            },
            overlays));
    }

    private PpOcrEngine ResolveEngine(string configuredDirectory, PpOcrOptions options)
    {
        var directory = string.IsNullOrWhiteSpace(configuredDirectory)
            ? Path.Combine(Path.GetDirectoryName(typeof(PpOcrTool).Assembly.Location) ?? ".", "models")
            : Path.GetFullPath(configuredDirectory);

        // Sessions are shared process-wide and keyed only by what affects construction, so two
        // nodes with different detection thresholds still use one copy of the weights.
        var key = string.Concat(directory, '|', options.Threads.ToString(System.Globalization.CultureInfo.InvariantCulture));
        lock (_gate)
        {
            if (_lease is not null && _leaseKey == key) return _lease.Engine;
            _lease?.Dispose();
            _lease = PpOcrEnginePool.Acquire(directory, options.Threads);
            _leaseKey = key;
            return _lease.Engine;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            _lease?.Dispose();
            _lease = null;
            _leaseKey = string.Empty;
        }
    }
}
