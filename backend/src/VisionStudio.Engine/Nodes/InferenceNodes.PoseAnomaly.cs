using System.Text.Json;
using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// YOLO26 / YOLOv8 pose ONNX.
/// layout=yolo: raw head [1,4+nc+K*D,N] (typical COCO [1,56,8400]).
/// layout=xyxy: YOLO26 end-to-end NMS-free rows [1,N,6+K*D] (typical [1,300,57] = box+score+class+17*(x,y,conf)).
/// Emits detections, keypoints JSON, and an overlay (boxes + keypoints + optional COCO skeleton).
/// </summary>
public sealed class OnnxPoseNode : IVisionNodeExecutor
{
    public string Type => "inference.pose";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var source = context.RequireImage("image").Mat;
        if (node.GetBool("crop", false))
            throw new InvalidOperationException("Pose with crop=true is unsupported. Set crop=false.");
        using var net = OnnxInferenceHelpers.LoadNet(node);
        var modelPath = OnnxInferenceHelpers.ResolvePath(node);
        var letterbox = node.GetBool("letterbox", true);
        var inputWidth = node.GetInt("inputWidth", 640);
        var inputHeight = node.GetInt("inputHeight", 640);
        if (inputWidth < 1 || inputHeight < 1) throw new InvalidOperationException("inputWidth/inputHeight must be positive.");
        using var input = OnnxInferenceHelpers.PrepareInput(net, source, node, (inputWidth, inputHeight), letterbox).Blob;
        cancellationToken.ThrowIfCancellationRequested();
        using var output = OnnxInferenceHelpers.Forward(net, node.GetString("outputName", string.Empty).Trim(), modelPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var shape = OnnxInferenceHelpers.Shape(output);
        var values = OnnxInferenceHelpers.ReadFloatTensor(output, "pose");
        var layout = node.GetString("layout", "yolo").Trim().ToLowerInvariant();
        if (layout is "yolo26") layout = "yolo";
        if (layout is "yolo26-e2e" or "end2end") layout = "xyxy";
        if (layout is not ("yolo" or "xyxy"))
            throw new InvalidOperationException($"Unsupported pose layout '{layout}'. Supported values are 'yolo' (raw) and 'xyxy' (YOLO26 end-to-end).");
        var numKeypoints = node.GetInt("numKeypoints", 17);
        var keypointDims = node.GetInt("keypointDims", 3);
        if (numKeypoints is < 1 or > 128) throw new InvalidOperationException("numKeypoints must be between 1 and 128.");
        if (keypointDims is < 2 or > 3) throw new InvalidOperationException("keypointDims must be 2 or 3.");
        var threshold = node.GetDouble("confidenceThreshold", 0.25);
        var nmsThreshold = node.GetDouble("nmsThreshold", 0.45);
        var keypointThreshold = node.GetDouble("keypointThreshold", 0.5);
        var maxCount = node.GetInt("maxCount", 100);
        if (maxCount is < 1 or > 1000) throw new InvalidOperationException("maxCount must be between 1 and 1000.");
        if (!double.IsFinite(threshold) || threshold is < 0 or > 1 || !double.IsFinite(nmsThreshold) || nmsThreshold is < 0 or > 1 || !double.IsFinite(keypointThreshold) || keypointThreshold is < 0 or > 1)
            throw new InvalidOperationException("Pose thresholds must be finite values from 0 to 1.");
        var coordinates = node.GetString("coordinates", "pixels").Trim().ToLowerInvariant();
        if (coordinates is not ("normalized" or "pixels"))
            throw new InvalidOperationException($"Unsupported coordinates '{coordinates}'. Supported values are 'normalized' and 'pixels'.");
        var drawSkeleton = node.GetBool("drawSkeleton", true);
        var keypointTopology = node.GetString("keypointTopology", "coco17").Trim().ToLowerInvariant();
        if (keypointTopology is not ("coco17" or "custom"))
            throw new InvalidOperationException("Pose keypointTopology must be coco17 or custom.");
        if (keypointTopology == "custom" && drawSkeleton)
            throw new InvalidOperationException("Pose drawSkeleton is valid only for the coco17 topology; disable it for custom keypoints.");
        if (keypointTopology == "coco17" && numKeypoints != 17)
            throw new InvalidOperationException("Pose coco17 topology requires numKeypoints=17.");

        var tensorOrder = node.GetString("tensorOrder", "auto").Trim().ToLowerInvariant();
        if (tensorOrder is not ("auto" or "channelsfirst" or "channelslast"))
            throw new InvalidOperationException("Pose tensorOrder must be auto, channelsFirst, or channelsLast.");
        InferenceStats.YoloPoseCandidate[] decoded = layout == "yolo"
            ? InferenceStats.DecodeYoloPose(values, shape, numKeypoints, keypointDims, tensorOrder)
            : InferenceStats.DecodeYoloPoseXyxy(values, shape, numKeypoints, keypointDims);

        var mapping = new LetterboxMapping(source.Width, source.Height, inputWidth, inputHeight, letterbox);

        var scored = new List<PoseCandidate>();
        for (var i = 0; i < decoded.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var c = decoded[i];
            if (!double.IsFinite(c.Score) || c.Score < threshold) continue;
            if (!double.IsFinite(c.CenterX) || !double.IsFinite(c.CenterY) || !double.IsFinite(c.Width) || !double.IsFinite(c.Height) || c.Width < 0 || c.Height < 0)
                throw new InvalidOperationException($"Pose row {i} has non-finite or negative box geometry.");
            if (c.ClassId < 0) throw new InvalidOperationException($"Pose row {i} has a negative classId.");
            double x1 = c.CenterX - c.Width / 2, y1 = c.CenterY - c.Height / 2;
            double x2 = c.CenterX + c.Width / 2, y2 = c.CenterY + c.Height / 2;
            if (coordinates == "normalized")
            {
                x1 *= inputWidth; x2 *= inputWidth; y1 *= inputHeight; y2 *= inputHeight;
            }
            var inputLeft = Math.Min(x1, x2);
            var inputTop = Math.Min(y1, y2);
            var inputRight = Math.Max(x1, x2);
            var inputBottom = Math.Max(y1, y2);
            var left = Math.Clamp(mapping.ToSourceX(inputLeft), 0, source.Width);
            var top = Math.Clamp(mapping.ToSourceY(inputTop), 0, source.Height);
            var right = Math.Clamp(mapping.ToSourceX(inputRight), 0, source.Width);
            var bottom = Math.Clamp(mapping.ToSourceY(inputBottom), 0, source.Height);
            if (right <= left || bottom <= top) continue;

            var mappedKpts = new double[c.Keypoints.Length];
            for (var k = 0; k < numKeypoints; k++)
            {
                var baseIdx = k * keypointDims;
                var kx = c.Keypoints[baseIdx];
                var ky = c.Keypoints[baseIdx + 1];
                var kc = keypointDims == 3 ? c.Keypoints[baseIdx + 2] : 1.0;
                if (coordinates == "normalized") { kx *= inputWidth; ky *= inputHeight; }
                mappedKpts[baseIdx] = mapping.ToSourceX(kx);
                mappedKpts[baseIdx + 1] = mapping.ToSourceY(ky);
                if (keypointDims == 3) mappedKpts[baseIdx + 2] = kc;
            }
            // NMS runs on input-space boxes; the clamped source box is only for output.
            scored.Add(new PoseCandidate(left, top, right, bottom, c.Score, c.ClassId, mappedKpts, inputLeft, inputTop, inputRight, inputBottom));
        }

        var applyNms = layout == "yolo";
        var kept = new List<PoseCandidate>();
        var truncated = InferenceNmsCap.Fill(scored.OrderByDescending(x => x.Score), maxCount, kept,
            (existing, candidate) => applyNms && existing.Any(x => x.ClassId == candidate.ClassId && BoxIoU(x, candidate) > nmsThreshold),
            cancellationToken);

        var labels = OnnxInferenceHelpers.ResolveLabels(node);
        var detections = new List<VisionDetection>();
        var posePayload = new List<object>();
        var outOfBoundsKeypointCount = 0;
        for (var i = 0; i < kept.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = kept[i];
            var (left, top, right, bottom, score, classId, kpts) = (item.Left, item.Top, item.Right, item.Bottom, item.Score, item.ClassId, item.Kpts);
            var w = right - left; var h = bottom - top;
            detections.Add(new VisionDetection(i, left, top, w, h, w * h, 0, 0,
                new VisionCircle((left + right) / 2, (top + bottom) / 2, Math.Sqrt(w * w + h * h) / 2),
                new VisionRectangle2D(left, top, w, h), score, classId));
            var points = new List<object>(numKeypoints);
            for (var k = 0; k < numKeypoints; k++)
            {
                var baseIdx = k * keypointDims;
                var confidence = keypointDims == 3 ? kpts[baseIdx + 2] : 1.0;
                var finite = double.IsFinite(kpts[baseIdx]) && double.IsFinite(kpts[baseIdx + 1]) && double.IsFinite(confidence);
                // Separate "the model is confident" from "the pixel is inside the frame":
                // consumers that only filter by confidence would otherwise accept points the
                // overlay deliberately refuses to draw or connect.
                var confidenceVisible = finite && confidence >= keypointThreshold;
                var inBounds = finite && kpts[baseIdx] >= 0 && kpts[baseIdx] < source.Width
                    && kpts[baseIdx + 1] >= 0 && kpts[baseIdx + 1] < source.Height;
                if (finite && !inBounds) outOfBoundsKeypointCount++;
                points.Add(new
                {
                    index = k,
                    x = finite ? kpts[baseIdx] : (double?)null,
                    y = finite ? kpts[baseIdx + 1] : (double?)null,
                    conf = double.IsFinite(confidence) ? confidence : (double?)null,
                    confidenceVisible,
                    inBounds,
                    visible = confidenceVisible && inBounds,
                    // Legacy alias: previously valid == confidence-visible.
                    valid = confidenceVisible,
                    threshold = keypointThreshold
                });
            }
            posePayload.Add(new { index = i, classId, label = labels.Length > classId ? labels[classId] : $"class_{classId}", score, x1 = left, y1 = top, x2 = right, y2 = bottom, keypoints = points });
        }

        var overlay = BuildPoseOverlay(source, kept, numKeypoints, keypointDims, keypointThreshold, drawSkeleton);
        var diagnostics = CoordinateValidation.Diagnostics(Type,
            ("layout", layout), ("tensorOrder", tensorOrder), ("letterbox", letterbox),
            ("letterboxScaleX", mapping.ScaleX), ("letterboxScaleY", mapping.ScaleY),
            ("letterboxPadX", mapping.PadX), ("letterboxPadY", mapping.PadY),
            ("nmsApplied", applyNms), ("numKeypoints", numKeypoints), ("keypointDims", keypointDims),
            ("keypointTopology", keypointTopology), ("keypointThreshold", keypointThreshold),
            ("coordinates", coordinates), ("outputShape", shape), ("count", detections.Count),
            ("truncated", truncated), ("outOfBoundsKeypointCount", outOfBoundsKeypointCount));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["detections"] = VisionValue.Detections(detections.ToArray()),
                ["count"] = VisionValue.Integer(detections.Count),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["keypoints"] = VisionValue.String(JsonSerializer.Serialize(posePayload)),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlay)),
                ["diagnostics"] = VisionValue.String(diagnostics),
                ["result"] = VisionValue.String(JsonSerializer.Serialize(new { count = detections.Count, layout, tensorOrder, numKeypoints, keypointDims, keypointTopology, keypointThreshold, coordinates, outputShape = shape, nmsApplied = applyNms, outOfBoundsKeypointCount, poses = posePayload }))
            },
            new Dictionary<string, object?> { ["count"] = detections.Count, ["layout"] = layout, ["tensorOrder"] = tensorOrder, ["letterbox"] = letterbox, ["nmsApplied"] = applyNms, ["numKeypoints"] = numKeypoints, ["keypointDims"] = keypointDims, ["keypointTopology"] = keypointTopology, ["keypointThreshold"] = keypointThreshold, ["coordinates"] = coordinates, ["outOfBoundsKeypointCount"] = outOfBoundsKeypointCount, ["outputShape"] = shape, ["diagnostics"] = diagnostics }));
    }

    private static double BoxIoU(PoseCandidate a, PoseCandidate b)
    {
        var iw = Math.Max(0, Math.Min(a.InputRight, b.InputRight) - Math.Max(a.InputLeft, b.InputLeft));
        var ih = Math.Max(0, Math.Min(a.InputBottom, b.InputBottom) - Math.Max(a.InputTop, b.InputTop));
        var intersection = iw * ih;
        var areaA = (a.InputRight - a.InputLeft) * (a.InputBottom - a.InputTop);
        var areaB = (b.InputRight - b.InputLeft) * (b.InputBottom - b.InputTop);
        return intersection / (areaA + areaB - intersection + 1e-9);
    }

    internal sealed record PoseCandidate(double Left, double Top, double Right, double Bottom, double Score, int ClassId, double[] Kpts,
        double InputLeft, double InputTop, double InputRight, double InputBottom);

    internal static Mat BuildPoseOverlay(
        Mat source,
        IReadOnlyList<PoseCandidate> poses,
        int numKeypoints, int keypointDims, double keypointThreshold, bool drawSkeleton)
    {
        var overlay = new Mat();
        try
        {
            if (source.Channels() == 1) JLVisionOperators.CvtColor(source, overlay, ColorConversionCodes.GRAY2BGR);
            else if (source.Channels() == 3) source.CopyTo(overlay);
            else if (source.Channels() == 4) JLVisionOperators.CvtColor(source, overlay, ColorConversionCodes.BGRA2BGR);
            else throw new InvalidOperationException($"Pose overlay supports 1, 3, or 4 channel images; received {source.Channels()}.");

            foreach (var pose in poses)
            {
                var color = InferenceStats.SegmentationColorBgr(pose.ClassId + 1);
                var scalar = new Scalar(color.B, color.G, color.R);
                Cv2.Rectangle(overlay,
                    new Point((int)Math.Round(pose.Left), (int)Math.Round(pose.Top)),
                    new Point((int)Math.Round(pose.Right), (int)Math.Round(pose.Bottom)),
                    scalar, 2, LineTypes.AntiAlias);

                Point?[] pts = new Point?[numKeypoints];
                for (var k = 0; k < numKeypoints; k++)
                {
                    var baseIdx = k * keypointDims;
                    var conf = keypointDims == 3 ? pose.Kpts[baseIdx + 2] : 1.0;
                    if (conf < keypointThreshold || !double.IsFinite(pose.Kpts[baseIdx]) || !double.IsFinite(pose.Kpts[baseIdx + 1])) continue;
                    var pt = new Point((int)Math.Round(pose.Kpts[baseIdx]), (int)Math.Round(pose.Kpts[baseIdx + 1]));
                    // Out-of-frame keypoints are never drawn or connected: OpenCV would clip
                    // them silently and a bone to a clipped point draws a bogus edge.
                    if (pt.X < 0 || pt.Y < 0 || pt.X >= source.Width || pt.Y >= source.Height) continue;
                    pts[k] = pt;
                    Cv2.Circle(overlay, pt, 3, scalar, -1, LineTypes.AntiAlias);
                }

                if (drawSkeleton && numKeypoints == 17)
                {
                    foreach (var (a, b) in InferenceStats.Coco17Skeleton)
                    {
                        if (a >= numKeypoints || b >= numKeypoints) continue;
                        if (pts[a] is not { } pa || pts[b] is not { } pb) continue;
                        Cv2.Line(overlay, pa, pb, scalar, 2, LineTypes.AntiAlias);
                    }
                }
            }
            return overlay;
        }
        catch { overlay.Dispose(); throw; }
    }
}

/// <summary>
/// Runs an ONNX anomaly head. Scalar outputs keep the historical score behaviour;
/// spatial outputs ([1,1,H,W] or [1,H,W], HALCON DL Anomaly style) additionally emit a
/// normalized heatmap image, peak location in source pixels and anomalous-area fraction.
/// </summary>
public sealed class OnnxAnomalyNode : IVisionNodeExecutor
{
    public string Type => "inference.anomaly";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var source = context.RequireImage("image").Mat;
        if (node.GetBool("crop", false))
            throw new InvalidOperationException("Anomaly inference with crop=true is unsupported because map and peak coordinates cannot be mapped through the center crop. Set crop=false.");
        using var net = OnnxInferenceHelpers.LoadNet(node);
        var modelPath = OnnxInferenceHelpers.ResolvePath(node);
        var threshold = node.GetDouble("threshold", 0.5);
        if (!double.IsFinite(threshold)) throw new InvalidOperationException("Anomaly threshold must be finite.");
        var mapThreshold = node.GetDouble("mapThreshold", 0.5);
        if (!double.IsFinite(mapThreshold)) throw new InvalidOperationException("Anomaly mapThreshold must be finite.");
        var useSeparateMapThreshold = node.GetBool("useSeparateMapThreshold", false);
        var thresholdMode = node.GetString("thresholdMode", "manual").Trim().ToLowerInvariant();
        if (thresholdMode is not ("manual" or "otsu")) throw new InvalidOperationException("Anomaly thresholdMode must be manual or otsu.");
        var mapLayout = node.GetString("mapLayout", "auto").Trim().ToLowerInvariant();
        if (mapLayout is not ("auto" or "channelsfirst" or "channelslast"))
            throw new InvalidOperationException("Anomaly mapLayout must be auto, channelsFirst, or channelsLast.");
        var minMapRange = node.GetDouble("minMapRange", 1e-6);
        if (!double.IsFinite(minMapRange) || minMapRange < 0)
            throw new InvalidOperationException("Anomaly minMapRange must be a finite value >= 0.");
        var minAnomalyAreaFraction = node.GetDouble("minAnomalyAreaFraction", 0);
        if (!double.IsFinite(minAnomalyAreaFraction) || minAnomalyAreaFraction is < 0 or > 1)
            throw new InvalidOperationException("Anomaly minAnomalyAreaFraction must be a finite value from 0 to 1.");
        var scoreMargin = node.GetDouble("scoreMargin", 0);
        if (!double.IsFinite(scoreMargin) || scoreMargin < 0)
            throw new InvalidOperationException("Anomaly scoreMargin must be a finite value >= 0.");

        var scoreOutputName = node.GetString("scoreOutputName", string.Empty).Trim();
        var mapOutputName = node.GetString("mapOutputName", string.Empty).Trim();
        if (scoreOutputName.Length > 0 && mapOutputName.Length > 0 && scoreOutputName.Equals(mapOutputName, StringComparison.Ordinal))
            throw new InvalidOperationException("Anomaly scoreOutputName and mapOutputName must refer to different ONNX outputs.");
        var explicitNames = new[] { scoreOutputName, mapOutputName }.Where(x => x.Length > 0).ToArray();
        var legacyOutputName = node.GetString("outputName", string.Empty).Trim();
        var requested = explicitNames.Length > 0 ? explicitNames : string.IsNullOrEmpty(legacyOutputName) ? null : [legacyOutputName];
        var outputContract = ValidateAnomalyMetadata(net, requested, scoreOutputName, mapOutputName, mapLayout);
        var letterbox = node.GetBool("letterbox", false);
        var (preparedInput, _, preparedWidth, preparedHeight) = OnnxInferenceHelpers.PrepareInput(net, source, node);
        using var input = preparedInput;
        cancellationToken.ThrowIfCancellationRequested();
        var outputs = OnnxInferenceHelpers.ForwardOutputs(net, requested, modelPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        OnnxOutputTensor? scoreTensor = null;
        OnnxOutputTensor? mapTensor = null;
        if (explicitNames.Length > 0)
        {
            if (scoreOutputName.Length > 0) scoreTensor = outputs[Array.IndexOf(explicitNames, scoreOutputName)];
            if (mapOutputName.Length > 0) mapTensor = outputs[Array.IndexOf(explicitNames, mapOutputName)];
        }
        else
        {
            var (scoreIndex, mapIndex) = InferenceStats.SelectAnomalyOutputs(outputs.Select(output => (IReadOnlyList<int>)output.Dimensions).ToArray());
            if (scoreIndex >= 0) scoreTensor = outputs[scoreIndex];
            if (mapIndex >= 0) mapTensor = outputs[mapIndex];
        }

        double? scalarScore = null;
        int[]? scoreShape = null;
        if (scoreTensor is not null)
        {
            scoreShape = scoreTensor.Dimensions;
            if (!IsScalarOutput(scoreShape))
                throw new InvalidOperationException($"Anomaly score output must contain exactly one value; received [{string.Join(',', scoreShape)}]. Use mapOutputName for a spatial output.");
            scalarScore = OnnxInferenceHelpers.ReadFloatTensor(scoreTensor, "anomaly score")[0];
        }

        Mat? heatmap = null;
        double? mapPeak = null, mapMean = null, mapMin = null, mapMax = null;
        double? peakX = null, peakY = null, areaFraction = null, suggestedThreshold = null;
        int[]? mapShape = null;
        double? effectiveMapThreshold = null;
        int? mapContentWidth = null, mapContentHeight = null, mapPaddingX = null, mapPaddingY = null;
        var mapFlat = false;
        if (mapTensor is not null)
        {
            mapShape = mapTensor.Dimensions;
            var mapDims = ReadMapDimensions(mapShape, mapLayout);
            var mapWidth = mapDims.Width; var mapHeight = mapDims.Height;
            var mapValues = OnnxInferenceHelpers.ReadFloatTensor(mapTensor, "anomaly map");
            if (mapValues.Length != mapWidth * mapHeight) throw new InvalidOperationException("Anomaly map element count does not match its shape.");
            var (analysisValues, contentWidth, contentHeight, padX, padY, mapMapping) =
                CropLetterboxMap(mapValues, mapWidth, mapHeight, source.Width, source.Height, preparedWidth, preparedHeight, letterbox, cancellationToken);
            mapContentWidth = contentWidth; mapContentHeight = contentHeight;
            mapPaddingX = padX; mapPaddingY = padY;
            suggestedThreshold = InferenceStats.OtsuThreshold(analysisValues);
            effectiveMapThreshold = thresholdMode == "otsu"
                ? suggestedThreshold
                : useSeparateMapThreshold ? mapThreshold : threshold;
            var stat = InferenceStats.AnomalyMap(analysisValues, contentWidth, contentHeight, effectiveMapThreshold.Value, minMapRange);
            mapFlat = stat.IsFlat;
            mapPeak = stat.Peak; mapMean = stat.Mean; mapMin = stat.Min; mapMax = stat.Max;
            // Peak cells are reported at their centre so the inverse mapping is not biased by half a cell.
            peakX = mapMapping is { } mapping
                ? mapping.ToSourceX(padX + stat.PeakX + 0.5)
                : (stat.PeakX + 0.5) * source.Width / contentWidth;
            peakY = mapMapping is { } mappingY
                ? mappingY.ToSourceY(padY + stat.PeakY + 0.5)
                : (stat.PeakY + 0.5) * source.Height / contentHeight;
            areaFraction = stat.AreaFraction;
            var normalized = InferenceStats.NormalizeMap(analysisValues);
            using var mapMat = new Mat(contentHeight, contentWidth, MatType.CV_8UC1);
            mapMat.SetArray(normalized);
            heatmap = new Mat();
            try { JLVisionOperators.Resize(mapMat, heatmap, new Size(source.Width, source.Height), 0, 0, InterpolationFlags.Linear); }
            catch { heatmap.Dispose(); heatmap = null; throw; }
        }

        if (scalarScore is null && mapPeak is null)
            throw new InvalidOperationException("Anomaly model outputs must include a scalar score, an anomaly map, or both.");
        var score = scalarScore ?? mapPeak!.Value;
        var scoreThresholdApplied = threshold + scoreMargin;
        var areaGateFailed = false;
        bool isAnomaly;
        if (scalarScore is { } imageScore)
            isAnomaly = imageScore >= scoreThresholdApplied;
        else
        {
            // Otsu on a flat map is not a valid operating point; per-frame Otsu is a calibration aid.
            areaGateFailed = minAnomalyAreaFraction > 0 && (areaFraction ?? 0) < minAnomalyAreaFraction;
            isAnomaly = mapPeak!.Value >= effectiveMapThreshold!.Value
                && !areaGateFailed
                && !(mapFlat && thresholdMode == "otsu");
        }
        var outputShape = explicitNames.Length == 0 ? scoreShape ?? mapShape : null;
        var legacyThreshold = scalarScore is null ? effectiveMapThreshold ?? threshold : threshold;
        var decisionSource = scalarScore is null ? "mapPeak" : "score";
        var thresholdSource = thresholdMode == "otsu" ? "otsu-per-frame" : "manual";
        var thresholdCalibrationOnly = thresholdMode == "otsu";
        var json = JsonSerializer.Serialize(new
        {
            score,
            scoreSource = scalarScore is null ? "mapPeak" : "scalarOutput",
            decisionSource,
            outputContract,
            isAnomaly,
            areaGateFailed,
            mapFlat,
            threshold = legacyThreshold,
            scoreThreshold = threshold,
            scoreMargin,
            scoreThresholdApplied,
            mapThreshold = effectiveMapThreshold,
            thresholdMode,
            thresholdSource,
            thresholdCalibrationOnly,
            thresholdUnit = "model-score",
            scoreCalibration = "raw-model-score",
            mapThresholdUnit = "map-value",
            useSeparateMapThreshold,
            mapLayout,
            scoreOutputName = scoreOutputName.Length > 0 ? scoreOutputName : null,
            mapOutputName = mapOutputName.Length > 0 ? mapOutputName : null,
            scoreOutputShape = scoreShape,
            mapOutputShape = mapShape,
            mapPeak,
            mapMean,
            mapMin,
            mapMax,
            mean = mapMean,
            min = mapMin,
            max = mapMax,
            suggestedThreshold,
            peakX,
            peakY,
            peakPositionUnit = "cell-center",
            peakGrid = "map-cell",
            mapContentWidth,
            mapContentHeight,
            mapPaddingX,
            mapPaddingY,
            areaFraction,
            minMapRange,
            minAnomalyAreaFraction,
            outputShape
        });
        var values = new Dictionary<string, VisionValue>
        {
            ["score"] = VisionValue.Double(score),
            ["isAnomaly"] = VisionValue.Boolean(isAnomaly),
            ["decisionSource"] = VisionValue.String(decisionSource),
            ["result"] = VisionValue.String(json)
        };
        if (heatmap is not null) values["heatmap"] = VisionValue.Image(VisionImage.Own(heatmap));
        if (mapPeak is { } peak) values["mapPeak"] = VisionValue.Double(peak);
        if (mapMean is { } mean) values["mapMean"] = VisionValue.Double(mean);
        if (mapMin is { } min) values["mapMin"] = VisionValue.Double(min);
        if (mapMax is { } max) values["mapMax"] = VisionValue.Double(max);
        if (peakX is { } x) values["peakX"] = VisionValue.Double(x);
        if (peakY is { } y) values["peakY"] = VisionValue.Double(y);
        if (areaFraction is { } fraction) values["areaFraction"] = VisionValue.Double(fraction);
        if (suggestedThreshold is { } suggested) values["suggestedThreshold"] = VisionValue.Double(suggested);
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("outputContract", outputContract), ("decisionSource", decisionSource),
            ("scoreOutputShape", scoreShape), ("mapOutputShape", mapShape), ("mapLayout", mapLayout),
            ("thresholdUnit", "model-score"), ("scoreCalibration", "raw-model-score"), ("thresholdMode", thresholdMode),
            ("thresholdSource", thresholdSource), ("thresholdCalibrationOnly", thresholdCalibrationOnly),
            ("scoreThreshold", threshold), ("scoreMargin", scoreMargin), ("scoreThresholdApplied", scoreThresholdApplied),
            ("mapThreshold", effectiveMapThreshold), ("isAnomaly", isAnomaly), ("areaGateFailed", areaGateFailed),
            ("mapFlat", mapFlat), ("mapContentWidth", mapContentWidth), ("mapContentHeight", mapContentHeight),
            ("mapPaddingX", mapPaddingX), ("mapPaddingY", mapPaddingY),
            ("peakPositionUnit", "cell-center"), ("peakX", peakX), ("peakY", peakY),
            ("letterbox", letterbox), ("areaFraction", areaFraction));
        values["diagnostics"] = VisionValue.String(diagnostics);

        return ValueTask.FromResult(new NodeExecutorResult(values,
            new Dictionary<string, object?>
            {
                ["score"] = score, ["scoreSource"] = scalarScore is null ? "mapPeak" : "scalarOutput", ["decisionSource"] = decisionSource,
                ["outputContract"] = outputContract, ["thresholdUnit"] = "model-score", ["scoreCalibration"] = "raw-model-score", ["threshold"] = legacyThreshold,
                ["scoreThreshold"] = threshold, ["scoreMargin"] = scoreMargin, ["scoreThresholdApplied"] = scoreThresholdApplied,
                ["mean"] = mapMean, ["min"] = mapMin, ["max"] = mapMax,
                ["mapThreshold"] = effectiveMapThreshold, ["useSeparateMapThreshold"] = useSeparateMapThreshold, ["thresholdMode"] = thresholdMode,
                ["thresholdSource"] = thresholdSource, ["thresholdCalibrationOnly"] = thresholdCalibrationOnly,
                ["mapLayout"] = mapLayout, ["isAnomaly"] = isAnomaly, ["areaGateFailed"] = areaGateFailed, ["mapFlat"] = mapFlat,
                ["letterbox"] = letterbox, ["mapContentWidth"] = mapContentWidth, ["mapContentHeight"] = mapContentHeight,
                ["mapPaddingX"] = mapPaddingX, ["mapPaddingY"] = mapPaddingY,
                ["scoreOutputName"] = scoreOutputName, ["mapOutputName"] = mapOutputName, ["scoreOutputShape"] = scoreShape,
                ["mapOutputShape"] = mapShape, ["mapPeak"] = mapPeak, ["mapMean"] = mapMean, ["mapMin"] = mapMin,
                ["mapMax"] = mapMax, ["suggestedThreshold"] = suggestedThreshold, ["peakX"] = peakX,
                ["peakY"] = peakY, ["peakPositionUnit"] = "cell-center", ["areaFraction"] = areaFraction,
                ["minMapRange"] = minMapRange, ["minAnomalyAreaFraction"] = minAnomalyAreaFraction,
                ["outputShape"] = outputShape, ["diagnostics"] = diagnostics
            }));
    }

    /// <summary>
    /// Remove letterbox padding from an anomaly map before statistics. Returns the cropped values,
    /// their size, the padding offset and the source→map mapping used to restore peak coordinates.
    /// Non-letterboxed maps are returned unchanged.
    /// </summary>
    internal static (float[] Values, int Width, int Height, int PadX, int PadY, LetterboxMapping? Mapping) CropLetterboxMap(
        float[] values, int width, int height, int sourceWidth, int sourceHeight, int inputWidth, int inputHeight,
        bool letterbox, CancellationToken cancellationToken)
    {
        if (values.Length != width * height) throw new InvalidOperationException("Anomaly map element count does not match its shape.");
        if (!letterbox) return (values, width, height, 0, 0, null);
        var mapping = OnnxInferenceHelpers.ResolveLetterboxMapMapping(sourceWidth, sourceHeight, width, height, inputWidth, inputHeight);
        var scale = Math.Min((double)width / sourceWidth, (double)height / sourceHeight);
        var contentWidth = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        var contentHeight = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        var padX = (width - contentWidth) / 2;
        var padY = (height - contentHeight) / 2;
        if (padX < 0 || padY < 0 || padX + contentWidth > width || padY + contentHeight > height)
            throw new InvalidOperationException("Anomaly map letterbox crop is outside the map bounds.");
        var cropped = new float[contentWidth * contentHeight];
        for (var y = 0; y < contentHeight; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Array.Copy(values, (padY + y) * width + padX, cropped, y * contentWidth, contentWidth);
        }
        return (cropped, contentWidth, contentHeight, padX, padY, mapping);
    }

    private static string ValidateAnomalyMetadata(OnnxModelSession net, string[]? requested, string scoreOutputName, string mapOutputName, string mapLayout)
    {
        var metadata = net.Session.OutputMetadata;
        if (metadata.Count == 0) throw new InvalidOperationException("Anomaly model exposes no outputs.");
        var names = requested ?? metadata.Keys.ToArray();
        if (names.Length is < 1 or > 2)
            throw new InvalidOperationException($"Anomaly output contract requires one score output, one map output, or one of each; received {names.Length} outputs.");
        var scoreCount = 0; var mapCount = 0;
        foreach (var name in names)
        {
            if (!metadata.TryGetValue(name, out var output))
                throw new InvalidOperationException($"Anomaly output '{name}' is not exposed by the model.");
            var shape = output.Dimensions;
            var isScore = name == scoreOutputName || (scoreOutputName.Length == 0 && mapOutputName.Length == 0 && IsScalarOutput(shape));
            var isMap = name == mapOutputName || (scoreOutputName.Length == 0 && mapOutputName.Length == 0 && !isScore);
            if (isScore)
            {
                if (!IsScalarOutput(shape))
                    throw new InvalidOperationException($"Anomaly score output '{name}' must contain exactly one value; received [{string.Join(',', shape)}].");
                scoreCount++;
            }
            else if (isMap)
            {
                try { _ = ReadMapDimensions(shape, mapLayout); }
                catch (InvalidOperationException ex) { throw new InvalidOperationException($"Anomaly map output '{name}' has an invalid shape: {ex.Message}"); }
                mapCount++;
            }
            else
            {
                throw new InvalidOperationException($"Anomaly output '{name}' cannot be classified as a scalar score or spatial map.");
            }
        }
        if (scoreCount > 1 || mapCount > 1 || scoreCount + mapCount == 0)
            throw new InvalidOperationException($"Anomaly output contract is ambiguous: scoreCount={scoreCount}, mapCount={mapCount}.");
        return (scoreCount, mapCount) switch
        {
            (1, 0) => "scoreOnly",
            (0, 1) => "mapOnly",
            (1, 1) => "scoreAndMap",
            _ => "invalid"
        };
    }

    private static bool IsScalarOutput(IReadOnlyList<int> shape) =>
        shape.Count == 0 || shape[0] == 1 && shape.Aggregate(1L, (product, dimension) => product * dimension) == 1;

    private static (int Width, int Height) ReadMapDimensions(IReadOnlyList<int> shape, string mapLayout)
    {
        if (shape.Count == 4 && shape[0] == 1)
        {
            var channelsFirst = shape[1] == 1 && shape[2] > 0 && shape[3] > 0;
            var channelsLast = shape[1] > 0 && shape[2] > 0 && shape[3] == 1;
            if (mapLayout == "channelsfirst" && channelsFirst) return (shape[3], shape[2]);
            if (mapLayout == "channelslast" && channelsLast) return (shape[2], shape[1]);
            if (mapLayout == "auto")
            {
                if (channelsFirst && channelsLast)
                    throw new InvalidOperationException("Anomaly map layout is ambiguous for this 4D shape; set mapLayout to channelsFirst or channelsLast.");
                if (channelsFirst) return (shape[3], shape[2]);
                if (channelsLast) return (shape[2], shape[1]);
            }
        }
        if (shape.Count == 3)
        {
            var channelsFirst = shape[0] == 1 && shape[1] > 0 && shape[2] > 0;
            var channelsLast = shape[0] > 0 && shape[1] > 0 && shape[2] == 1;
            if (mapLayout == "channelsfirst" && channelsFirst) return (shape[2], shape[1]);
            if (mapLayout == "channelslast" && channelsLast) return (shape[1], shape[0]);
            if (mapLayout == "auto")
            {
                if (channelsFirst && channelsLast)
                    throw new InvalidOperationException("Anomaly map layout is ambiguous for this 3D shape; set mapLayout to channelsFirst or channelsLast.");
                if (channelsFirst) return (shape[2], shape[1]);
                if (channelsLast) return (shape[1], shape[0]);
            }
        }
        if (shape.Count == 2 && shape[0] > 0 && shape[1] > 0)
            return (shape[1], shape[0]);
        throw new InvalidOperationException($"Anomaly map must have shape [1,1,H,W], [1,H,W], [H,W], channels-last [1,H,W,1], or [H,W,1]; received [{string.Join(',', shape)}] for mapLayout={mapLayout}.");
    }
}
