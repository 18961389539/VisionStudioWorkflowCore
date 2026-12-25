using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>Runs a configured ONNX image classification head: [1,C] or [1,C,1,1] float32 logits/scores.
/// layout=yolo26 treats the tensor as already-softmaxed class probabilities (Ultralytics YOLO26-cls ONNX).</summary>
public sealed class OnnxClassificationNode : IVisionNodeExecutor
{
    public string Type => "inference.classification";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var source = context.RequireImage("image").Mat;
        if (source.Empty()) throw new InvalidOperationException("ONNX inference requires a non-empty image.");
        var executionProvider = node.GetString("executionProvider", "cpu").Trim().ToLowerInvariant();
        using var net = OnnxInferenceHelpers.LoadNet(node, executionProvider);
        var modelPath = OnnxInferenceHelpers.ResolvePath(node);
        var modelIdentity = OnnxInferenceHelpers.ResolveModelIdentity(node, net);
        var layout = node.GetString("layout", "scores").Trim().ToLowerInvariant();
        if (layout is not ("scores" or "yolo26"))
            throw new InvalidOperationException($"Unsupported classification layout '{layout}'. Supported values are 'scores' and 'yolo26'.");
        var activationMode = OnnxInferenceHelpers.NormalizeActivationMode(node.GetString("activation", "none"));
        // YOLO26-cls ONNX already embeds softmax; applying it again flattens the distribution.
        var applySoftmax = layout == "yolo26" ? false : node.GetBool("applySoftmax", true);
        if (activationMode == "softmax" && layout == "scores") applySoftmax = true;
        var aggregation = node.GetString("aggregation", "probability").Trim().ToLowerInvariant();
        if (aggregation is not ("probability" or "logits"))
            throw new InvalidOperationException("Classification aggregation must be probability or logits.");
        if (aggregation == "logits" && layout == "yolo26")
            throw new InvalidOperationException("Classification aggregation=logits is invalid for layout=yolo26 because the model already emits probabilities.");
        if (aggregation == "probability" && layout == "scores" && !applySoftmax)
            throw new InvalidOperationException("Classification aggregation=probability requires applySoftmax=true for layout=scores.");
        var maxViewDisagreement = node.GetDouble("maxViewDisagreement", 0);
        if (!double.IsFinite(maxViewDisagreement) || maxViewDisagreement is < 0 or > 1)
            throw new InvalidOperationException("Classification maxViewDisagreement must be finite and between 0 and 1.");
        var multiCrop = node.GetString("multiCrop", "none").Trim().ToLowerInvariant();
        if (multiCrop is not ("none" or "five" or "ten"))
            throw new InvalidOperationException("Classification multiCrop must be none, five, or ten.");
        var viewCropFraction = node.GetDouble("viewCropFraction", 0.9);
        if (multiCrop != "none" && (!double.IsFinite(viewCropFraction) || viewCropFraction is < 0.5 or > 1))
            throw new InvalidOperationException("Classification viewCropFraction must be between 0.5 and 1.");
        var minimumConfidence = node.GetDouble("minimumConfidence", 0);
        if (!double.IsFinite(minimumConfidence) || minimumConfidence is < 0 or > 1)
            throw new InvalidOperationException("Classification minimumConfidence must be finite and between 0 and 1.");
        if (minimumConfidence > 0 && layout == "scores" && !applySoftmax)
            throw new InvalidOperationException("Classification minimumConfidence requires probabilities; enable applySoftmax or choose layout=yolo26.");
        var calibrator = OnnxConfidenceCalibrator.FromNode(node);
        var topK = node.GetInt("topK", 5);
        if (topK is < 1 or > 100) throw new InvalidOperationException("Classification topK must be between 1 and 100.");
        var labels = OnnxInferenceHelpers.ResolveLabels(node);
        ValidateClassificationMetadata(net, node.GetString("outputName", string.Empty).Trim(), labels, layout);
        var inputWidth = node.GetInt("inputWidth", 224); var inputHeight = node.GetInt("inputHeight", 224);
        if (inputWidth is < 1 or > 4096 || inputHeight is < 1 or > 4096)
            throw new InvalidOperationException("Classification inputWidth and inputHeight must be between 1 and 4096.");
        var inputLayout = node.GetString("inputLayout", "nchw").Trim().ToLowerInvariant();
        OnnxInferenceHelpers.ValidateModelInput(net, inputWidth, inputHeight, inputLayout, expectedChannels: 3, allowDynamicBatch: multiCrop != "none");

        Task<OnnxShadowComparison>? shadowTask = OnnxInferenceHelpers.IsShadowEnabled(node)
            ? OnnxInferenceHelpers.StartShadowRunAsync(
                node,
                source,
                (_, outputs) =>
                {
                    if (outputs.Length == 0) return (null, null);
                    var raw = OnnxInferenceHelpers.ReadFloatTensor(outputs[0], "shadow classification");
                    var rankShadow = InferenceStats.RankClassification(raw, layout, applySoftmax, 1, labels);
                    return (rankShadow.Top[0].Score, raw);
                },
                primaryTotalMs: 0,
                primaryConfidence: null,
                primaryRawValues: null,
                cancellationToken)
            : null;

        long preprocessTicks = 0, inferenceTicks = 0, postprocessTicks = 0;
        var prepTimer = Stopwatch.StartNew();
        var views = multiCrop == "none"
            ? new List<Mat> { source }
            : CreateClassificationViews(source, inputWidth, inputHeight, viewCropFraction, multiCrop == "ten", cancellationToken);
        preprocessTicks += prepTimer.ElapsedTicks;
        var ownsViews = multiCrop != "none";
        try
        {
            double[]? aggregate = null;
            int[]? outputShape = null;
            float[]? primaryRawValues = null;
            var viewPredictions = new List<object>(views.Count);
            var viewDistributions = new List<double[]>(views.Count);
            var classCount = 0;
            var batchSize = 1;
            // Test-time augmentation is N views of the same image, so a dynamic-batch model can
            // score them in one run. Models with a fixed batch dimension of one fall back to the
            // per-view loop below; the outputs are identical either way.
            if (multiCrop != "none" && OnnxInferenceHelpers.SupportsBatch(net, views.Count))
            {
                var sw = Stopwatch.StartNew();
                using var batchInput = OnnxInferenceHelpers.PrepareBatchInput(net, views, node);
                preprocessTicks += sw.ElapsedTicks;
                sw.Restart();
                using var batchOutput = OnnxInferenceHelpers.Forward(net, node.GetString("outputName", string.Empty).Trim(), modelPath, cancellationToken);
                inferenceTicks += sw.ElapsedTicks;
                sw.Restart();
                var batchShape = OnnxInferenceHelpers.Shape(batchOutput);
                var batchValues = OnnxInferenceHelpers.ReadFloatTensor(batchOutput, "classification batch");
                primaryRawValues = batchValues;
                var batchShapeValid = batchShape.Length == 2 && batchShape[0] == views.Count && batchShape[1] > 0
                    || batchShape.Length == 4 && batchShape[0] == views.Count && batchShape[1] > 0 && batchShape[2] == 1 && batchShape[3] == 1;
                if (!batchShapeValid || batchValues.Length % views.Count != 0)
                    throw new InvalidOperationException(
                        $"Classification batch output contract violation: expected [{views.Count},C] or [{views.Count},C,1,1] for {views.Count} views, received [{string.Join(',', batchShape)}] with {batchValues.Length} values. " +
                        "The node does not silently fall back to per-view inference because that would hide a model/export defect.");
                batchSize = views.Count;
                var perView = batchValues.Length / views.Count;
                classCount = perView;
                outputShape = batchShape;
                for (var viewIndex = 0; viewIndex < views.Count; viewIndex++)
                {
                    var scores = batchValues.AsSpan(viewIndex * perView, perView).ToArray();
                    if (activationMode == "sigmoid") scores = OnnxInferenceHelpers.ApplyActivation(scores, "sigmoid");
                    var viewRank = InferenceStats.RankClassification(scores, layout, applySoftmax, 1, labels);
                    viewPredictions.Add(new { view = viewIndex + 1, index = viewRank.Top[0].Index, label = viewRank.Top[0].Label, score = viewRank.Top[0].Score });
                    var distribution = ClassificationDistribution(scores, layout, applySoftmax, aggregation);
                    viewDistributions.Add(distribution);
                    aggregate ??= new double[distribution.Length];
                    if (distribution.Length != aggregate.Length) throw new InvalidOperationException($"Classification view {viewIndex + 1} produced {distribution.Length} classes; expected {aggregate.Length}.");
                    for (var classIndex = 0; classIndex < aggregate.Length; classIndex++) aggregate[classIndex] += distribution[classIndex];
                }
                postprocessTicks += sw.ElapsedTicks;
            }

            if (batchSize == 1)
            {
                for (var viewIndex = 0; viewIndex < views.Count; viewIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sw = Stopwatch.StartNew();
                    using var input = OnnxInferenceHelpers.PrepareInput(net, views[viewIndex], node, inputLayout: inputLayout).Blob;
                    preprocessTicks += sw.ElapsedTicks;
                    sw.Restart();
                    using var output = OnnxInferenceHelpers.Forward(net, node.GetString("outputName", string.Empty).Trim(), modelPath, cancellationToken);
                    inferenceTicks += sw.ElapsedTicks;
                    sw.Restart();
                    var shape = OnnxInferenceHelpers.Shape(output);
                    var scores = ReadClassificationScores(output, shape);
                    if (viewIndex == 0) primaryRawValues = scores;
                    if (activationMode == "sigmoid") scores = OnnxInferenceHelpers.ApplyActivation(scores, "sigmoid");
                    if (aggregate is not null && scores.Length != classCount)
                        throw new InvalidOperationException($"Classification view {viewIndex + 1} produced {scores.Length} classes; expected {classCount}.");
                    classCount = scores.Length;
                    outputShape ??= shape;
                    var viewRank = InferenceStats.RankClassification(scores, layout, applySoftmax, 1, labels);
                    viewPredictions.Add(new { view = viewIndex + 1, index = viewRank.Top[0].Index, label = viewRank.Top[0].Label, score = viewRank.Top[0].Score });
                    if (multiCrop == "none")
                    {
                        aggregate = scores.Select(value => (double)value).ToArray();
                        postprocessTicks += sw.ElapsedTicks;
                        break;
                    }

                    var distribution = ClassificationDistribution(scores, layout, applySoftmax, aggregation);
                    viewDistributions.Add(distribution);
                    aggregate ??= new double[distribution.Length];
                    for (var classIndex = 0; classIndex < aggregate.Length; classIndex++) aggregate[classIndex] += distribution[classIndex];
                    postprocessTicks += sw.ElapsedTicks;
                }
            }

            var finalPostSw = Stopwatch.StartNew();
            var aggregateIsProbability = aggregation == "probability" && (layout == "yolo26" || applySoftmax);
            var averaged = aggregate!.Select(value => (float)(value / views.Count)).ToArray();
            var rank = multiCrop == "none"
                ? InferenceStats.RankClassification(averaged, layout, applySoftmax, topK, labels)
                : InferenceStats.RankClassification(averaged, aggregateIsProbability ? "yolo26" : "scores", !aggregateIsProbability && applySoftmax, topK, labels);
            var best = rank.Top[0];
            var calibratedConfidence = calibrator.Calibrate(best.Score);
            var viewVariance = multiCrop == "none" ? 0d : Enumerable.Range(0, averaged.Length)
                .Max(classIndex => viewDistributions.Average(view => Math.Pow(view[classIndex] - averaged[classIndex], 2)));
            var observedMaxViewDisagreement = multiCrop == "none" ? 0d : Enumerable.Range(0, averaged.Length)
                .Max(classIndex => viewDistributions.Max(view => view[classIndex]) - viewDistributions.Min(view => view[classIndex]));
            if (!aggregateIsProbability && observedMaxViewDisagreement > 1)
                observedMaxViewDisagreement /= Math.Max(1, viewDistributions.SelectMany(view => view).Select(Math.Abs).DefaultIfEmpty(1).Max());
            var disagreementRejected = multiCrop != "none" && maxViewDisagreement > 0 && observedMaxViewDisagreement > maxViewDisagreement;
            var accepted = !disagreementRejected && (minimumConfidence <= 0 || best.Score >= minimumConfidence);
            postprocessTicks += finalPostSw.ElapsedTicks;

            var preprocessMs = Math.Round(preprocessTicks * 1000.0 / Stopwatch.Frequency, 3);
            var inferenceMs = Math.Round(inferenceTicks * 1000.0 / Stopwatch.Frequency, 3);
            var postprocessMs = Math.Round(postprocessTicks * 1000.0 / Stopwatch.Frequency, 3);
            var totalMs = Math.Round(preprocessMs + inferenceMs + postprocessMs, 3);

            OnnxShadowComparison? shadowResult = null;
            if (shadowTask is not null)
            {
                var rawShadow = await shadowTask.ConfigureAwait(false);
                shadowResult = OnnxInferenceHelpers.FinalizeShadowComparison(rawShadow, totalMs, best.Score, primaryRawValues);
            }

            var diag = CoordinateValidation.Diagnostics(Type,
                ("modelPackageId", modelIdentity.ModelPackageId), ("modelVersion", modelIdentity.ModelVersion), ("modelSha256", modelIdentity.ModelSha256),
                ("executionProvider", net.ExecutionProvider), ("providerFallbackReason", net.ProviderFallbackReason),
                ("preprocessMs", preprocessMs), ("inferenceMs", inferenceMs), ("postprocessMs", postprocessMs), ("totalMs", totalMs),
                ("layout", layout), ("inputLayout", inputLayout), ("activation", activationMode), ("applySoftmax", applySoftmax), ("aggregation", aggregation),
                ("calibrationMode", calibrator.Mode), ("calibratedConfidence", calibratedConfidence),
                ("classCount", rank.ClassCount), ("bestIndex", best.Index), ("bestLabel", best.Label), ("confidence", best.Score), ("minimumConfidence", minimumConfidence), ("accepted", accepted), ("margin", rank.Margin), ("entropy", rank.Entropy), ("letterbox", node.GetBool("letterbox", false)), ("multiCrop", multiCrop), ("viewCropFraction", viewCropFraction), ("viewCount", views.Count), ("batchSize", batchSize), ("viewVariance", viewVariance), ("maxViewDisagreement", observedMaxViewDisagreement), ("maxViewDisagreementThreshold", maxViewDisagreement),
                ("shadowEnabled", shadowResult?.Enabled ?? false), ("shadowSuccess", shadowResult?.Success));
            var jsonFields = new Dictionary<string, object?>
            {
                ["modelPackageId"] = modelIdentity.ModelPackageId,
                ["modelVersion"] = modelIdentity.ModelVersion,
                ["modelSha256"] = modelIdentity.ModelSha256,
                ["executionProvider"] = net.ExecutionProvider,
                ["providerFallbackReason"] = net.ProviderFallbackReason,
                ["timing"] = new { preprocessMs, inferenceMs, postprocessMs, totalMs },
                ["classes"] = rank.Top.Select(x => new { index = x.Index, label = x.Label, score = x.Score, calibratedScore = calibrator.Calibrate(x.Score) }),
                ["calibratedConfidence"] = calibratedConfidence,
                ["calibrationMode"] = calibrator.Mode,
                ["outputShape"] = outputShape, ["layout"] = layout, ["inputLayout"] = inputLayout, ["activation"] = activationMode, ["aggregation"] = aggregation, ["margin"] = rank.Margin, ["entropy"] = rank.Entropy,
                ["minimumConfidence"] = minimumConfidence, ["accepted"] = accepted,
                ["viewVariance"] = viewVariance, ["maxViewDisagreement"] = observedMaxViewDisagreement,
                ["maxViewDisagreementThreshold"] = maxViewDisagreement, ["disagreementRejected"] = disagreementRejected,
                ["shadow"] = shadowResult
            };
            if (multiCrop != "none")
            {
                jsonFields["multiCrop"] = multiCrop;
                jsonFields["viewCropFraction"] = viewCropFraction;
                jsonFields["views"] = viewPredictions;
                jsonFields["batchSize"] = batchSize;
            }
            var json = JsonSerializer.Serialize(jsonFields);
            return new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["result"] = VisionValue.String(json),
                    ["label"] = VisionValue.String(best.Label),
                    ["classIndex"] = VisionValue.Integer(best.Index),
                    ["confidence"] = VisionValue.Double(best.Score),
                    ["accepted"] = VisionValue.Boolean(accepted),
                    ["margin"] = VisionValue.Double(rank.Margin),
                    ["entropy"] = VisionValue.Double(rank.Entropy),
                    ["classCount"] = VisionValue.Integer(rank.ClassCount),
                    ["viewVariance"] = VisionValue.Double(viewVariance),
                    ["maxViewDisagreement"] = VisionValue.Double(observedMaxViewDisagreement),
                    ["aggregation"] = VisionValue.String(aggregation),
                    ["diagnostics"] = VisionValue.String(diag)
                },
                new Dictionary<string, object?>
                {
                    ["modelPackageId"] = modelIdentity.ModelPackageId, ["modelVersion"] = modelIdentity.ModelVersion, ["modelSha256"] = modelIdentity.ModelSha256,
                    ["executionProvider"] = net.ExecutionProvider, ["providerFallbackReason"] = net.ProviderFallbackReason,
                    ["preprocessMs"] = preprocessMs, ["inferenceMs"] = inferenceMs, ["postprocessMs"] = postprocessMs, ["totalMs"] = totalMs,
                    ["calibrationMode"] = calibrator.Mode, ["calibratedConfidence"] = calibratedConfidence,
                    ["shadow"] = shadowResult,
                    ["outputShape"] = outputShape, ["topK"] = rank.Top.Length, ["applySoftmax"] = applySoftmax, ["layout"] = layout, ["inputLayout"] = inputLayout, ["activation"] = activationMode, ["aggregation"] = aggregation, ["minimumConfidence"] = minimumConfidence, ["accepted"] = accepted, ["multiCrop"] = multiCrop, ["viewCropFraction"] = viewCropFraction, ["viewCount"] = views.Count, ["batchSize"] = batchSize, ["viewVariance"] = viewVariance, ["maxViewDisagreement"] = observedMaxViewDisagreement, ["diagnostics"] = diag
                });
        }
        finally
        {
            if (ownsViews) foreach (var view in views) view.Dispose();
        }
    }

    private static float[] ReadClassificationScores(OnnxOutputTensor output, int[] shape)
    {
        var valid = shape.Length == 2 && shape[0] == 1 && shape[1] > 0
            || shape.Length == 4 && shape[0] == 1 && shape[1] > 0 && shape[2] == 1 && shape[3] == 1;
        if (!valid)
            throw new InvalidOperationException($"Classification output must have shape [1,C] or [1,C,1,1]; received [{string.Join(',', shape)}].");
        return OnnxInferenceHelpers.ReadFloatTensor(output, "classification");
    }

    private static double[] ClassificationDistribution(float[] scores, string layout, bool applySoftmax, string aggregation)
    {
        if (aggregation == "logits" || layout == "yolo26" || !applySoftmax) return scores.Select(value => (double)value).ToArray();
        var maximum = scores.Max();
        var exponentials = scores.Select(value => Math.Exp(value - maximum)).ToArray();
        var total = exponentials.Sum();
        if (!double.IsFinite(total) || total <= 0) throw new InvalidOperationException("Classification crop softmax produced an invalid normalizer.");
        return exponentials.Select(value => value / total).ToArray();
    }

    private static void ValidateClassificationMetadata(OnnxModelSession net, string outputName, string[] labels, string layout)
    {
        if (net.OutputMetadata.Count == 0)
            throw new InvalidOperationException("Classification model exposes no outputs.");
        if (outputName.Length > 0 && !net.OutputMetadata.ContainsKey(outputName))
            throw new InvalidOperationException($"Classification output '{outputName}' is not exposed by the model.");
        var metadata = outputName.Length > 0 ? net.OutputMetadata[outputName] : net.OutputMetadata.First().Value;
        var shape = metadata.Dimensions;
        int? classCount = null;
        if (shape.Length == 2 && shape[0] == 1 && shape[1] > 0) classCount = shape[1];
        else if (shape.Length == 4 && shape[0] == 1 && shape[1] > 0 && shape[2] == 1 && shape[3] == 1) classCount = shape[1];
        if (classCount is > 0 && labels.Length > 0 && labels.Length != classCount)
            throw new InvalidOperationException($"Classification labels count ({labels.Length}) must match the model class count ({classCount}).");
    }

    private static List<Mat> CreateClassificationViews(Mat source, int inputWidth, int inputHeight, double cropFraction,
        bool includeHorizontalFlips, CancellationToken cancellationToken)
    {
        var targetAspect = (double)inputWidth / inputHeight;
        var fitWidth = (double)source.Width; var fitHeight = fitWidth / targetAspect;
        if (fitHeight > source.Height) { fitHeight = source.Height; fitWidth = fitHeight * targetAspect; }
        var cropWidth = Math.Clamp((int)Math.Round(fitWidth * cropFraction), 1, source.Width);
        var cropHeight = Math.Clamp((int)Math.Round(fitHeight * cropFraction), 1, source.Height);
        var maxX = source.Width - cropWidth; var maxY = source.Height - cropHeight;
        if (maxX == 0 && maxY == 0)
            throw new InvalidOperationException("Multi-crop aggregation needs a smaller viewCropFraction or a source aspect ratio that yields distinct views.");

        var centerX = maxX / 2; var centerY = maxY / 2;
        var rectangles = new[]
        {
            new Rect(0, 0, cropWidth, cropHeight),
            new Rect(maxX, 0, cropWidth, cropHeight),
            new Rect(0, maxY, cropWidth, cropHeight),
            new Rect(maxX, maxY, cropWidth, cropHeight),
            new Rect(centerX, centerY, cropWidth, cropHeight)
        };
        var views = new List<Mat>(includeHorizontalFlips ? 10 : 5);
        try
        {
            foreach (var rectangle in rectangles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var roi = new Mat(source, rectangle);
                var view = new Mat();
                try { InferenceImageAlgorithms.Resize(roi, view, new Size(inputWidth, inputHeight)); }
                catch { view.Dispose(); throw; }
                views.Add(view);
                if (includeHorizontalFlips)
                {
                    var mirrored = new Mat();
                    try { InferenceImageAlgorithms.Flip(view, mirrored, FlipMode.Y); views.Add(mirrored); }
                    catch { mirrored.Dispose(); throw; }
                }
            }
            return views;
        }
        catch
        {
            foreach (var view in views) view.Dispose();
            throw;
        }
    }
}

/// <summary>Runs an ONNX detector. Layouts: xyxy rows, YOLO (YOLOv8/YOLO26 raw), yolov5 (with objectness).
/// YOLO26 end-to-end export (nms=False) uses xyxy with shape [1,300,6]. Execution lives in
/// <see cref="OnnxDetectionNodeRuntime"/>; this class is only the catalog-facing executor type.</summary>
public sealed class OnnxDetectionNode : IVisionNodeExecutor
{
    public string Type => "inference.detection";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => OnnxDetectionNodeRuntime.ExecuteAsync(node, context, cancellationToken);
}

/// <summary>YOLOv8/YOLO26 ONNX oriented-box inference with exact rotated IoU suppression.</summary>
public sealed class OnnxOrientedDetectionNode : IVisionNodeExecutor
{
    public string Type => "inference.obb";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var source = context.RequireImage("image").Mat;
        if (node.GetBool("crop", false))
            throw new InvalidOperationException("OBB inference with crop=true is unsupported because crop mapping does not preserve box geometry. Set crop=false.");
        var executionProvider = node.GetString("executionProvider", "cpu").Trim().ToLowerInvariant();
        using var net = OnnxInferenceHelpers.LoadNet(node, executionProvider);
        var modelPath = OnnxInferenceHelpers.ResolvePath(node);
        var modelIdentity = OnnxInferenceHelpers.ResolveModelIdentity(node, net);
        var calibrator = OnnxConfidenceCalibrator.FromNode(node);
        var activationMode = OnnxInferenceHelpers.NormalizeActivationMode(node.GetString("activation", "none"));
        if (activationMode == "softmax")
            throw DetectionReasons.Error(DetectionReasons.InvalidParameters, "OBB activation must be none or sigmoid.");
        var inputWidth = node.GetInt("inputWidth", 640);
        var inputHeight = node.GetInt("inputHeight", 640);
        if (inputWidth < 1 || inputHeight < 1) throw new InvalidOperationException("OBB inputWidth/inputHeight must be positive.");
        var inputLayout = node.GetString("inputLayout", "nchw").Trim().ToLowerInvariant();

        Task<OnnxShadowComparison>? shadowTask = OnnxInferenceHelpers.IsShadowEnabled(node)
            ? OnnxInferenceHelpers.StartShadowRunAsync(
                node,
                source,
                (_, outputs) => outputs.Length == 0 ? (null, null) : (null, OnnxInferenceHelpers.ReadFloatTensor(outputs[0], "shadow obb")),
                primaryTotalMs: 0,
                primaryConfidence: null,
                primaryRawValues: null,
                cancellationToken)
            : null;

        var sw = Stopwatch.StartNew();
        using var input = OnnxInferenceHelpers.PrepareInput(net, source, node, (inputWidth, inputHeight), inputLayout: inputLayout).Blob;
        var preprocessTicks = sw.ElapsedTicks;
        cancellationToken.ThrowIfCancellationRequested();

        sw.Restart();
        using var output = OnnxInferenceHelpers.Forward(net, node.GetString("outputName", string.Empty).Trim(), modelPath, cancellationToken);
        var inferenceTicks = sw.ElapsedTicks;
        cancellationToken.ThrowIfCancellationRequested();

        sw.Restart();
        var shape = OnnxInferenceHelpers.Shape(output);
        var values = OnnxInferenceHelpers.ReadFloatTensor(output, "oriented detection");
        var layout = node.GetString("layout", "yolo").Trim().ToLowerInvariant();
        if (layout is "yolo26" or "raw") layout = "yolo";
        if (layout is "end2end" or "xywhr") layout = "xywhr";
        if (layout is not ("yolo" or "xywhr"))
            throw new InvalidOperationException($"Unsupported OBB layout '{layout}'. Supported values are 'yolo' (raw) and 'xywhr' (YOLO26 end-to-end).");
        var tensorOrder = node.GetString("tensorOrder", "auto").Trim().ToLowerInvariant();
        if (tensorOrder is not ("auto" or "channelsfirst" or "channelslast"))
            throw new InvalidOperationException("OBB tensorOrder must be auto, channelsFirst, or channelsLast.");

        var threshold = node.GetDouble("confidenceThreshold", 0.25);
        var nmsThreshold = node.GetDouble("nmsThreshold", 0.45);
        if (!double.IsFinite(threshold) || threshold is < 0 or > 1 || !double.IsFinite(nmsThreshold) || nmsThreshold is < 0 or > 1)
            throw new InvalidOperationException("OBB confidenceThreshold and nmsThreshold must be finite values from 0 to 1.");
        var maxCount = node.GetInt("maxCount", 100);
        if (maxCount is < 1 or > 1000) throw new InvalidOperationException("maxCount must be between 1 and 1000.");
        var coordinates = node.GetString("coordinates", "pixels").Trim().ToLowerInvariant();
        if (coordinates is not ("pixels" or "normalized"))
            throw new InvalidOperationException($"Unsupported OBB coordinates '{coordinates}'. Supported values are 'pixels' and 'normalized'.");
        var letterbox = node.GetBool("letterbox", true);
        var nmsMode = node.GetString("nmsMode", "auto").Trim().ToLowerInvariant();
        if (nmsMode is not ("auto" or "on" or "off"))
            throw new InvalidOperationException("OBB nmsMode must be auto, on, or off.");
        var applyNms = nmsMode == "on" || nmsMode == "auto" && layout == "yolo";

        // A rotated rectangle remains a rotated rectangle through letterbox (uniform scale).
        // A stretch with different X/Y scales turns it into a parallelogram, which Rectangle2D cannot represent.
        var mapping = new LetterboxMapping(source.Width, source.Height, inputWidth, inputHeight, letterbox);
        if (!letterbox && Math.Abs(mapping.ScaleX - mapping.ScaleY) > 1e-6 * Math.Max(mapping.ScaleX, mapping.ScaleY))
            throw new InvalidOperationException("OBB letterbox=false requires source and model input to have the same aspect ratio; enable letterbox to preserve rotated-box geometry.");

        var decoded = layout == "yolo"
            ? InferenceStats.DecodeYoloObb(values, shape, tensorOrder)
            : InferenceStats.DecodeYoloObbXywhr(values, shape);
        var candidates = new List<ObbCandidate>();
        for (var i = 0; i < decoded.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = decoded[i];
            if (!double.IsFinite(item.Score) || item.Score is < 0 or > 1)
                throw new InvalidOperationException($"OBB row {i} has a non-finite score or a score outside [0,1].");
            if (item.ClassId < 0) throw new InvalidOperationException($"OBB row {i} has a negative classId.");
            if (!double.IsFinite(item.AngleRad) || Math.Abs(item.AngleRad) > 1e6)
                throw new InvalidOperationException($"OBB row {i} has a non-finite or out-of-range angle; expected finite radians.");
            var normalizedAngle = item.AngleRad % (2 * Math.PI);
            if (normalizedAngle >= Math.PI) normalizedAngle -= 2 * Math.PI;
            if (normalizedAngle < -Math.PI) normalizedAngle += 2 * Math.PI;
            if (item.Score == 0 || item.Score < threshold) continue; // zero-score padding rows are normal in end-to-end exports
            if (!double.IsFinite(item.CenterX) || !double.IsFinite(item.CenterY) || !double.IsFinite(item.Width) || !double.IsFinite(item.Height) ||
                item.Width <= 0 || item.Height <= 0)
                throw new InvalidOperationException($"OBB row {i} has non-finite geometry, angle, or a non-positive width/height.");

            var cx = item.CenterX; var cy = item.CenterY; var width = item.Width; var height = item.Height;
            if (coordinates == "normalized")
            {
                cx *= inputWidth; cy *= inputHeight; width *= inputWidth; height *= inputHeight;
            }
            cx = mapping.ToSourceX(cx); cy = mapping.ToSourceY(cy);
            width /= mapping.ScaleX; height /= mapping.ScaleY;
            var corners = InferenceStats.OrientedBoxCorners(cx, cy, width, height, normalizedAngle);
            candidates.Add(new ObbCandidate(cx, cy, width, height, normalizedAngle, item.Score, item.ClassId, corners));
        }

        var kept = new List<ObbCandidate>();
        var truncated = InferenceNmsCap.Fill(candidates.OrderByDescending(x => x.Score), maxCount, kept,
            (existing, candidate) => applyNms && existing.Any(x => x.ClassId == candidate.ClassId && BoundsOverlap(x, candidate) &&
                InferenceStats.RotatedBoxIoU(x.CenterX, x.CenterY, x.Width, x.Height, x.AngleRad,
                    candidate.CenterX, candidate.CenterY, candidate.Width, candidate.Height, candidate.AngleRad) > nmsThreshold),
            cancellationToken);

        var labels = OnnxInferenceHelpers.ResolveLabels(node);
        var detections = new List<VisionDetection>(kept.Count);
        var payload = new List<object>(kept.Count);
        var outsideImageCount = 0;
        for (var i = 0; i < kept.Count; i++)
        {
            var item = kept[i];
            if (labels.Length > 0 && item.ClassId >= labels.Length)
                throw new InvalidOperationException($"OBB classId {item.ClassId} is outside the configured labels list ({labels.Length} labels).");
            var minX = item.Corners.Min(p => p.X); var maxX = item.Corners.Max(p => p.X);
            var minY = item.Corners.Min(p => p.Y); var maxY = item.Corners.Max(p => p.Y);
            var perimeter = 2 * (item.Width + item.Height);
            var outsideImage = item.Corners.Any(p => p.X < 0 || p.X > source.Width - 1 || p.Y < 0 || p.Y > source.Height - 1);
            var clippedPolygon = ClipPolygon(item.Corners, source.Width, source.Height);
            var visibleArea = PolygonArea(clippedPolygon);
            if (outsideImage) outsideImageCount++;
            detections.Add(new VisionDetection(i, minX, minY, maxX - minX, maxY - minY,
                item.Width * item.Height, perimeter, perimeter > 0 ? 4 * Math.PI * item.Width * item.Height / (perimeter * perimeter) : 0,
                new VisionCircle(item.CenterX, item.CenterY, Math.Sqrt(item.Width * item.Width + item.Height * item.Height) / 2),
                new VisionRectangle2D(item.CenterX, item.CenterY, item.Width, item.Height, item.AngleRad * 180 / Math.PI), item.Score, item.ClassId));
            payload.Add(new
            {
                index = i,
                classId = item.ClassId,
                label = labels.Length > 0 ? labels[item.ClassId] : $"class_{item.ClassId}",
                score = item.Score,
                centerX = item.CenterX,
                centerY = item.CenterY,
                width = item.Width,
                height = item.Height,
                angleRad = item.AngleRad,
                angleDeg = item.AngleRad * 180 / Math.PI,
                bounds = new { x = minX, y = minY, width = maxX - minX, height = maxY - minY },
                polygon = item.Corners.Select(p => new { x = p.X, y = p.Y }).ToArray(),
                clippedPolygon = clippedPolygon.Select(p => new { x = p.X, y = p.Y }).ToArray(),
                visibleArea,
                outsideImage
            });
        }

        var overlay = BuildObbOverlay(source, kept, labels);
        var postprocessTicks = sw.ElapsedTicks;
        var preprocessMs = Math.Round(preprocessTicks * 1000.0 / Stopwatch.Frequency, 3);
        var inferenceMs = Math.Round(inferenceTicks * 1000.0 / Stopwatch.Frequency, 3);
        var postprocessMs = Math.Round(postprocessTicks * 1000.0 / Stopwatch.Frequency, 3);
        var totalMs = Math.Round(preprocessMs + inferenceMs + postprocessMs, 3);

        OnnxShadowComparison? shadowResult = null;
        if (shadowTask is not null)
        {
            var rawShadow = await shadowTask.ConfigureAwait(false);
            var maxConf = kept.Count > 0 ? kept.Max(x => x.Score) : (double?)null;
            shadowResult = OnnxInferenceHelpers.FinalizeShadowComparison(rawShadow, totalMs, maxConf, values);
        }

        var diagnostics = CoordinateValidation.Diagnostics(Type,
            ("modelPackageId", modelIdentity.ModelPackageId), ("modelVersion", modelIdentity.ModelVersion), ("modelSha256", modelIdentity.ModelSha256),
            ("executionProvider", net.ExecutionProvider), ("providerFallbackReason", net.ProviderFallbackReason),
            ("preprocessMs", preprocessMs), ("inferenceMs", inferenceMs), ("postprocessMs", postprocessMs), ("totalMs", totalMs),
            ("calibrationMode", calibrator.Mode), ("activation", activationMode),
            ("layout", layout), ("count", detections.Count), ("truncated", truncated), ("nmsMode", nmsMode),
            ("outsideImageCount", outsideImageCount),
            ("letterbox", letterbox), ("coordinates", coordinates), ("outputShape", shape),
            ("angleUnit", "radian"), ("angleReferenceAxis", "+x-image-axis"), ("angleRange", "[-pi,pi)"),
            ("scaleX", mapping.ScaleX), ("scaleY", mapping.ScaleY), ("padX", mapping.PadX), ("padY", mapping.PadY),
            ("shadowEnabled", shadowResult?.Enabled ?? false), ("shadowSuccess", shadowResult?.Success));
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["detections"] = VisionValue.Detections(detections),
                ["count"] = VisionValue.Integer(detections.Count),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["warningCount"] = VisionValue.Integer(outsideImageCount),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlay)),
                ["result"] = VisionValue.String(JsonSerializer.Serialize(new { modelPackageId = modelIdentity.ModelPackageId, modelVersion = modelIdentity.ModelVersion, modelSha256 = modelIdentity.ModelSha256, executionProvider = net.ExecutionProvider, providerFallbackReason = net.ProviderFallbackReason, timing = new { preprocessMs, inferenceMs, postprocessMs, totalMs }, calibrationMode = calibrator.Mode, shadow = shadowResult, count = detections.Count, layout, outputShape = shape, nmsApplied = applyNms, outsideImageCount, angleUnit = "radian", angleReferenceAxis = "+x-image-axis", angleRange = "[-pi,pi)", mapping = new { scaleX = mapping.ScaleX, scaleY = mapping.ScaleY, padX = mapping.PadX, padY = mapping.PadY }, detections = payload })),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?> { ["modelPackageId"] = modelIdentity.ModelPackageId, ["modelVersion"] = modelIdentity.ModelVersion, ["modelSha256"] = modelIdentity.ModelSha256, ["executionProvider"] = net.ExecutionProvider, ["providerFallbackReason"] = net.ProviderFallbackReason, ["preprocessMs"] = preprocessMs, ["inferenceMs"] = inferenceMs, ["postprocessMs"] = postprocessMs, ["totalMs"] = totalMs, ["calibrationMode"] = calibrator.Mode, ["shadow"] = shadowResult, ["count"] = detections.Count, ["layout"] = layout, ["nmsApplied"] = applyNms,
                ["warningCount"] = outsideImageCount, ["outsideImageCount"] = outsideImageCount,
                ["nmsMode"] = nmsMode, ["letterbox"] = letterbox, ["coordinates"] = coordinates, ["outputShape"] = shape, ["diagnostics"] = diagnostics });
    }

    /// <summary>Sutherland–Hodgman clip against the image rectangle; fully outside boxes become empty.</summary>
    internal static (double X, double Y)[] ClipPolygon(IReadOnlyList<(double X, double Y)> polygon, int width, int height)
    {
        var points = polygon.ToList();
        points = ClipEdge(points, p => p.X >= 0, (a, b) => IntersectX(a, b, 0));
        points = ClipEdge(points, p => p.X <= width - 1, (a, b) => IntersectX(a, b, width - 1));
        points = ClipEdge(points, p => p.Y >= 0, (a, b) => IntersectY(a, b, 0));
        points = ClipEdge(points, p => p.Y <= height - 1, (a, b) => IntersectY(a, b, height - 1));
        return points.ToArray();
    }

    private static List<(double X, double Y)> ClipEdge(List<(double X, double Y)> input,
        Func<(double X, double Y), bool> inside, Func<(double X, double Y), (double X, double Y), (double X, double Y)> intersect)
    {
        var output = new List<(double X, double Y)>(input.Count + 2);
        if (input.Count == 0) return output;
        var previous = input[^1];
        var previousInside = inside(previous);
        foreach (var current in input)
        {
            var currentInside = inside(current);
            if (currentInside)
            {
                if (!previousInside) output.Add(intersect(previous, current));
                output.Add(current);
            }
            else if (previousInside) output.Add(intersect(previous, current));
            previous = current;
            previousInside = currentInside;
        }
        return output;
    }

    private static (double X, double Y) IntersectX((double X, double Y) a, (double X, double Y) b, double x)
    {
        var t = (x - a.X) / (b.X - a.X);
        return (x, a.Y + t * (b.Y - a.Y));
    }

    private static (double X, double Y) IntersectY((double X, double Y) a, (double X, double Y) b, double y)
    {
        var t = (y - a.Y) / (b.Y - a.Y);
        return (a.X + t * (b.X - a.X), y);
    }

    private static double PolygonArea(IReadOnlyList<(double X, double Y)> polygon)
    {
        if (polygon.Count < 3) return 0;
        var sum = 0d;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(sum) / 2;
    }

    private static bool BoundsOverlap(ObbCandidate a, ObbCandidate b) =>
        a.Right > b.Left && b.Right > a.Left && a.Bottom > b.Top && b.Bottom > a.Top;

    private static Mat BuildObbOverlay(Mat source, IReadOnlyList<ObbCandidate> boxes, string[] labels)
    {
        var overlay = InferenceImageAlgorithms.ToBgrOverlay(source, "OBB overlay");
        try
        {

            for (var i = 0; i < boxes.Count; i++)
            {
                var box = boxes[i];
                var polygon = ClipPolygon(box.Corners, source.Width, source.Height);
                if (polygon.Length < 3) continue;
                var color = InferenceStats.SegmentationColorBgr(box.ClassId + 1);
                var scalar = new Scalar(color.B, color.G, color.R);
                var points = polygon.Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
                for (var edge = 0; edge < points.Length; edge++)
                    Cv2.Line(overlay, points[edge], points[(edge + 1) % points.Length], scalar, 2, LineTypes.AntiAlias);
                var label = labels.Length > box.ClassId ? labels[box.ClassId] : $"class_{box.ClassId}";
                if (label.Any(character => character > 127)) label = $"class_{box.ClassId}"; // OpenCV Hershey fonts are ASCII-only.
                var text = $"{label} {box.Score:0.00} {box.AngleRad * 180 / Math.PI:0.0}deg";
                var textX = (int)Math.Round(Math.Clamp(polygon.Min(p => p.X), 0, source.Width - 1));
                var textY = (int)Math.Round(Math.Clamp(polygon.Min(p => p.Y) - 5, 16, Math.Max(16, source.Height - 1)));
                Cv2.PutText(overlay, text, new Point(textX, textY),
                    HersheyFonts.HersheySimplex, 0.45, scalar, 1, LineTypes.AntiAlias);
            }
            return overlay;
        }
        catch { overlay.Dispose(); throw; }
    }

    private sealed record ObbCandidate(double CenterX, double CenterY, double Width, double Height, double AngleRad, double Score, int ClassId, (double X, double Y)[] Corners)
    {
        public double Left => Corners.Min(p => p.X);
        public double Right => Corners.Max(p => p.X);
        public double Top => Corners.Min(p => p.Y);
        public double Bottom => Corners.Max(p => p.Y);
    }
}
