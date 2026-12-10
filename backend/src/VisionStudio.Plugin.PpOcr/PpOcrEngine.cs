using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Plugin.PpOcr;

/// <summary>Tunables that map 1:1 to the node's parameter panel.</summary>
public sealed record PpOcrOptions(
    int MaxSideLen = 736,
    double DetThresh = 0.3,
    double BoxThresh = 0.5,
    double UnclipRatio = 1.6,
    int MaxCandidates = 1000,
    int Threads = 4,
    double MinScore = 0,
    string ResizeMode = "short")
{
    public static PpOcrOptions From(NodeDefinition node) => new(
        MaxSideLen: Math.Clamp(node.GetInt("maxSideLen", 736), 320, 1920),
        ResizeMode: (node.GetString("resizeMode", "short").Trim().ToLowerInvariant()) switch
        {
            "long" => "long",
            "none" => "none",
            _ => "short"
        },
        DetThresh: Math.Clamp(node.GetDouble("detThresh", 0.3), 0.05, 0.95),
        BoxThresh: Math.Clamp(node.GetDouble("boxThresh", 0.5), 0.05, 0.99),
        UnclipRatio: Math.Clamp(node.GetDouble("unclipRatio", 1.6), 1.0, 3.0),
        MaxCandidates: Math.Clamp(node.GetInt("maxCandidates", 1000), 1, 5000),
        Threads: Math.Clamp(node.GetInt("threads", 4), 1, 64),
        MinScore: Math.Clamp(node.GetDouble("minScore", 0), 0, 1));
}

/// <summary>One recognized text line with its quad in source-image coordinates.</summary>
public sealed record PpOcrLine(string Text, double Score, IReadOnlyList<(double X, double Y)> Quad);

public sealed record PpOcrResult(
    IReadOnlyList<PpOcrLine> Lines,
    double NormalizeMs,
    double DetPrepMs,
    double DetRunMs,
    double PostMs,
    double CropMs,
    double RecMs,
    int DetWidth,
    int DetHeight)
{
    public double DetMs => DetPrepMs + DetRunMs;
    public double TotalMs => NormalizeMs + DetPrepMs + DetRunMs + PostMs + CropMs + RecMs;
}

/// <summary>
/// PP-OCRv3 mobile pipeline: DB text detection + CTC recognition.
///
/// The dictionary is read from the recognition model's ONNX metadata ("character", 6623 lines);
/// index 0 is the CTC blank and a trailing space class is appended, giving 6625 classes.
/// </summary>
public sealed class PpOcrEngine : IDisposable
{
    public const string DetFileName = "ch_PP-OCRv3_det_infer.onnx";
    public const string RecFileName = "ch_PP-OCRv3_rec_infer.onnx";

    private const int RecHeight = 48;
    private static readonly float[] DetMean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] DetStd = [0.229f, 0.224f, 0.225f];

    private readonly InferenceSession _det;
    private readonly InferenceSession _rec;
    private readonly string[] _chars;
    private readonly string _detInput;
    private readonly string _recInput;
    private int _disposed;

    public PpOcrEngine(string modelDirectory, int threads)
    {
        if (string.IsNullOrWhiteSpace(modelDirectory))
            throw new InvalidOperationException("PP-OCR model directory is required.");

        var detPath = Path.Combine(modelDirectory, DetFileName);
        var recPath = Path.Combine(modelDirectory, RecFileName);
        if (!File.Exists(detPath))
            throw new InvalidOperationException(
                $"PP-OCR detection model not found: '{detPath}'. Put {DetFileName} and {RecFileName} in the model directory.");
        if (!File.Exists(recPath))
            throw new InvalidOperationException(
                $"PP-OCR recognition model not found: '{recPath}'. Put {DetFileName} and {RecFileName} in the model directory.");

        var sessionOptions = new SessionOptions
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        _det = new InferenceSession(detPath, sessionOptions);
        _rec = new InferenceSession(recPath, sessionOptions);
        _detInput = _det.InputMetadata.Keys.First();
        _recInput = _rec.InputMetadata.Keys.First();

        if (!_rec.ModelMetadata.CustomMetadataMap.TryGetValue("character", out var raw) || string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException(
                "PP-OCR recognition model has no 'character' metadata, so the CTC dictionary cannot be resolved. " +
                "Export the model with the PaddleOCR dictionary embedded, or supply a dictionary-aware export.");

        var lines = raw.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        lines.Add(" ");
        _chars = ["blank", .. lines];
    }

    public int ClassCount => _chars.Length;

    public PpOcrResult Run(Mat bgr, PpOcrOptions options)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (bgr.Empty()) throw new InvalidOperationException("PP-OCR requires a non-empty image.");

        // Cameras and image.load often deliver single-channel gray (or 16-bit) frames. The model
        // expects 3-channel 8-bit BGR, so normalize once here instead of inside every stage.
        var clock = Stopwatch.StartNew();
        using var normalized = NormalizeToBgr8(bgr);
        var normalizeMs = clock.Elapsed.TotalMilliseconds;

        clock.Restart();
        var (detData, detW, detH, ratioX, ratioY) = PreprocessDet(normalized, options);
        var detPrepMs = clock.Elapsed.TotalMilliseconds;

        clock.Restart();
        var detTensor = new DenseTensor<float>(detData, [1, 3, detH, detW]);
        using var detOuts = _det.Run([NamedOnnxValue.CreateFromTensor(_detInput, detTensor)]);
        var prob = detOuts[0].AsTensor<float>().ToArray();
        var detRunMs = clock.Elapsed.TotalMilliseconds;

        clock.Restart();
        var boxes = PostprocessDet(prob, detW, detH, ratioX, ratioY, normalized.Width, normalized.Height, options);
        var postMs = clock.Elapsed.TotalMilliseconds;

        clock.Restart();
        var cropMs = 0.0;
        var recMs = 0.0;
        var lines = new List<PpOcrLine>(boxes.Count);
        foreach (var quad in boxes)
        {
            var cropStart = clock.Elapsed.TotalMilliseconds;
            using var crop = CropQuad(normalized, quad);
            cropMs += clock.Elapsed.TotalMilliseconds - cropStart;
            if (crop.Empty() || crop.Width < 3 || crop.Height < 3) continue;
            var recStart = clock.Elapsed.TotalMilliseconds;
            var (text, score) = Recognize(crop);
            recMs += clock.Elapsed.TotalMilliseconds - recStart;
            if (text.Length == 0 || score < options.MinScore) continue;
            lines.Add(new PpOcrLine(text, score,
                [.. quad.Select(p => ((double)Math.Round(p.X, 2), (double)Math.Round(p.Y, 2)))]));
        }

        // Reading order: top to bottom, then left to right. Lines on roughly the same row
        // (within a third of the median line height) stay together.
        var medianHeight = lines.Count == 0
            ? 0
            : lines.Select(l => l.Quad.Max(p => p.Y) - l.Quad.Min(p => p.Y)).OrderBy(h => h).ElementAt(lines.Count / 2);
        var rowTolerance = Math.Max(medianHeight * 0.4, 8);
        lines.Sort((a, b) =>
        {
            var ay = a.Quad.Average(p => p.Y);
            var by = b.Quad.Average(p => p.Y);
            if (Math.Abs(ay - by) > rowTolerance) return ay.CompareTo(by);
            return a.Quad.Min(p => p.X).CompareTo(b.Quad.Min(p => p.X));
        });

        return new PpOcrResult(lines, normalizeMs, detPrepMs, detRunMs, postMs, cropMs, recMs, detW, detH);
    }

    /// <summary>
    /// Returns a 3-channel 8-bit BGR image. The caller owns the returned Mat only when it differs
    /// from the input; <see cref="Mat"/> handles are cheap wrappers, and the using-disposable result
    /// is always safe to dispose because a non-converted result is a new header over the same pixels.
    /// </summary>
    private static Mat NormalizeToBgr8(Mat source)
    {
        var working = source;
        if (source.Depth() == MatType.CV_16U || source.Depth() == MatType.CV_16S)
        {
            // 16-bit industrial frames: scale to 8 bit before the float normalization.
            var eight = new Mat();
            source.ConvertTo(eight, MatType.CV_8U, 1.0 / 256.0);
            var bgr = ToBgr(eight);
            eight.Dispose();
            return bgr;
        }
        if (source.Depth() != MatType.CV_8U)
            throw new InvalidOperationException($"PP-OCR supports 8-bit and 16-bit images; received {source.Depth()}.");
        return ToBgr(source);
    }

    private static Mat ToBgr(Mat source)
    {
        var result = new Mat();
        switch (source.Channels())
        {
            case 1: Cv2.CvtColor(source, result, ColorConversionCodes.GRAY2BGR); break;
            case 3: source.CopyTo(result); break;
            case 4: Cv2.CvtColor(source, result, ColorConversionCodes.BGRA2BGR); break;
            default:
                result.Dispose();
                throw new InvalidOperationException($"PP-OCR supports 1, 3 or 4 channel images; received {source.Channels()}.");
        }
        return result;
    }

    private static (float[] Data, int W, int H, float RatioX, float RatioY) PreprocessDet(Mat bgr, PpOcrOptions options)
    {
        var srcH = bgr.Rows;
        var srcW = bgr.Cols;
        var limit = options.MaxSideLen;
        var minSide = Math.Min(srcH, srcW);
        var maxSide = Math.Max(srcH, srcW);
        // "short" (default) upscales the short side to the detector minimum, which is what the
        // reference PaddleOCR pipeline does and what small print needs. "long" only ever shrinks,
        // so a plain 960x640 frame is not blown up to 1088x736 for nothing.
        //
        // "long" must not crush tall frames: a 960x1920 label scaled to a 736 long side becomes
        // 368x736 and nine text lines collapse into three. The short side is therefore held at
        // MinShortSide unless the frame is already smaller than that.
        const int MinShortSide = 480;
        var scale = options.ResizeMode switch
        {
            "none" => 1f,
            "long" => Math.Min(1f, Math.Max((float)limit / maxSide, (float)MinShortSide / minSide)),
            _ => minSide < limit ? (float)limit / minSide : 1f
        };
        var resizeH = Math.Max((int)Math.Round(srcH * scale / 32.0) * 32, 32);
        var resizeW = Math.Max((int)Math.Round(srcW * scale / 32.0) * 32, 32);

        // Keep ratio_h and ratio_w separate: rounding both sides to a multiple of 32 changes the
        // aspect ratio (900x600 -> 1088x736), and a single ratio shifts every box horizontally
        // by about 1.5% — which silently clips the last character of each line.
        var ratioX = (float)resizeW / srcW;
        var ratioY = (float)resizeH / srcH;

        using var resized = new Mat();
        Cv2.Resize(bgr, resized, new Size(resizeW, resizeH), interpolation: InterpolationFlags.Linear);

        // Normalize in OpenCV (SIMD) instead of a managed per-pixel loop: 2.4 M elements at
        // 1088x736 cost ~10 ms in C# and ~3 ms as three ConvertTo calls.
        var data = new float[3 * resizeH * resizeW];
        var planes = Cv2.Split(resized);
        try
        {
            for (var c = 0; c < 3; c++)
            {
                using var normalized = new Mat();
                // dst = src * 1/(255*std) - mean/std
                planes[c].ConvertTo(normalized, MatType.CV_32F, 1.0 / (255.0 * DetStd[c]), -DetMean[c] / DetStd[c]);
                Marshal.Copy(normalized.Data, data, c * resizeW * resizeH, resizeW * resizeH);
            }
        }
        finally
        {
            foreach (var plane in planes) plane.Dispose();
        }
        return (data, resizeW, resizeH, ratioX, ratioY);
    }

    private static List<Point2f[]> PostprocessDet(float[] prob, int w, int h, float ratioX, float ratioY, int srcW, int srcH, PpOcrOptions options)
    {
        var binary = new byte[w * h];
        var thresh = (float)options.DetThresh;
        for (var i = 0; i < binary.Length; i++) binary[i] = prob[i] > thresh ? (byte)255 : (byte)0;

        using var mask = new Mat(h, w, MatType.CV_8UC1);
        Marshal.Copy(binary, 0, mask.Data, binary.Length);

        using var dilated = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2, 2));
        Cv2.Dilate(mask, dilated, kernel);

        Cv2.FindContours(dilated, out Point[][] contours, out _, RetrievalModes.List,
            ContourApproximationModes.ApproxSimple);

        var boxes = new List<Point2f[]>();
        var count = Math.Min(contours.Length, options.MaxCandidates);
        var boxThresh = (float)options.BoxThresh;
        for (var i = 0; i < count; i++)
        {
            var contour = contours[i];
            if (contour.Length < 3) continue;
            var quad = OrderQuad(contour);
            if (BoxScore(prob, w, h, quad) < boxThresh) continue;

            var expanded = Unclip(quad, (float)options.UnclipRatio);
            for (var k = 0; k < expanded.Length; k++)
            {
                expanded[k].X = Math.Clamp(expanded[k].X / ratioX, 0, srcW - 1);
                expanded[k].Y = Math.Clamp(expanded[k].Y / ratioY, 0, srcH - 1);
            }
            boxes.Add(expanded);
        }
        return boxes;
    }

    /// <summary>PaddleOCR get_mini_boxes: min-area rect corners ordered TL, TR, BR, BL.</summary>
    private static Point2f[] OrderQuad(Point[] contour)
        => OrderQuadFromPoints(Cv2.BoxPoints(Cv2.MinAreaRect(contour)));

    private static Point2f[] OrderQuadFromPoints(Point2f[] points)
    {
        if (points.Length != 4) return points;
        var sorted = points.OrderBy(p => p.X).ToArray();
        int i1, i2, i3, i4;
        if (sorted[1].Y > sorted[0].Y) { i1 = 0; i4 = 1; } else { i1 = 1; i4 = 0; }
        if (sorted[3].Y > sorted[2].Y) { i2 = 2; i3 = 3; } else { i2 = 3; i3 = 2; }
        return [sorted[i1], sorted[i2], sorted[i3], sorted[i4]];
    }

    /// <summary>Mean probability inside the quad (DB box_score_fast).</summary>
    private static float BoxScore(float[] prob, int w, int h, Point2f[] quad)
    {
        var xmin = Math.Clamp((int)Math.Floor(quad.Min(p => p.X)), 0, w - 1);
        var xmax = Math.Clamp((int)Math.Ceiling(quad.Max(p => p.X)), 0, w - 1);
        var ymin = Math.Clamp((int)Math.Floor(quad.Min(p => p.Y)), 0, h - 1);
        var ymax = Math.Clamp((int)Math.Ceiling(quad.Max(p => p.Y)), 0, h - 1);
        if (xmax <= xmin || ymax <= ymin) return 0;

        var maskW = xmax - xmin + 1;
        var maskH = ymax - ymin + 1;
        using var mask = new Mat(maskH, maskW, MatType.CV_8UC1, Scalar.Black);
        var shifted = quad.Select(p => new Point((int)(p.X - xmin), (int)(p.Y - ymin))).ToArray();
        Cv2.FillPoly(mask, [shifted], Scalar.White);

        double sum = 0;
        long hits = 0;
        for (var y = ymin; y <= ymax; y++)
        {
            for (var x = xmin; x <= xmax; x++)
            {
                if (mask.At<byte>(y - ymin, x - xmin) == 0) continue;
                sum += prob[y * w + x];
                hits++;
            }
        }
        return hits == 0 ? 0 : (float)(sum / hits);
    }

    /// <summary>
    /// DB unclip. pyclipper is unavailable in C#, so the rotated rect is expanded by the same
    /// distance (area * ratio / perimeter) on both axes. This preserves the aspect ratio; a radial
    /// push from the centroid over-expands long thin boxes and degrades recognition badly.
    /// </summary>
    private static Point2f[] Unclip(Point2f[] quad, float ratio)
    {
        var rect = Cv2.MinAreaRect(quad);
        var width = rect.Size.Width;
        var height = rect.Size.Height;
        if (width <= 0 || height <= 0) return quad;
        var distance = width * height * ratio / (2 * (width + height));
        if (distance <= 0) return quad;
        rect.Size = new Size2f(width + 2 * distance, height + 2 * distance);
        return OrderQuadFromPoints(Cv2.BoxPoints(rect));
    }

    private static Mat CropQuad(Mat src, Point2f[] quad)
    {
        var width = Math.Max(Distance(quad[0], quad[1]), Distance(quad[2], quad[3]));
        var height = Math.Max(Distance(quad[0], quad[3]), Distance(quad[1], quad[2]));
        if (width < 2 || height < 2) return new Mat();

        Point2f[] target = [new(0, 0), new((float)width, 0), new((float)width, (float)height), new(0, (float)height)];
        using var transform = Cv2.GetPerspectiveTransform(quad, target);
        var crop = new Mat();
        Cv2.WarpPerspective(src, crop, transform,
            new Size((int)Math.Round(width), (int)Math.Round(height)),
            InterpolationFlags.Cubic, BorderTypes.Replicate);

        // Tall crops are vertical text; rotate so recognition sees a horizontal line.
        if (crop.Height >= crop.Width * 1.5)
        {
            var rotated = new Mat();
            Cv2.Rotate(crop, rotated, RotateFlags.Rotate90Counterclockwise);
            crop.Dispose();
            return rotated;
        }
        return crop;
    }

    private static double Distance(Point2f a, Point2f b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>
    /// Recognizes one cropped text line.
    ///
    /// Batching several lines into one [N,3,48,W] run was implemented and measured: on the bundled
    /// three-line label it saved 0.6 ms (23.5 -> 22.9) because per-line resize/normalize dominates,
    /// and it silently dropped two of the three lines — the rec graph does not behave as a plain
    /// dynamic-batch model here. Removed rather than debugged: a 0.6 ms gain is not worth a
    /// correctness risk on the recognition path.
    /// </summary>
    private (string Text, double Score) Recognize(Mat crop)
    {
        var aspect = (float)crop.Width / crop.Height;
        var width = Math.Max((int)Math.Ceiling(RecHeight * aspect), 8);
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(width, RecHeight), interpolation: InterpolationFlags.Linear);

        var data = new float[3 * RecHeight * width];
        var planes = Cv2.Split(resized);
        try
        {
            for (var c = 0; c < 3; c++)
            {
                using var normalized = new Mat();
                // (x/255 - 0.5) / 0.5 == x/127.5 - 1
                planes[c].ConvertTo(normalized, MatType.CV_32F, 1.0 / 127.5, -1.0);
                Marshal.Copy(normalized.Data, data, c * width * RecHeight, width * RecHeight);
            }
        }
        finally
        {
            foreach (var plane in planes) plane.Dispose();
        }

        var tensor = new DenseTensor<float>(data, [1, 3, RecHeight, width]);
        using var outs = _rec.Run([NamedOnnxValue.CreateFromTensor(_recInput, tensor)]);
        var logits = outs[0].AsTensor<float>();
        var dims = logits.Dimensions;
        return DecodeCtc(logits.ToArray(), 0, dims[1], dims[2]);
    }

    private (string Text, double Score) DecodeCtc(float[] flat, int offset, int steps, int classes)
    {
        var text = new StringBuilder();
        var scoreSum = 0.0;
        var scoreCount = 0;
        var previous = -1;
        for (var t = 0; t < steps; t++)
        {
            var row = offset + t * classes;
            var best = 0;
            var bestScore = flat[row];
            for (var c = 1; c < classes; c++)
            {
                var value = flat[row + c];
                if (value > bestScore) { bestScore = value; best = c; }
            }
            if (best != 0 && best != previous && best < _chars.Length)
            {
                text.Append(_chars[best]);
                scoreSum += bestScore;
                scoreCount++;
            }
            previous = best;
        }
        return (text.ToString(), scoreCount == 0 ? 0 : scoreSum / scoreCount);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _det.Dispose();
        _rec.Dispose();
    }
}
