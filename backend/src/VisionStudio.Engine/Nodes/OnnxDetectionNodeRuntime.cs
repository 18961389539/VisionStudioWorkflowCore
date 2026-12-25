using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// <c>inference.detection</c> 的执行体：预处理配置/增强 → 模型/输入校验 → ROI/滑窗推理 → 解码 →
/// 置信度/面积过滤 → NMS 变体 → 排序 → 数量/间距门限 → 结构化结果与诊断。
/// 节点类本身只保留类型声明并委托到这里，避免 InferenceNodes.cs 继续膨胀。
/// </summary>
internal static class OnnxDetectionNodeRuntime
{
    private const string NodeType = "inference.detection";
    private const int MaxTileWindows = 1024;

    public static async ValueTask<NodeExecutorResult> ExecuteAsync(NodeDefinition node, NodeExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(NodeType + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var source = context.RequireImage("image").Mat;
        if (node.GetBool("crop", false))
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                "Detection with crop=true is unsupported because detection coordinates cannot be mapped through the center crop. Set crop=false.");

        // ---- 配置校验（都在加载模型前完成，避免坏参数触发昂贵的会话缓存操作）----
        var layout = node.GetString("layout", "xyxy").Trim().ToLowerInvariant();
        if (layout is not ("xyxy" or "yolo" or "yolov5"))
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout,
                $"Unsupported detection layout '{layout}'. Supported values are 'xyxy', 'yolo' and 'yolov5'.");
        var tensorOrder = node.GetString("tensorOrder", "auto").Trim().ToLowerInvariant();
        if (tensorOrder is not ("auto" or "channelsfirst" or "channelslast"))
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout, "Detection tensorOrder must be auto, channelsFirst, or channelsLast.");
        if (layout == "xyxy" && tensorOrder != "auto")
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout, "Detection tensorOrder is only valid for raw yolo/yolov5 layouts; use auto for xyxy rows.");
        var coordinates = node.GetString("coordinates", "normalized").Trim().ToLowerInvariant();
        if (coordinates is not ("normalized" or "pixels"))
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout,
                $"Unsupported detection coordinates '{coordinates}'. Supported values are 'normalized' and 'pixels'.");
        var inputLayout = node.GetString("inputLayout", "nchw").Trim().ToLowerInvariant();
        if (inputLayout is not ("nchw" or "nhwc"))
            throw DetectionReasons.Error(DetectionReasons.UnsupportedLayout, $"Detection inputLayout must be nchw or nhwc; received '{inputLayout}'.");
        var letterbox = node.GetBool("letterbox", false);
        var swapRB = node.GetBool("swapRB", false);
        var padValue = node.GetDouble("padValue", 114);
        if (!double.IsFinite(padValue) || padValue is < 0 or > 255)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection padValue must be a finite number within [0,255].");
        var inputWidth = node.GetInt("inputWidth", 224);
        var inputHeight = node.GetInt("inputHeight", 224);
        if (inputWidth is < 1 or > 4096 || inputHeight is < 1 or > 4096)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection inputWidth/inputHeight must be between 1 and 4096.");

        var threshold = node.GetDouble("confidenceThreshold", 0.25);
        var nmsThreshold = node.GetDouble("nmsThreshold", 0.45);
        if (!double.IsFinite(threshold) || threshold is < 0 or > 1 || !double.IsFinite(nmsThreshold) || nmsThreshold is < 0 or > 1)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection confidenceThreshold and nmsThreshold must be finite values from 0 to 1.");
        var maxCount = node.GetInt("maxCount", 100);
        if (maxCount is < 1 or > 1000) throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection maxCount must be between 1 and 1000.");
        var nmsMode = node.GetString("nmsMode", "auto").Trim().ToLowerInvariant();
        if (nmsMode is not ("auto" or "on" or "off"))
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection nmsMode must be auto, on, or off.");
        var nmsVariant = node.GetString("nmsVariant", "greedy").Trim().ToLowerInvariant();
        if (nmsVariant is not ("greedy" or "soft" or "diou" or "ciou"))
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection nmsVariant must be greedy, soft, diou, or ciou.");
        var nmsClassAgnostic = node.GetBool("nmsClassAgnostic", false);
        var softNmsSigma = node.GetDouble("softNmsSigma", 0.5);
        if (!double.IsFinite(softNmsSigma) || softNmsSigma <= 0 || softNmsSigma > 100)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection softNmsSigma must be a finite number greater than 0.");
        var minAreaPx = node.GetDouble("minAreaPx", 0);
        var maxAreaPx = node.GetDouble("maxAreaPx", 0);
        if (!double.IsFinite(minAreaPx) || minAreaPx < 0 || !double.IsFinite(maxAreaPx) || maxAreaPx < 0)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection minAreaPx and maxAreaPx must be finite non-negative numbers.");
        if (maxAreaPx > 0 && minAreaPx > maxAreaPx)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection minAreaPx must not exceed maxAreaPx.");
        var minSpacingPx = node.GetDouble("minSpacingPx", 0);
        if (!double.IsFinite(minSpacingPx) || minSpacingPx < 0)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection minSpacingPx must be a finite non-negative number.");
        var minDetectionCount = node.GetInt("minDetectionCount", 0);
        if (minDetectionCount is < 0 or > 1000)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection minDetectionCount must be between 0 and 1000.");
        var sortBy = node.GetString("sortBy", "score").Trim().ToLowerInvariant();
        if (sortBy is not ("score" or "area" or "centerx" or "centery" or "classid"))
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection sortBy must be score, area, centerX, centerY, or classId.");
        var sortDirection = node.GetString("sortDirection", "desc").Trim().ToLowerInvariant();
        if (sortDirection is not ("asc" or "desc"))
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection sortDirection must be asc or desc.");
        var applyNms = nmsMode switch { "on" => true, "off" => false, _ => layout is "yolo" or "yolov5" };
        var maxCandidates = ProtocolFraming.RequireRange(node.GetInt("maxCandidates", 20_000), 100, 1_000_000, "inference.detection maxCandidates");

        // ---- P1 运行时可观测性与预处理选项 ----
        var executionProvider = node.GetString("executionProvider", "cpu").Trim().ToLowerInvariant();
        if (executionProvider is not ("auto" or "cpu" or "cuda" or "dml"))
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection executionProvider must be auto, cpu, cuda, or dml.");
        var inferenceTimeoutMs = node.GetInt("inferenceTimeoutMs", 0);
        if (inferenceTimeoutMs is < 0 or > 600_000)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection inferenceTimeoutMs must be between 0 and 600000.");
        var enhance = node.GetString("enhance", "none").Trim().ToLowerInvariant();
        if (enhance is not ("none" or "gamma" or "clahe" or "autocontrast" or "sharpen"))
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection enhance must be none, gamma, clahe, autoContrast, or sharpen.");
        var enhanceGamma = node.GetDouble("enhanceGamma", 1.0);
        if (!double.IsFinite(enhanceGamma) || enhanceGamma is < 0.1 or > 5)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection enhanceGamma must be within [0.1,5].");
        var calibrator = OnnxConfidenceCalibrator.FromNode(node);
        var confidenceTemperature = calibrator.Temperature;
        var activationMode = OnnxInferenceHelpers.NormalizeActivationMode(node.GetString("activation", "none"));
        if (activationMode == "softmax")
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection activation must be none or sigmoid.");
        var uncertainThreshold = node.GetDouble("uncertainThreshold", 0);
        if (!double.IsFinite(uncertainThreshold) || uncertainThreshold is < 0 or > 1)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection uncertainThreshold must be within [0,1].");
        var qualityDiagnostics = node.GetBool("qualityDiagnostics", false);
        var tileSize = node.GetInt("tileSize", 0);
        if (tileSize is < 0 or > 4096)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection tileSize must be between 0 and 4096 (0=off).");
        var tileOverlap = node.GetDouble("tileOverlap", 0.2);
        if (!double.IsFinite(tileOverlap) || tileOverlap is < 0 or > 0.9)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection tileOverlap must be within [0,0.9].");
        object? userMetadata = null;
        var metadataText = node.GetString("modelMetadataJson", string.Empty).Trim();
        if (metadataText.Length > 0)
        {
            try
            {
                using var metadataDocument = JsonDocument.Parse(metadataText);
                if (metadataDocument.RootElement.ValueKind != JsonValueKind.Object)
                    throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection modelMetadataJson must be a JSON object.");
                userMetadata = metadataDocument.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw DetectionReasons.Error(DetectionReasons.InvalidParameters, $"Detection modelMetadataJson is not valid JSON: {ex.Message}");
            }
        }

        if (source.Empty()) throw DetectionReasons.Error(DetectionReasons.InvalidImage, "Detection requires a non-empty image.");
        if (source.Depth() != MatType.CV_8U) throw DetectionReasons.Error(DetectionReasons.InvalidImage, "Detection inference requires byte pixels.");
        if (source.Channels() is not (1 or 3 or 4))
            throw DetectionReasons.Error(DetectionReasons.InvalidImage, "Detection inference supports 1, 3, or 4 channel images.");
        var labels = OnnxInferenceHelpers.ResolveLabels(node);
        var rules = DetectionRules.Parse(node.GetString("classRules", string.Empty), labels);

        // ---- ROI（内部参数，画布资产）与滑窗布局 ----
        var (roiX, roiY, roiWidth, roiHeight, roiActive) = ResolveRoi(node.GetRoi(), source.Width, source.Height);
        var windows = BuildWindows(roiWidth, roiHeight, tileSize, tileOverlap);
        var tileMode = windows.Count > 1;
        using var roiMat = roiActive ? new Mat(source, new Rect(roiX, roiY, roiWidth, roiHeight)) : null;
        var baseMat = roiMat ?? source;
        using var enhanced = DetectionPreprocess.Enhance(baseMat, enhance, enhanceGamma);
        var analysisMat = enhanced ?? baseMat;

        // ---- 模型加载与输入校验 ----
        using var net = OnnxInferenceHelpers.LoadNet(node, executionProvider);
        var modelPath = OnnxInferenceHelpers.ResolvePath(node);
        var modelIdentity = OnnxInferenceHelpers.ResolveModelIdentity(node, net);
        ValidateModelInput(net, inputWidth, inputHeight, inputLayout);
        var preprocessingContract = $"layout={layout};tensorOrder={tensorOrder};coordinates={coordinates};letterbox={letterbox};inputLayout={inputLayout};padValue={padValue};crop=false;enhance={enhance};roi={roiX},{roiY},{roiWidth},{roiHeight}";
        var outputName = node.GetString("outputName", string.Empty).Trim();

        float[]? primaryRawValues = null;
        Task<OnnxShadowComparison>? shadowTask = OnnxInferenceHelpers.IsShadowEnabled(node)
            ? OnnxInferenceHelpers.StartShadowRunAsync(
                node,
                analysisMat,
                (_, outputs) =>
                {
                    if (outputs.Length == 0) return (null, null);
                    var raw = OnnxInferenceHelpers.ReadFloatTensor(outputs[0], "shadow detection");
                    return (null, raw);
                },
                primaryTotalMs: 0,
                primaryConfidence: null,
                primaryRawValues: null,
                cancellationToken)
            : null;

        var candidates = new List<DetectionBox>();
        var decodedCandidates = 0;
        var filteredByConfidence = 0;
        var filteredByArea = 0;
        var candidateBudgetExceeded = false;
        var firstWindowShape = Array.Empty<int>();
        long preprocessTicks = 0, inferenceTicks = 0, postprocessTicks = 0;
        var inputShape = inputLayout == "nhwc" ? new[] { 1, inputHeight, inputWidth, 3 } : new[] { 1, 3, inputHeight, inputWidth };

        for (var windowIndex = 0; windowIndex < windows.Count && !candidateBudgetExceeded; windowIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = windows[windowIndex];
            using var tile = window.X == 0 && window.Y == 0 && window.Width == roiWidth && window.Height == roiHeight
                ? null
                : new Mat(analysisMat, new Rect(window.X, window.Y, window.Width, window.Height));
            var windowMat = tile ?? analysisMat;
            var offsetX = roiX + window.X;
            var offsetY = roiY + window.Y;

            var stopwatch = Stopwatch.StartNew();
            using var input = OnnxInferenceHelpers.PrepareInput(net, windowMat, node, inputLayout: inputLayout, padValue: padValue, letterbox: letterbox, swapRB: swapRB).Blob;
            preprocessTicks += stopwatch.ElapsedTicks;
            cancellationToken.ThrowIfCancellationRequested();

            stopwatch.Restart();
            using var output = ForwardWithTimeout(net, outputName, modelPath, inferenceTimeoutMs, cancellationToken);
            inferenceTicks += stopwatch.ElapsedTicks;
            cancellationToken.ThrowIfCancellationRequested();

            stopwatch.Restart();
            var shape = OnnxInferenceHelpers.Shape(output);
            if (windowIndex == 0) firstWindowShape = shape;
            var isYoloLayout = layout is "yolo" or "yolov5";
            var rows = shape.Length == 2 && shape[1] == 6
                ? shape[0]
                : shape.Length == 3 && shape[0] == 1 && shape[2] == 6 ? shape[1] : 0;
            if (rows <= 0 && !isYoloLayout)
                throw DetectionReasons.Error(DetectionReasons.OutputShapeMismatch,
                    $"Detection output must have shape [N,6] or [1,N,6] with rows [x1,y1,x2,y2,score,classId]; received [{string.Join(',', shape)}].");
            float[] values;
            try { values = OnnxInferenceHelpers.ReadFloatTensor(output, "detection"); }
            catch (InvalidOperationException ex) { throw DetectionReasons.Error(DetectionReasons.OutputShapeMismatch, ex.Message); }
            if (windowIndex == 0 && shadowTask is not null) primaryRawValues = values;

            if (isYoloLayout)
            {
                int modelClassCount;
                try { modelClassCount = InferenceStats.ResolveYoloClassCount(shape, layout == "yolov5", tensorOrder); }
                catch (InvalidOperationException ex) { throw DetectionReasons.Error(DetectionReasons.OutputShapeMismatch, ex.Message); }
                if (labels.Length > 0 && labels.Length != modelClassCount)
                    throw DetectionReasons.Error(DetectionReasons.LabelCountMismatch,
                        $"Detection labels count ({labels.Length}) must match the model class count ({modelClassCount}).");
            }

            var mapping = new LetterboxMapping(windowMat.Width, windowMat.Height, inputWidth, inputHeight, letterbox);
            // 单窗口保持历史输入空间 NMS（含 letterbox 反填充）；多窗口必须用统一源图坐标才能跨窗口比较。
            var sourceSpaceNms = tileMode;
            void AddCandidate(double x1, double y1, double x2, double y2, double score, int classId, int rowIndex)
            {
                if (activationMode == "sigmoid" && double.IsFinite(score))
                    score = OnnxInferenceHelpers.ApplyScalarActivation(score, activationMode);
                if (!double.IsFinite(score) || score is < 0 or > 1 || classId < 0)
                    throw DetectionReasons.Error(DetectionReasons.OutputShapeMismatch,
                        $"Detection row {rowIndex} has an invalid score or classId; score must be within [0,1] and classId must be a non-negative integer.");
                if (labels.Length > 0 && classId >= labels.Length)
                    throw DetectionReasons.Error(DetectionReasons.LabelCountMismatch,
                        $"Detection row {rowIndex} classId {classId} is outside the configured labels list ({labels.Length} labels).");
                if (coordinates == "normalized") { x1 *= inputWidth; x2 *= inputWidth; y1 *= inputHeight; y2 *= inputHeight; }
                var inputLeft = Math.Min(x1, x2);
                var inputTop = Math.Min(y1, y2);
                var inputRight = Math.Max(x1, x2);
                var inputBottom = Math.Max(y1, y2);
                var left = offsetX + Math.Clamp(mapping.ToSourceX(inputLeft), 0, windowMat.Width);
                var top = offsetY + Math.Clamp(mapping.ToSourceY(inputTop), 0, windowMat.Height);
                var right = offsetX + Math.Clamp(mapping.ToSourceX(inputRight), 0, windowMat.Width);
                var bottom = offsetY + Math.Clamp(mapping.ToSourceY(inputBottom), 0, windowMat.Height);
                var gate = rules.ConfidenceThreshold(classId, threshold);
                if (score < gate) { filteredByConfidence++; return; }
                if (right <= left || bottom <= top) { filteredByArea++; return; }
                if (!rules.AcceptsArea(classId, (right - left) * (bottom - top), minAreaPx, maxAreaPx)) { filteredByArea++; return; }
                candidates.Add(sourceSpaceNms
                    ? new DetectionBox(left, top, right, bottom, score, classId, left, top, right, bottom, gate)
                    : new DetectionBox(left, top, right, bottom, score, classId, inputLeft, inputTop, inputRight, inputBottom, gate));
            }

            var remainingBudget = Math.Max(0, maxCandidates - decodedCandidates);
            if (isYoloLayout)
            {
                // YOLOv8 / YOLO26 raw heads: cx, cy, w, h + per-class scores (no objectness). YOLOv5 adds objectness at channel 4.
                InferenceStats.YoloCandidate[] yolo;
                try { yolo = InferenceStats.DecodeYolo(values, shape, useObjectness: layout == "yolov5", tensorOrder: tensorOrder); }
                catch (InvalidOperationException ex) { throw DetectionReasons.Error(DetectionReasons.OutputShapeMismatch, ex.Message); }
                decodedCandidates += yolo.Length;
                candidateBudgetExceeded |= yolo.Length > remainingBudget;
                var processCount = Math.Min(yolo.Length, remainingBudget);
                for (var i = 0; i < processCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var c = yolo[i];
                    if (!double.IsFinite(c.CenterX) || !double.IsFinite(c.CenterY) || !double.IsFinite(c.Width) || !double.IsFinite(c.Height) || c.Width < 0 || c.Height < 0)
                        throw DetectionReasons.Error(DetectionReasons.OutputShapeMismatch, $"YOLO detection row {i} has non-finite or negative box geometry.");
                    AddCandidate(c.CenterX - c.Width / 2, c.CenterY - c.Height / 2, c.CenterX + c.Width / 2, c.CenterY + c.Height / 2, c.Score, c.ClassId, i);
                }
            }
            else
            {
                // xyxy / YOLO26 end-to-end (nms=False): [N,6] or [1,N,6]
                decodedCandidates += rows;
                candidateBudgetExceeded |= rows > remainingBudget;
                var processCount = Math.Min(rows, remainingBudget);
                for (var i = 0; i < processCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var offset = i * 6;
                    var rawClassId = values[offset + 5];
                    if (rawClassId < 0 || rawClassId > int.MaxValue || Math.Abs(rawClassId - MathF.Round(rawClassId)) > 1e-4f)
                        throw DetectionReasons.Error(DetectionReasons.OutputShapeMismatch,
                            $"Detection row {i} has an invalid score or classId; score must be within [0,1] and classId must be a non-negative integer.");
                    AddCandidate(values[offset], values[offset + 1], values[offset + 2], values[offset + 3], values[offset + 4], (int)MathF.Round(rawClassId), i);
                }
            }
            postprocessTicks += stopwatch.ElapsedTicks;
        }

        // ---- NMS 变体 + 排序 + 门限 + 结构化输出 ----
        var postTimer = Stopwatch.StartNew();
        var preNmsCount = candidates.Count;
        var ordered = candidates
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.ClassId)
            .ThenBy(x => x.Left).ThenBy(x => x.Top).ThenBy(x => x.Right).ThenBy(x => x.Bottom)
            .ToList();
        var (kept, truncated, postNmsCount) = DetectionPostprocess.Suppress(
            ordered, maxCount, applyNms, nmsVariant, nmsClassAgnostic, nmsThreshold, softNmsSigma, cancellationToken);
        var sorted = DetectionPostprocess.Sort(kept, sortBy, sortDirection);
        var (found, reason, gateFailures) = rules.Evaluate(sorted, minDetectionCount, minSpacingPx);

        var roiMapping = new LetterboxMapping(roiWidth, roiHeight, inputWidth, inputHeight, letterbox);
        var preprocessing = new
        {
            preprocessMode = letterbox ? "letterbox" : "stretch",
            tensorLayout = inputLayout,
            channelOrder = swapRB ? "RGB" : "BGR",
            padValue,
            enhance,
            enhanceGamma = enhance == "gamma" ? enhanceGamma : 1.0,
            sourceWidth = source.Width,
            sourceHeight = source.Height,
            inputWidth,
            inputHeight,
            inputShape,
            scaleX = roiMapping.ScaleX,
            scaleY = roiMapping.ScaleY,
            padX = roiMapping.PadX,
            padY = roiMapping.PadY,
            roi = new { active = roiActive, x = roiX, y = roiY, width = roiWidth, height = roiHeight },
            tiles = new { enabled = tileMode, tileSize, tileOverlap, windowCount = windows.Count }
        };
        var classCounts = DetectionRules.CountByClass(sorted);
        foreach (var rule in rules.Rules)
            classCounts.TryAdd(rule.ClassId, 0);

        double Calibrate(double score) => calibrator.Calibrate(score);
        static string ConfidenceLevel(double calibrated, double uncertainThreshold) =>
            calibrated >= 0.8 ? "high" : uncertainThreshold > 0 && calibrated < uncertainThreshold ? "low" : calibrated >= 0.5 ? "medium" : "low";

        var detections = new VisionDetection[sorted.Count];
        var payload = new List<object>(sorted.Count);
        var edgeClippedCount = 0;
        var smallTargetCount = 0;
        var calibratedTotal = 0d;
        var calibratedMin = sorted.Count == 0 ? 0d : 1d;
        var calibratedMax = 0d;
        for (var i = 0; i < sorted.Count; i++)
        {
            var box = sorted[i];
            detections[i] = ToVisionDetection(box, i);
            var className = labels.Length > box.ClassId ? labels[box.ClassId] : $"class_{box.ClassId}";
            var calibrated = Calibrate(box.Score);
            calibratedTotal += calibrated;
            calibratedMin = Math.Min(calibratedMin, calibrated);
            calibratedMax = Math.Max(calibratedMax, calibrated);
            var edgeClipped = box.Left <= 0.5 || box.Top <= 0.5 || box.Right >= source.Width - 0.5 || box.Bottom >= source.Height - 0.5;
            var smallTarget = box.Width < 16 || box.Height < 16;
            if (edgeClipped) edgeClippedCount++;
            if (smallTarget) smallTargetCount++;
            payload.Add(new
            {
                detectionId = i,
                classId = box.ClassId,
                className,
                score = box.Score,
                confidenceCalibrated = calibrated,
                confidenceLevel = ConfidenceLevel(calibrated, uncertainThreshold),
                uncertain = uncertainThreshold > 0 && calibrated < uncertainThreshold,
                x = box.Left, y = box.Top, width = box.Width, height = box.Height,
                x1 = box.Left, y1 = box.Top, x2 = box.Right, y2 = box.Bottom,
                centerX = box.CenterX, centerY = box.CenterY, area = box.Area,
                edgeClipped, smallTarget
            });
        }
        object? bestDetection = payload.Count > 0 ? payload[0] : null;
        var classCountsJson = JsonSerializer.Serialize(classCounts.ToDictionary(pair => pair.Key.ToString(), pair => pair.Value));
        var preprocessingJson = JsonSerializer.Serialize(preprocessing);
        var maxScore = sorted.Count == 0 ? 0 : sorted.Max(d => d.Score);

        // 输入质量诊断：清晰度/亮度/饱和比例 + 截断框/小目标风险。
        object quality = new { enabled = false };
        if (qualityDiagnostics)
        {
            var metrics = DetectionPreprocess.ComputeQuality(baseMat);
            quality = new
            {
                enabled = true,
                width = roiWidth, height = roiHeight,
                brightness = metrics.Brightness, brightnessMin = metrics.Min, brightnessMax = metrics.Max,
                contrast = metrics.Contrast, saturationRatio = metrics.SaturationRatio, darkRatio = metrics.DarkRatio,
                sharpness = metrics.Sharpness, qualityScore = metrics.QualityScore,
                edgeClippedCount, smallTargetCount,
                confidenceMean = sorted.Count == 0 ? 0 : sorted.Average(d => d.Score),
                confidenceMin = sorted.Count == 0 ? 0 : sorted.Min(d => d.Score),
                confidenceMax = maxScore,
                inferenceTimedOut = false
            };
        }
        var qualityJson = JsonSerializer.Serialize(quality);

        var preprocessTimeMs = Math.Round(preprocessTicks * 1000.0 / Stopwatch.Frequency, 3);
        var inferenceTimeMs = Math.Round(inferenceTicks * 1000.0 / Stopwatch.Frequency, 3);
        var postprocessTimeMs = Math.Round(postprocessTicks * 1000.0 / Stopwatch.Frequency + postTimer.Elapsed.TotalMilliseconds, 3);
        var totalTimeMs = Math.Round(preprocessTimeMs + inferenceTimeMs + postprocessTimeMs, 3);
        var memoryUsageMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);
        var deviceName = net.ExecutionProvider == "cpu" ? $"{Environment.MachineName} CPU ({Environment.ProcessorCount} threads)" : $"{net.ExecutionProvider}:0";

        var (graphName, producerName, onnxVersion, onnxDescription, customMetadata) = ReadOnnxMetadata(net);
        var modelMetadataJson = JsonSerializer.Serialize(new
        {
            modelPath,
            modelName = graphName ?? Path.GetFileNameWithoutExtension(modelPath),
            modelPackageId = modelIdentity.ModelPackageId,
            modelVersion = modelIdentity.ModelVersion,
            modelSha256 = modelIdentity.ModelSha256,
            modelSizeBytes = net.ModelSizeBytes,
            modelLastModifiedUtc = net.ModelLastWriteUtc,
            onnx = new { graphName, producerName, version = onnxVersion, description = onnxDescription, customMetadata },
            userMetadata = userMetadata ?? new Dictionary<string, string>(),
            labels,
            labelCount = labels.Length,
            modelInputShape = InputDimensions(net),
            outputNames = net.OutputMetadata.Keys.ToArray(),
            configuredInput = new { width = inputWidth, height = inputHeight, layout = inputLayout },
            preprocessing = new { preprocessMode = letterbox ? "letterbox" : "stretch", padValue, swapRB, enhance, enhanceGamma = enhance == "gamma" ? enhanceGamma : 1.0 },
            postprocessing = new { layout, tensorOrder, coordinates, activation = activationMode, confidenceThreshold = threshold, nmsThreshold, nmsMode, nmsVariant, nmsClassAgnostic, maxCount, sortBy, sortDirection, tileSize, tileOverlap },
            executionProvider = net.ExecutionProvider,
            requestedExecutionProvider = executionProvider,
            providerFallbackReason = net.ProviderFallbackReason
        });

        OnnxShadowComparison? shadowResult = null;
        if (shadowTask is not null)
        {
            var rawShadow = await shadowTask.ConfigureAwait(false);
            shadowResult = OnnxInferenceHelpers.FinalizeShadowComparison(
                rawShadow, totalTimeMs, sorted.Count > 0 ? maxScore : (double?)null, primaryRawValues);
        }

        var resultJson = JsonSerializer.Serialize(new
        {
            found, reason, count = sorted.Count, classCounts, outputShape = firstWindowShape, layout, tensorOrder, coordinates, preprocessing,
            modelPackageId = modelIdentity.ModelPackageId,
            modelVersion = modelIdentity.ModelVersion,
            modelSha256 = modelIdentity.ModelSha256,
            execution = new { provider = net.ExecutionProvider, requested = executionProvider, deviceName, fallbackReason = net.ProviderFallbackReason },
            timing = new { preprocessTimeMs, inferenceTimeMs, postprocessTimeMs, totalTimeMs, preprocessMs = preprocessTimeMs, inferenceMs = inferenceTimeMs, postprocessMs = postprocessTimeMs, totalMs = totalTimeMs },
            filters = new { confidenceThreshold = threshold, minAreaPx, maxAreaPx, decodedCandidates, filteredByConfidence, filteredByArea, preNmsCount },
            nms = new { applied = applyNms, mode = nmsMode, variant = nmsVariant, classAgnostic = nmsClassAgnostic, iouThreshold = nmsThreshold, softSigma = softNmsSigma, postNmsCount, truncated, suppressed = preNmsCount - postNmsCount },
            sorting = new { sortBy, sortDirection },
            calibration = new { mode = calibrator.Mode, temperature = confidenceTemperature, piecewisePointsCount = calibrator.PiecewisePoints.Count, uncertainThreshold, mean = sorted.Count == 0 ? 0 : calibratedTotal / sorted.Count, min = calibratedMin, max = calibratedMax },
            gates = new { minDetectionCount, minSpacingPx, failures = gateFailures },
            quality,
            shadow = shadowResult,
            detections = payload
        });
        var diagnostics = CoordinateValidation.Diagnostics(NodeType,
            ("count", sorted.Count), ("found", found), ("reason", reason), ("truncated", truncated),
            ("modelPackageId", modelIdentity.ModelPackageId), ("modelVersion", modelIdentity.ModelVersion), ("modelSha256", modelIdentity.ModelSha256),
            ("preNmsCount", preNmsCount), ("postNmsCount", postNmsCount), ("maxScore", maxScore),
            ("layout", layout), ("tensorOrder", tensorOrder), ("coordinates", coordinates), ("letterbox", letterbox),
            ("inputLayout", inputLayout), ("preprocessMode", letterbox ? "letterbox" : "stretch"),
            ("channelOrder", swapRB ? "RGB" : "BGR"), ("padValue", padValue), ("enhance", enhance), ("enhanceGamma", enhanceGamma),
            ("roiActive", roiActive), ("roiX", roiX), ("roiY", roiY), ("roiWidth", roiWidth), ("roiHeight", roiHeight),
            ("tileMode", tileMode), ("tileSize", tileSize), ("tileOverlap", tileOverlap), ("tileWindowCount", windows.Count),
            ("inputShape", string.Join(',', inputShape)), ("preprocessingContract", preprocessingContract),
            ("executionProvider", net.ExecutionProvider), ("requestedExecutionProvider", executionProvider),
            ("providerFallbackReason", net.ProviderFallbackReason), ("deviceName", deviceName),
            ("preprocessTimeMs", preprocessTimeMs), ("inferenceTimeMs", inferenceTimeMs), ("postprocessTimeMs", postprocessTimeMs),
            ("preprocessMs", preprocessTimeMs), ("inferenceMs", inferenceTimeMs), ("postprocessMs", postprocessTimeMs), ("totalMs", totalTimeMs),
            ("memoryUsageMb", memoryUsageMb),
            ("nmsMode", nmsMode), ("nmsApplied", applyNms), ("nmsVariant", nmsVariant), ("nmsClassAgnostic", nmsClassAgnostic),
            ("softNmsSigma", softNmsSigma), ("decodedCandidates", decodedCandidates), ("maxCandidates", maxCandidates),
            ("candidateBudgetExceeded", candidateBudgetExceeded), ("filteredByConfidence", filteredByConfidence), ("filteredByArea", filteredByArea),
            ("confidenceThreshold", threshold), ("nmsThreshold", nmsThreshold), ("minAreaPx", minAreaPx), ("maxAreaPx", maxAreaPx),
            ("activation", activationMode), ("calibrationMode", calibrator.Mode),
            ("confidenceTemperature", confidenceTemperature), ("uncertainThreshold", uncertainThreshold),
            ("qualityDiagnostics", qualityDiagnostics), ("edgeClippedCount", edgeClippedCount), ("smallTargetCount", smallTargetCount),
            ("inferenceTimeoutMs", inferenceTimeoutMs),
            ("minDetectionCount", minDetectionCount), ("minSpacingPx", minSpacingPx), ("sortBy", sortBy), ("sortDirection", sortDirection),
            ("maxCount", maxCount), ("gateFailureCount", gateFailures.Count), ("outputShape", string.Join(',', firstWindowShape)),
            ("shadowEnabled", shadowResult?.Enabled ?? false), ("shadowSuccess", shadowResult?.Success));
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["detections"] = VisionValue.Detections(detections),
                ["count"] = VisionValue.Integer(detections.Length),
                ["found"] = VisionValue.Boolean(found),
                ["reason"] = VisionValue.String(reason),
                ["classCounts"] = VisionValue.String(classCountsJson),
                ["bestDetection"] = VisionValue.String(bestDetection is null ? "null" : JsonSerializer.Serialize(bestDetection)),
                ["preprocessing"] = VisionValue.String(preprocessingJson),
                ["executionProvider"] = VisionValue.String(net.ExecutionProvider),
                ["deviceName"] = VisionValue.String(deviceName),
                ["inferenceTimeMs"] = VisionValue.Double(inferenceTimeMs),
                ["preprocessTimeMs"] = VisionValue.Double(preprocessTimeMs),
                ["postprocessTimeMs"] = VisionValue.Double(postprocessTimeMs),
                ["memoryUsageMb"] = VisionValue.Double(memoryUsageMb),
                ["modelMetadata"] = VisionValue.String(modelMetadataJson),
                ["quality"] = VisionValue.String(qualityJson),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["preNmsCount"] = VisionValue.Integer(preNmsCount),
                ["postNmsCount"] = VisionValue.Integer(postNmsCount),
                ["nmsApplied"] = VisionValue.Boolean(applyNms),
                ["candidateBudgetExceeded"] = VisionValue.Boolean(candidateBudgetExceeded),
                ["result"] = VisionValue.String(resultJson),
                ["maxScore"] = VisionValue.Double(maxScore),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["count"] = detections.Length, ["found"] = found, ["reason"] = reason,
                ["modelPackageId"] = modelIdentity.ModelPackageId, ["modelVersion"] = modelIdentity.ModelVersion, ["modelSha256"] = modelIdentity.ModelSha256,
                ["preNmsCount"] = preNmsCount, ["postNmsCount"] = postNmsCount, ["coordinates"] = coordinates,
                ["layout"] = layout, ["letterbox"] = letterbox, ["outputShape"] = firstWindowShape, ["nmsApplied"] = applyNms,
                ["nmsVariant"] = nmsVariant, ["nmsClassAgnostic"] = nmsClassAgnostic,
                ["filteredByConfidence"] = filteredByConfidence, ["filteredByArea"] = filteredByArea,
                ["candidateBudgetExceeded"] = candidateBudgetExceeded, ["decodedCandidates"] = decodedCandidates,
                ["truncated"] = truncated, ["maxScore"] = maxScore, ["sortBy"] = sortBy, ["sortDirection"] = sortDirection,
                ["executionProvider"] = net.ExecutionProvider, ["requestedExecutionProvider"] = executionProvider,
                ["providerFallbackReason"] = net.ProviderFallbackReason,
                ["inferenceTimeMs"] = inferenceTimeMs, ["preprocessTimeMs"] = preprocessTimeMs, ["postprocessTimeMs"] = postprocessTimeMs,
                ["preprocessMs"] = preprocessTimeMs, ["inferenceMs"] = inferenceTimeMs, ["postprocessMs"] = postprocessTimeMs, ["totalMs"] = totalTimeMs,
                ["calibrationMode"] = calibrator.Mode,
                ["shadow"] = shadowResult,
                ["memoryUsageMb"] = memoryUsageMb, ["tileMode"] = tileMode, ["tileWindowCount"] = windows.Count,
                ["roiActive"] = roiActive, ["edgeClippedCount"] = edgeClippedCount, ["smallTargetCount"] = smallTargetCount,
                ["diagnostics"] = diagnostics
            });
    }

    private static OnnxOutputTensor ForwardWithTimeout(OnnxModelSession net, string outputName, string modelPath, int timeoutMs, CancellationToken cancellationToken)
    {
        if (timeoutMs <= 0) return OnnxInferenceHelpers.Forward(net, outputName, modelPath, cancellationToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeoutMs);
        try { return OnnxInferenceHelpers.Forward(net, outputName, modelPath, linked.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw DetectionReasons.Error(DetectionReasons.InferenceTimeout, $"Detection inference exceeded inferenceTimeoutMs={timeoutMs}.");
        }
    }

    private static (int X, int Y, int Width, int Height, bool Active) ResolveRoi(VisionRoi? roi, int sourceWidth, int sourceHeight)
    {
        if (roi is null) return (0, 0, sourceWidth, sourceHeight, false);
        if (roi.Type != VisionRoiType.Rectangle)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection ROI inference supports Rectangle ROI only; rasterize other ROI types to a rectangle first.");
        if (roi.X is not { } x || roi.Y is not { } y || roi.Width is not { } width || roi.Height is not { } height ||
            !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection Rectangle ROI requires finite X, Y and positive Width/Height.");
        var left = (int)Math.Max(0, Math.Floor(x));
        var top = (int)Math.Max(0, Math.Floor(y));
        var right = (int)Math.Min(sourceWidth, Math.Ceiling(x + width));
        var bottom = (int)Math.Min(sourceHeight, Math.Ceiling(y + height));
        if (right <= left || bottom <= top)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "Detection ROI lies outside the source image.");
        return (left, top, right - left, bottom - top, true);
    }

    private static List<(int X, int Y, int Width, int Height)> BuildWindows(int width, int height, int tileSize, double overlap)
    {
        if (tileSize <= 0 || width <= tileSize && height <= tileSize)
            return [(0, 0, width, height)];
        var tileWidth = Math.Min(tileSize, width);
        var tileHeight = Math.Min(tileSize, height);
        var xs = Positions(width, tileWidth, Math.Max(1, (int)Math.Floor(tileWidth * (1 - overlap))));
        var ys = Positions(height, tileHeight, Math.Max(1, (int)Math.Floor(tileHeight * (1 - overlap))));
        if (xs.Count * ys.Count > MaxTileWindows)
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters,
                $"Detection tileSize/tileOverlap produces {xs.Count * ys.Count} windows, exceeding the {MaxTileWindows} window budget.");
        var windows = new List<(int X, int Y, int Width, int Height)>(xs.Count * ys.Count);
        foreach (var y in ys)
        foreach (var x in xs)
            windows.Add((x, y, tileWidth, tileHeight));
        return windows;

        static List<int> Positions(int dimension, int size, int step)
        {
            if (dimension <= size) return [0];
            var positions = new List<int>();
            for (var position = 0; position + size < dimension; position += step) positions.Add(position);
            positions.Add(dimension - size);
            return positions;
        }
    }

    private static int[] InputDimensions(OnnxModelSession net)
    {
        var inputs = net.InputMetadata;
        return inputs.Count == 0 ? [] : inputs.First().Value.Dimensions;
    }

    private static (string? GraphName, string? ProducerName, string? Version, string? Description, Dictionary<string, string> Custom) ReadOnnxMetadata(OnnxModelSession net)
    {
        try
        {
            var metadata = net.ModelMetadata;
            var custom = metadata.CustomMetadataMap is null
                ? new Dictionary<string, string>()
                : metadata.CustomMetadataMap.ToDictionary(pair => pair.Key, pair => pair.Value);
            return (metadata.GraphName, metadata.ProducerName, metadata.Version.ToString(), metadata.Description, custom);
        }
        catch
        {
            return (null, null, null, null, new Dictionary<string, string>());
        }
    }

    private static void ValidateModelInput(OnnxModelSession net, int inputWidth, int inputHeight, string inputLayout) =>
        OnnxInferenceHelpers.ValidateModelInput(net, inputWidth, inputHeight, inputLayout, expectedChannels: 3, allowDynamicBatch: false);

    private static VisionDetection ToVisionDetection(DetectionBox box, int index) =>
        new(index, box.Left, box.Top, box.Width, box.Height, box.Area, 0, 0,
            new VisionCircle(box.CenterX, box.CenterY, Math.Sqrt(box.Width * box.Width + box.Height * box.Height) / 2),
            new VisionRectangle2D(box.Left, box.Top, box.Width, box.Height), box.Score, box.ClassId);
}
