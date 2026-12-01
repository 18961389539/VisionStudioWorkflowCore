using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionStudio.Engine.Algorithms;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>ONNX semantic segmentation. layout=logits expects [1,C,H,W]; layout=yolo26-semantic expects YOLO26 class map [1,H,W]/[H,W]/[1,1,H,W].</summary>
public sealed class OnnxSegmentationNode : IVisionNodeExecutor
{
    public string Type => "inference.segmentation";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var source = context.RequireImage("image").Mat;
        if (node.GetBool("crop", false))
            throw new InvalidOperationException("Segmentation with crop=true is unsupported because mask coordinates cannot be mapped through the center crop. Set crop=false.");
        using var net = OnnxInferenceHelpers.LoadNet(node);
        var modelPath = OnnxInferenceHelpers.ResolvePath(node);
        using var input = OnnxInferenceHelpers.PrepareInput(net, source, node).Blob;
        cancellationToken.ThrowIfCancellationRequested();
        using var output = OnnxInferenceHelpers.Forward(net, node.GetString("outputName", string.Empty).Trim(), modelPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var shape = OnnxInferenceHelpers.Shape(output);
        var layout = node.GetString("layout", "logits").Trim().ToLowerInvariant();
        if (layout is not ("logits" or "yolo26-semantic" or "classmap"))
            throw new InvalidOperationException($"Unsupported segmentation layout '{layout}'. Supported values are 'logits' and 'yolo26-semantic'.");
        if (layout == "classmap") layout = "yolo26-semantic";
        var backgroundClass = node.GetInt("backgroundClass", -1);
        if (backgroundClass is < -1 or > 255)
            throw new InvalidOperationException("backgroundClass must be -1 (automatic) or a class id from 0 to 255.");

        byte[] labels;
        float[] bestScores;
        int height, width, channels;
        var values = OnnxInferenceHelpers.ReadFloatTensor(output, "segmentation");
        var threshold = node.GetDouble("binaryThreshold", 0.5);
        if (!double.IsFinite(threshold)) throw new InvalidOperationException("binaryThreshold must be finite.");

        if (layout == "yolo26-semantic")
        {
            var decoded = InferenceStats.DecodeClassMap(values, shape);
            labels = decoded.Labels;
            height = decoded.Height;
            width = decoded.Width;
            channels = 0; // class map: no per-pixel logits
            bestScores = Enumerable.Repeat(1f, labels.Length).ToArray();
        }
        else
        {
            if (shape.Length != 4 || shape[0] != 1 || shape[1] is < 1 or > 256 || shape[2] < 1 || shape[3] < 1)
                throw new InvalidOperationException($"Segmentation output must have shape [1,C,H,W] with 1<=C<=256; received [{string.Join(',', shape)}].");
            channels = shape[1];
            height = shape[2];
            width = shape[3];
            labels = new byte[height * width];
            bestScores = new float[height * width];
            for (var y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var x = 0; x < width; x++)
                {
                    byte label;
                    float winningScore;
                    if (channels == 1)
                    {
                        // A single logit is a raw score; binaryThreshold is applied in model units,
                        // so the score is explicitly reported as raw-score rather than probability.
                        winningScore = values[y * width + x];
                        if (!float.IsFinite(winningScore))
                            throw new InvalidOperationException($"Segmentation logit at pixel ({x},{y}) is not finite.");
                        label = winningScore >= threshold ? (byte)1 : (byte)0;
                    }
                    else
                    {
                        var bestClass = 0;
                        var bestScore = float.NegativeInfinity;
                        for (var c = 0; c < channels; c++)
                        {
                            var score = values[(c * height + y) * width + x];
                            if (score > bestScore) { bestScore = score; bestClass = c; }
                        }
                        if (!float.IsFinite(bestScore))
                            throw new InvalidOperationException($"Segmentation logits at pixel ({x},{y}) are not finite.");
                        // Per-pixel softmax: argmax alone is an unnormalized score, so the old
                        // 'confidence' was a logit. Normalize across classes for a real probability.
                        var sum = 0d;
                        for (var c = 0; c < channels; c++)
                            sum += Math.Exp(values[(c * height + y) * width + x] - bestScore);
                        if (!double.IsFinite(sum) || sum <= 0)
                            throw new InvalidOperationException($"Segmentation softmax normalization failed at pixel ({x},{y}).");
                        label = (byte)bestClass;
                        winningScore = (float)(1d / sum);
                    }
                    labels[y * width + x] = label;
                    bestScores[y * width + x] = winningScore;
                }
            }
        }

        using var modelMask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        modelMask.SetArray(labels);

        var lowConfidenceThreshold = node.GetDouble("lowConfidenceThreshold", 0.5);
        if (!double.IsFinite(lowConfidenceThreshold)) throw new InvalidOperationException("lowConfidenceThreshold must be finite.");
        var classCountTotal = layout == "yolo26-semantic"
            ? Math.Max(1, labels.Max() + 1)
            : (channels == 1 ? 2 : channels);
        if (classCountTotal > 256) classCountTotal = 256;
        var boxStats = InferenceStats.SegmentationClassBoxes(labels, bestScores, classCountTotal, width, height)
            .Where(s => s.PixelCount > 0).ToArray();
        var classStats = boxStats.Select(s => new InferenceStats.ClassStat(s.ClassId, s.PixelCount, s.Fraction, s.MeanScore)).ToArray();
        var dominant = classStats.OrderByDescending(s => s.PixelCount).FirstOrDefault();
        var scaleX = (double)source.Width / width; var scaleY = (double)source.Height / height;
        var confidenceAvailable = layout != "yolo26-semantic";
        // Multi-class logits are per-pixel softmax probabilities after decoding; a single logit
        // stays a raw score (binaryThreshold is applied in model units).
        var confidenceUnit = !confidenceAvailable ? "none" : channels == 1 ? "raw-score" : "probability";
        // Binary masks reserve 0 for background. Multi-class class 0 can be a real class, so it is
        // only skipped when backgroundClass is set explicitly. Class maps may skip 0 explicitly.
        var effectiveBackgroundClass = backgroundClass >= 0 ? backgroundClass : (channels == 1 ? 0 : -1);
        var meanConfidence = confidenceAvailable ? (bestScores.Length == 0 ? 0 : bestScores.Average(v => (double)v)) : (double?)null;
        var lowConfidenceFraction = confidenceAvailable ? (bestScores.Length == 0 ? 0 : (double)bestScores.Count(v => v < lowConfidenceThreshold) / bestScores.Length) : (double?)null;
        var mask = new Mat();
        try
        {
            if (node.GetBool("letterbox", false))
            {
                var inputWidth = node.GetInt("inputWidth", 224);
                var inputHeight = node.GetInt("inputHeight", 224);
                // Derive the mapping from the actual mask resolution: cropping with the configured
                // input size misaligns any exported mask that is downsampled (e.g. stride 4) and
                // non-uniform strides cannot represent letterbox padding at all.
                var maskMapping = OnnxInferenceHelpers.ResolveLetterboxMapMapping(source.Width, source.Height, width, height, inputWidth, inputHeight);
                using var cropped = UnletterboxMask(modelMask, maskMapping);
                JLVisionOperators.Resize(cropped, mask, new Size(source.Width, source.Height), 0, 0, InterpolationFlags.Nearest);
            }
            else
                JLVisionOperators.Resize(modelMask, mask, new Size(source.Width, source.Height), 0, 0, InterpolationFlags.Nearest);
        }
        catch { mask.Dispose(); throw; }
        var overlay = BuildOverlay(source, mask, maskClassOffset: 0, backgroundClass: effectiveBackgroundClass);
        var segOutputs = new Dictionary<string, VisionValue>
        {
            ["mask"] = VisionValue.Image(VisionImage.Own(mask)),
            ["maskClassOffset"] = VisionValue.Integer(0),
            ["overlay"] = VisionValue.Image(VisionImage.Own(overlay)),
            ["classes"] = VisionValue.String(JsonSerializer.Serialize(boxStats.Select(s => new
            {
                classId = s.ClassId, pixelCount = s.PixelCount, fraction = s.Fraction, meanScore = confidenceAvailable ? (double?)s.MeanScore : null,
                x = Math.Round(s.X * scaleX, 2), y = Math.Round(s.Y * scaleY, 2),
                width = Math.Round(s.Width * scaleX, 2), height = Math.Round(s.Height * scaleY, 2),
                centroidX = Math.Round(s.CentroidX * scaleX, 2), centroidY = Math.Round(s.CentroidY * scaleY, 2)
            }))),
            ["classCount"] = VisionValue.Integer(classStats.Length),
            ["confidenceAvailable"] = VisionValue.Boolean(confidenceAvailable),
            ["confidenceUnit"] = VisionValue.String(confidenceUnit)
        };
        if (meanConfidence is { } mean) segOutputs["meanConfidence"] = VisionValue.Double(mean);
        if (lowConfidenceFraction is { } low) segOutputs["lowConfidenceFraction"] = VisionValue.Double(low);
        if (dominant is not null)
        {
            segOutputs["dominantClass"] = VisionValue.Integer(dominant.ClassId);
            segOutputs["dominantFraction"] = VisionValue.Double(dominant.Fraction);
        }
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("layout", layout), ("outputShape", shape),
            ("classChannels", channels), ("maskClassOffset", 0), ("backgroundClass", effectiveBackgroundClass),
            ("confidenceAvailable", confidenceAvailable), ("confidenceUnit", confidenceUnit),
            ("binaryThresholdApplied", confidenceAvailable && channels == 1),
            ("meanConfidence", meanConfidence), ("lowConfidenceFraction", lowConfidenceFraction));
        segOutputs["diagnostics"] = VisionValue.String(diagnostics);
        return ValueTask.FromResult(new NodeExecutorResult(segOutputs,
            new Dictionary<string, object?> { ["outputShape"] = shape, ["layout"] = layout, ["classChannels"] = channels, ["maskWidth"] = source.Width, ["maskHeight"] = source.Height, ["maskClassOffset"] = 0, ["backgroundClass"] = effectiveBackgroundClass, ["classCount"] = classStats.Length, ["dominantClass"] = dominant?.ClassId, ["dominantFraction"] = dominant?.Fraction, ["confidenceAvailable"] = confidenceAvailable, ["confidenceUnit"] = confidenceUnit, ["meanConfidence"] = meanConfidence, ["lowConfidenceFraction"] = lowConfidenceFraction, ["lowConfidenceThreshold"] = lowConfidenceThreshold, ["diagnostics"] = diagnostics }));
    }

    /// <summary>Crop letterbox padding from a model-resolution mask, then the caller resizes to source.</summary>
    internal static Mat UnletterboxMask(Mat modelMask, LetterboxMapping mapping)
    {
        if (!mapping.Letterbox)
            throw new InvalidOperationException("UnletterboxMask requires a letterbox mapping.");
        var scale = Math.Min((double)mapping.InputWidth / mapping.SourceWidth, (double)mapping.InputHeight / mapping.SourceHeight);
        var newW = Math.Max(1, (int)Math.Round(mapping.SourceWidth * scale));
        var newH = Math.Max(1, (int)Math.Round(mapping.SourceHeight * scale));
        var padX = (mapping.InputWidth - newW) / 2;
        var padY = (mapping.InputHeight - newH) / 2;
        if (padX < 0 || padY < 0 || padX + newW > modelMask.Width || padY + newH > modelMask.Height)
            throw new InvalidOperationException("Letterbox mask crop is outside the model mask bounds; check inputWidth/inputHeight.");
        using var roi = new Mat(modelMask, new Rect(padX, padY, newW, newH));
        var cropped = new Mat();
        roi.CopyTo(cropped);
        return cropped;
    }

    /// <summary>
    /// Blends every non-background mask pixel with its class colour. <paramref name="maskClassOffset"/>
    /// is the encoding the producer used (maskValue = classId + offset): semantic masks store the class
    /// id directly (0), instance masks reserve 0 for background (1). <paramref name="backgroundClass"/>
    /// names an explicit class id to leave unshaded (-1 = none); <paramref name="zeroIsUnlabelled"/>
    /// treats mask value 0 as "no label" for instance masks. Colours are keyed by class id, so
    /// the same class gets the same colour in every inference overlay.
    /// </summary>
    internal static Mat BuildOverlay(Mat source, Mat mask, int maskClassOffset, int backgroundClass = -1, bool zeroIsUnlabelled = false)
    {
        var overlay = new Mat();
        try
        {
            if (source.Channels() == 1) JLVisionOperators.CvtColor(source, overlay, ColorConversionCodes.GRAY2BGR);
            else if (source.Channels() == 3) source.CopyTo(overlay);
            else if (source.Channels() == 4) JLVisionOperators.CvtColor(source, overlay, ColorConversionCodes.BGRA2BGR);
            else throw new InvalidOperationException($"Segmentation overlay supports 1, 3, or 4 channel images; received {source.Channels()}.");
            // Zero-copy row spans: the old GetArray/SetArray round trip copied the whole frame
            // through managed memory just to blend the labelled pixels in place.
            var maskRows = mask.AsRows<byte>();
            var overlayRows = overlay.AsRows<Vec3b>();
            for (var y = 0; y < maskRows.Count; y++)
            {
                var maskRow = maskRows[y];
                var pixelRow = overlayRows[y];
                for (var x = 0; x < maskRow.Length; x++)
                {
                    var label = maskRow[x];
                    if (label == 0 && zeroIsUnlabelled) continue;
                    var classId = label - maskClassOffset;
                    if (classId < 0) continue;
                    if (backgroundClass >= 0 && classId == backgroundClass) continue;
                    // Palette slot = classId + 1; slot 0 is reserved for background so class 0 stays drawable.
                    var color = InferenceStats.SegmentationColorBgr(classId + 1);
                    var px = pixelRow[x];
                    pixelRow[x] = new Vec3b(
                        (byte)Math.Clamp((px.Item0 + color.B) / 2, 0, 255),
                        (byte)Math.Clamp((px.Item1 + color.G) / 2, 0, 255),
                        (byte)Math.Clamp((px.Item2 + color.R) / 2, 0, 255));
                }
            }
            return overlay;
        }
        catch { overlay.Dispose(); throw; }
    }
}

/// <summary>
/// YOLO26 / YOLOv8 instance segmentation ONNX: raw or YOLO26 end-to-end detection rows plus mask prototypes.
/// Emits detections, a combined class-id mask, overlay, and per-instance geometry/mask-run JSON.
/// Raw heads use class-aware NMS; end-to-end rows already have NMS-free top detections. OBB heads are not supported.
/// </summary>
public sealed class OnnxInstanceSegmentationNode : IVisionNodeExecutor
{
    public string Type => "inference.instanceSegmentation";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var source = context.RequireImage("image").Mat;
        if (node.GetBool("crop", false))
            throw new InvalidOperationException("Instance segmentation with crop=true is unsupported. Set crop=false.");

        var inputWidth = node.GetInt("inputWidth", 640);
        var inputHeight = node.GetInt("inputHeight", 640);
        var letterbox = node.GetBool("letterbox", true);
        var swapRB = node.GetBool("swapRB", true);
        using var net = OnnxInferenceHelpers.LoadNet(node);
        var modelPath = OnnxInferenceHelpers.ResolvePath(node);
        var (inputName, metadata) = OnnxInferenceHelpers.RequireSingleInput(net);
        if (!metadata.IsTensor || metadata.ElementType != typeof(float))
            throw new InvalidOperationException($"Instance segmentation requires a float32 NCHW input tensor. ONNX input '{inputName}' has a different type.");
        var modelInputShape = metadata.Dimensions;
        if (modelInputShape.Length != 4 || modelInputShape[0] > 1 || (modelInputShape[1] > 0 && modelInputShape[1] != 3))
            throw new InvalidOperationException($"Instance segmentation requires [1,3,H,W] input. ONNX input '{inputName}' declares [{string.Join(',', modelInputShape)}].");
        var inputShape = new[] { 1, 3, inputHeight, inputWidth };
        if ((modelInputShape[2] > 0 && modelInputShape[2] != inputHeight) || (modelInputShape[3] > 0 && modelInputShape[3] != inputWidth))
            throw new InvalidOperationException($"ONNX input '{inputName}' declares [{string.Join(',', modelInputShape)}] but the node is configured for [{string.Join(',', inputShape)}]. Set inputWidth and inputHeight to match the model.");

        var detName = node.GetString("outputName", string.Empty).Trim();
        var protoName = node.GetString("protoOutputName", string.Empty).Trim();
        var outputShapes = net.Session.OutputMetadata.ToDictionary(
            output => output.Key, output => output.Value.Dimensions.ToArray(), StringComparer.Ordinal);
        var names = ResolveOutputNames(outputShapes, detName, protoName);

        cancellationToken.ThrowIfCancellationRequested();
        using var input = OnnxInferenceHelpers.PrepareInput(net, source, node, (inputWidth, inputHeight), letterbox, swapRB).Blob;
        var outputs = OnnxInferenceHelpers.ForwardOutputs(net, names, modelPath, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var det = outputs[0];
            var proto = outputs[1];
            // Prefer the 4D tensor as prototypes if the user ordered them backwards.
            if (det.Dimensions.Length == 4 && proto.Dimensions.Length != 4)
                (det, proto) = (proto, det);
            var detShape = OnnxInferenceHelpers.Shape(det);
            var protoShape = OnnxInferenceHelpers.Shape(proto);
            if (protoShape.Length != 4 || protoShape[0] != 1 || protoShape[1] < 1 || protoShape[2] < 1 || protoShape[3] < 1)
                throw new InvalidOperationException($"YOLO-Seg prototype output must have shape [1,maskDim,H,W]; received [{string.Join(',', protoShape)}].");
            var maskDim = protoShape[1];
            var protoH = protoShape[2];
            var protoW = protoShape[3];
            var layout = node.GetString("layout", "yolo26-seg").Trim().ToLowerInvariant();
            if (layout is "yolo26-e2e" or "end2end") layout = "xyxy";
            if (layout is not ("yolo26-seg" or "xyxy"))
                throw new InvalidOperationException($"Unsupported instance-segmentation layout '{layout}'. Supported values are 'yolo26-seg' (raw head) and 'xyxy' (YOLO26 end-to-end).");
            var tensorOrder = node.GetString("tensorOrder", "auto").Trim().ToLowerInvariant();
            if (tensorOrder is not ("auto" or "channelsfirst" or "channelslast"))
                throw new InvalidOperationException("Instance segmentation tensorOrder must be auto, channelsFirst, or channelsLast.");
            if (layout == "xyxy" && tensorOrder != "auto")
                throw new InvalidOperationException("Instance segmentation tensorOrder is only valid for raw yolo26-seg output; use auto for end-to-end rows.");
            var nmsMode = node.GetString("nmsMode", "auto").Trim().ToLowerInvariant();
            if (nmsMode is not ("auto" or "on" or "off"))
                throw new InvalidOperationException("nmsMode must be auto, on, or off.");
            var applyNms = nmsMode == "on" || (nmsMode == "auto" && layout == "yolo26-seg");
            var detValues = OnnxInferenceHelpers.ReadFloatTensor(det, "instance-seg-det");
            var protoValues = OnnxInferenceHelpers.ReadFloatTensor(proto, "instance-seg-proto");
            var candidates = layout == "xyxy"
                ? InferenceStats.DecodeYoloSegXyxy(detValues, detShape, maskDim)
                : InferenceStats.DecodeYoloSeg(detValues, detShape, maskDim, tensorOrder);
            var threshold = node.GetDouble("confidenceThreshold", 0.25);
            var nmsThreshold = node.GetDouble("nmsThreshold", 0.45);
            var maskThreshold = (float)node.GetDouble("maskThreshold", 0.5);
            var includeMaskRuns = node.GetBool("includeMaskRuns", false);
            var maxCount = node.GetInt("maxCount", 100);
            if (maxCount is < 1 or > 1000) throw new InvalidOperationException("maxCount must be between 1 and 1000.");
            if (!double.IsFinite(threshold) || threshold is < 0 or > 1 || !double.IsFinite(nmsThreshold) || nmsThreshold is < 0 or > 1 || !float.IsFinite(maskThreshold) || maskThreshold is < 0 or > 1)
                throw new InvalidOperationException("Instance segmentation thresholds must be finite values from 0 to 1.");
            var coordinates = node.GetString("coordinates", "pixels").Trim().ToLowerInvariant();
            if (coordinates is not ("normalized" or "pixels"))
                throw new InvalidOperationException($"Unsupported coordinates '{coordinates}'. Supported values are 'normalized' and 'pixels'.");
            // YOLO26/v8-seg raw exports use input-pixel xywh; default coordinates=pixels.
            var mapping = new LetterboxMapping(source.Width, source.Height, inputWidth, inputHeight, letterbox);
            var scored = new List<InstanceCandidate>();
            for (var i = 0; i < candidates.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var c = candidates[i];
                if (c.Score < threshold || c.Score <= 0 || !double.IsFinite(c.Score)) continue;
                if (c.ClassId < 0 || c.ClassId > 254) throw new InvalidOperationException($"Instance-seg class id {c.ClassId} is outside the supported 0..254 range for the byte class-mask output.");
                if (!double.IsFinite(c.CenterX) || !double.IsFinite(c.CenterY) || !double.IsFinite(c.Width) || !double.IsFinite(c.Height) || c.Width <= 0 || c.Height <= 0)
                    throw new InvalidOperationException($"Instance-seg row {i} must have finite center coordinates and positive width/height; received cx={c.CenterX}, cy={c.CenterY}, w={c.Width}, h={c.Height}.");
                var x1 = c.CenterX - c.Width / 2; var y1 = c.CenterY - c.Height / 2;
                var x2 = c.CenterX + c.Width / 2; var y2 = c.CenterY + c.Height / 2;
                if (coordinates == "normalized") { x1 *= inputWidth; x2 *= inputWidth; y1 *= inputHeight; y2 *= inputHeight; }
                var inputLeft = Math.Min(x1, x2);
                var inputTop = Math.Min(y1, y2);
                var inputRight = Math.Max(x1, x2);
                var inputBottom = Math.Max(y1, y2);
                var left = Math.Clamp(mapping.ToSourceX(inputLeft), 0, source.Width);
                var top = Math.Clamp(mapping.ToSourceY(inputTop), 0, source.Height);
                var right = Math.Clamp(mapping.ToSourceX(inputRight), 0, source.Width);
                var bottom = Math.Clamp(mapping.ToSourceY(inputBottom), 0, source.Height);
                if (right <= left || bottom <= top) continue;
                // NMS runs on input-space boxes; the clamped source box is only for output and mask composition.
                scored.Add(new InstanceCandidate(c, left, top, right, bottom, inputLeft, inputTop, inputRight, inputBottom));
            }
            var kept = new List<InstanceCandidate>();
            var truncated = InferenceNmsCap.Fill(scored.OrderByDescending(x => x.Cand.Score), maxCount, kept,
                (existing, candidate) => applyNms && existing.Any(x => x.Cand.ClassId == candidate.Cand.ClassId && BoxIoU(x, candidate) > nmsThreshold),
                cancellationToken);

            var combined = new byte[source.Height * source.Width];
            var overlapOwnerCounts = new byte[source.Height * source.Width];
            var labels = OnnxInferenceHelpers.ResolveLabels(node);
            var instancePayload = new List<object>();
            var ownershipPayload = new List<object>();
            var detections = new List<VisionDetection>();
            var contours = new List<VisionContour>(kept.Count);
            for (var i = 0; i < kept.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var instance = kept[i];
                var c = instance.Cand;
                var (left, top, right, bottom) = (instance.Left, instance.Top, instance.Right, instance.Bottom);
                // Mask coeffs are in input-pixel space. The clamped source box is mapped back so the
                // proto crop matches the visible part of the box, as before.
                var instanceMask = InferenceStats.ComposeYoloSegMask(
                    protoValues, maskDim, protoH, protoW, c.MaskCoeffs,
                    mapping.ToInputX(left), mapping.ToInputY(top), mapping.ToInputX(right), mapping.ToInputY(bottom),
                    mapping, maskThreshold, cancellationToken);
                var instanceId = StableInstanceId(c.ClassId, left, top, right, bottom);
                var area = 0;
                var instanceOverlapPixels = 0;
                var compositeOwnerPixels = 0;
                var maskRuns = includeMaskRuns ? new List<int>() : null;
                var runValue = 0;
                var runLength = 0;
                for (var p = 0; p < instanceMask.Length; p++)
                {
                    if ((p & 0xFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var value = instanceMask[p] == 0 ? 0 : 1;
                    if (value != runValue)
                    {
                        maskRuns?.Add(runLength);
                        runValue = value;
                        runLength = 0;
                    }
                    runLength++;
                    if (value == 0) continue;
                    area++;
                    // Store classId+1 so background stays 0. Candidates are score-sorted,
                    // so the first foreground instance owns composite-mask overlaps.
                    if (combined[p] == 0)
                    {
                        combined[p] = (byte)(c.ClassId + 1);
                        compositeOwnerPixels++;
                    }
                    else
                    {
                        instanceOverlapPixels++;
                        overlapOwnerCounts[p]++;
                    }
                }
                maskRuns?.Add(runLength);
                contours.Add(ExtractInstanceContour(instanceMask, source.Width, source.Height, left, top, right, bottom, i));
                var w = right - left; var h = bottom - top;
                detections.Add(new VisionDetection(i, left, top, w, h, area, 0, 0,
                    new VisionCircle((left + right) / 2, (top + bottom) / 2, Math.Sqrt(w * w + h * h) / 2),
                    new VisionRectangle2D(left, top, w, h), c.Score, c.ClassId));
                var label = labels.Length > c.ClassId ? labels[c.ClassId] : $"class_{c.ClassId}";
                instancePayload.Add(new { instanceId, index = i, classId = c.ClassId, label, score = c.Score, x1 = left, y1 = top, x2 = right, y2 = bottom, area,
                    overlapPixelCount = instanceOverlapPixels, compositeOwnerPixelCount = compositeOwnerPixels,
                    maskRuns = maskRuns?.ToArray() });
                ownershipPayload.Add(new { instanceId, instanceIndex = i, classId = c.ClassId, compositeOwnerPixelCount = compositeOwnerPixels, overlapPixelCount = instanceOverlapPixels });
            }

            var overlapPixelCount = overlapOwnerCounts.Count(count => count > 0);
            var summary = new Dictionary<string, object?>
            {
                ["count"] = detections.Count, ["truncated"] = truncated, ["maskDim"] = maskDim, ["maskClassOffset"] = 1,
                ["overlapPixelCount"] = overlapPixelCount, ["compositePolicy"] = "highest-score-wins",
                ["contourCount"] = contours.Count, ["contourPoints"] = contours.Sum(c => c.Points.Count),
                ["letterbox"] = letterbox, ["layout"] = layout, ["tensorOrder"] = tensorOrder,
                ["nmsMode"] = nmsMode, ["applyNms"] = applyNms, ["includeMaskRuns"] = includeMaskRuns,
                ["inputName"] = inputName, ["modelInputShape"] = modelInputShape, ["inputShape"] = inputShape,
                ["detectionOutputName"] = det.Name, ["detShape"] = detShape,
                ["prototypeOutputName"] = proto.Name, ["protoShape"] = protoShape
            };
            var diagnostics = CoordinateValidation.Diagnostics(Type, summary.Select(pair => (pair.Key, pair.Value)).ToArray());
            var instancesDocument = new Dictionary<string, object?>
            {
                ["maskWidth"] = source.Width,
                ["maskHeight"] = source.Height,
                ["overlapPixelCount"] = overlapPixelCount,
                ["compositePolicy"] = "highest-score-wins",
                ["ownership"] = ownershipPayload
            };
            if (includeMaskRuns)
                instancesDocument["maskRunOrder"] = "row-major, alternating background/foreground runs";
            instancesDocument["instances"] = instancePayload;
            var instancesJson = JsonSerializer.Serialize(instancesDocument, InstanceJsonOptions);
            // Summary only: the instance payload is emitted once, on the instances port.
            var resultJson = JsonSerializer.Serialize(new { count = detections.Count, maskClassOffset = 1, layout, nmsMode, tensorOrder, detShape, protoShape });
            // Ownership transfers straight to the outputs; the old Own(Clone()) + CloneOwned()
            // chain copied the full mask twice for nothing.
            var maskMat = new Mat(source.Height, source.Width, MatType.CV_8UC1);
            Mat overlay;
            try
            {
                maskMat.SetArray(combined);
                overlay = OnnxSegmentationNode.BuildOverlay(source, maskMat, maskClassOffset: 1, zeroIsUnlabelled: true);
            }
            catch { maskMat.Dispose(); throw; }
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["detections"] = VisionValue.Detections(detections.ToArray()),
                    ["contours"] = VisionValue.Contours(contours),
                    ["count"] = VisionValue.Integer(detections.Count),
                    ["truncated"] = VisionValue.Boolean(truncated),
                    ["mask"] = VisionValue.Image(VisionImage.Own(maskMat)),
                    ["maskClassOffset"] = VisionValue.Integer(1),
                    ["overlay"] = VisionValue.Image(VisionImage.Own(overlay)),
                    ["instances"] = VisionValue.Json(new VisionJson(instancesJson)),
                    ["result"] = VisionValue.String(resultJson),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                },
                summary));
        }
        finally { foreach (var o in outputs) o.Dispose(); }
    }

    internal static string[] ResolveOutputNames(
        IReadOnlyDictionary<string, int[]> outputShapes, string detectionName, string prototypeName)
    {
        if ((detectionName.Length > 0) != (prototypeName.Length > 0))
            throw new InvalidOperationException("Instance segmentation requires both outputName and protoOutputName, or leave both empty for shape-based selection of the model's first two outputs.");
        if (detectionName.Length > 0)
        {
            if (detectionName == prototypeName)
                throw new InvalidOperationException("Instance segmentation requires distinct detection and prototype output names.");
            if (!outputShapes.ContainsKey(detectionName) || !outputShapes.ContainsKey(prototypeName))
                throw new InvalidOperationException("Instance segmentation outputName and protoOutputName must name outputs exposed by the model.");
            return [detectionName, prototypeName];
        }

        var firstTwo = outputShapes.Take(2).ToArray();
        if (firstTwo.Length < 2)
            throw new InvalidOperationException($"YOLO-Seg models must expose at least two outputs (detections + prototypes); received {firstTwo.Length}.");
        var firstIsPrototype = IsUnambiguousPrototypeShape(firstTwo[0].Value);
        var secondIsPrototype = IsUnambiguousPrototypeShape(firstTwo[1].Value);
        // Detection heads are rank 2/3; prototypes are rank 4. If both (or neither) look like
        // prototypes, names carry information that shape alone cannot recover.
        if (firstIsPrototype == secondIsPrototype ||
            (firstIsPrototype && !IsDetectionShape(firstTwo[1].Value)) ||
            (secondIsPrototype && !IsDetectionShape(firstTwo[0].Value)))
            throw new InvalidOperationException(
                "Instance segmentation cannot unambiguously distinguish detection and prototype outputs by shape; "
                + "set outputName and protoOutputName explicitly.");
        return [firstTwo[0].Key, firstTwo[1].Key];
    }

    private static bool IsUnambiguousPrototypeShape(int[] shape)
        => shape.Length == 4 && (shape[0] == 1 || shape[0] < 0) && shape.Skip(1).All(dimension => dimension > 0);

    private static bool IsDetectionShape(int[] shape)
        => shape.Length is 2 or 3 && shape.All(dimension => dimension != 0);

    // Omit disabled per-instance fields entirely so consumers can test for presence.
    private static readonly JsonSerializerOptions InstanceJsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private const int ContourPointBudget = 2000;

    /// <summary>
    /// Deterministic content id for one emitted instance. Keyed by class and quantized source
    /// geometry so the same instance keeps its id regardless of NMS ordering, while two
    /// same-class instances still differ. IDs are not tracker identities across frames.
    /// </summary>
    private static string StableInstanceId(int classId, double left, double top, double right, double bottom)
    {
        var key = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{classId}:{Math.Round(left, 1):0.0}:{Math.Round(top, 1):0.0}:{Math.Round(right, 1):0.0}:{Math.Round(bottom, 1):0.0}");
        var hash = 14695981039346656037UL;
        foreach (var ch in key)
        {
            hash ^= ch;
            hash *= 1099511628211UL;
        }
        return $"inst-{hash:x16}";
    }

    /// <summary>
    /// Largest external ring of one instance mask, indexed like the matching detection so the two
    /// lists stay aligned. A mask split into several components contributes only its largest ring.
    /// </summary>
    private static VisionContour ExtractInstanceContour(byte[] mask, int width, int height, double left, double top, double right, double bottom, int index)
    {
        // Header over the managed buffer; the array outlives the Mat.
        using var maskMat = Mat.FromPixelData(height, width, MatType.CV_8UC1, mask);
        var x0 = Math.Clamp((int)Math.Floor(left), 0, width - 1);
        var y0 = Math.Clamp((int)Math.Floor(top), 0, height - 1);
        var x1 = Math.Clamp((int)Math.Ceiling(right), x0 + 1, width);
        var y1 = Math.Clamp((int)Math.Ceiling(bottom), y0 + 1, height);
        using var roi = new Mat(maskMat, new Rect(x0, y0, x1 - x0, y1 - y0));
        JLVisionOperators.FindContours(roi, out Point[][] rings, out double[] ringAreas, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var best = -1;
        var bestArea = 0d;
        for (var i = 0; i < rings.Length; i++)
        {
            if (best < 0 || ringAreas[i] > bestArea) { best = i; bestArea = ringAreas[i]; }
        }
        if (best < 0)
            return new VisionContour(index, Array.Empty<VisionPoint2D>(), -1, false, 0, 0, 0,
                new VisionRectangle2D(0, 0, 0, 0), new VisionCircle(0, 0, 0));
        var points = rings[best];
        for (var i = 0; i < points.Length; i++) points[i] = new Point(points[i].X + x0, points[i].Y + y0);
        return ContourNodesHelper.ToContour(points, index, -1, false, ContourPointBudget);
    }

    private static double BoxIoU(InstanceCandidate a, InstanceCandidate b)
    {
        var iw = Math.Max(0, Math.Min(a.InputRight, b.InputRight) - Math.Max(a.InputLeft, b.InputLeft));
        var ih = Math.Max(0, Math.Min(a.InputBottom, b.InputBottom) - Math.Max(a.InputTop, b.InputTop));
        var intersection = iw * ih;
        var areaA = (a.InputRight - a.InputLeft) * (a.InputBottom - a.InputTop);
        var areaB = (b.InputRight - b.InputLeft) * (b.InputBottom - b.InputTop);
        return intersection / (areaA + areaB - intersection + 1e-9);
    }

    private sealed record InstanceCandidate(InferenceStats.YoloSegCandidate Cand, double Left, double Top, double Right, double Bottom,
        double InputLeft, double InputTop, double InputRight, double InputBottom);
}

