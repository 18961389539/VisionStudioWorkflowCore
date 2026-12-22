using VisionStudio.Algorithms;
using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

public sealed class MorphologyNode : IVisionNodeExecutor
{
    public string Type => "image.morphology";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(DefaultBackend: "jlvision"), cancellationToken: cancellationToken);

        var operation = node.GetString("operation", "open").Trim().ToLowerInvariant();
        var channelPolicy = node.GetString("channelPolicy", "auto").Trim().ToLowerInvariant();
        if (channelPolicy is not ("auto" or "perchannel" or "gray" or "rejectcolor"))
            throw new InvalidOperationException("image.morphology channelPolicy must be auto, perChannel, gray or rejectColor.");
        if (channelPolicy == "rejectcolor" && ctx.SourceMat.Channels() != 1)
            throw new InvalidOperationException($"image.morphology channelPolicy=rejectColor requires a single-channel image; received {ctx.SourceMat.Channels()} channel(s).");

        var maxSafeKernelSize = node.GetInt("maxSafeKernelSize", 0);
        if (maxSafeKernelSize < 0)
            throw new InvalidOperationException("image.morphology maxSafeKernelSize must be >= 0 (0 disables).");
        var mergePolicy = node.GetString("mergePolicy", "warn").Trim().ToLowerInvariant();
        if (mergePolicy is not ("warn" or "fail"))
            throw new InvalidOperationException("image.morphology mergePolicy must be warn or fail.");

        var shape = node.GetString("shape", "rect").Trim().ToLowerInvariant();
        if (shape is not ("rect" or "ellipse" or "cross" or "custom"))
            throw new InvalidOperationException("image.morphology shape must be rect, ellipse, cross or custom.");

        if (operation is "whitetophat" or "blackbottomhat" or "gradient")
        {
            var grayOperation = operation switch
            {
                "whitetophat" => "topHat",
                "blackbottomhat" => "bottomHat",
                _ => "gradient"
            };
            var grayRes = GrayMorphology.Execute(Type, context, node, grayOperation, cancellationToken, applyRoi: true);
            var grayOut = grayRes.Outputs["image"].Require<VisionImage>("image");
            var (fgBeforeG, ccBeforeG) = PreprocessNodeAlgorithms.MeasureForegroundAndComponents(ctx.SourceMat, ctx.RoiMask);
            var (fgAfterG, ccAfterG) = PreprocessNodeAlgorithms.MeasureForegroundAndComponents(grayOut.Mat, ctx.RoiMask);
            var gOutputs = new Dictionary<string, VisionValue>(grayRes.Outputs)
            {
                ["foregroundAreaBefore"] = VisionValue.Integer(fgBeforeG),
                ["foregroundAreaAfter"] = VisionValue.Integer(fgAfterG),
                ["foregroundAreaDelta"] = VisionValue.Integer(fgAfterG - fgBeforeG),
                ["connectedComponentsBefore"] = VisionValue.Integer(ccBeforeG),
                ["connectedComponentsAfter"] = VisionValue.Integer(ccAfterG),
                ["connectedComponentsDelta"] = VisionValue.Integer(ccAfterG - ccBeforeG)
            };
            var kwG = grayRes.Summary.TryGetValue("kernelWidth", out var kwObj) && kwObj is int kwv ? kwv : 15;
            var khG = grayRes.Summary.TryGetValue("kernelHeight", out var khObj) && khObj is int khv ? khv : 15;
            using var gElem = PreprocessNodeAlgorithms.StructuringElement(MorphShapes.Rect, new Size(Math.Max(1, kwG), Math.Max(1, khG)));
            gOutputs["kernelMask"] = VisionValue.Image(VisualizeKernel(gElem));
            return ValueTask.FromResult(PreprocessContract.Finish(ctx, grayRes with { Outputs = gOutputs }, outputImage: grayOut, algorithmBackend: "jlvision"));
        }
        if (operation is not ("erode" or "dilate" or "open" or "close"))
            throw new InvalidOperationException("image.morphology operation must be erode, dilate, open, close, whiteTopHat, blackBottomHat or gradient.");

        var inputMode = node.GetString("inputMode", "auto").Trim().ToLowerInvariant();
        if (inputMode is not ("auto" or "binary" or "gray"))
            throw new InvalidOperationException("image.morphology inputMode must be auto/gray (preserve gray levels) or binary (strict binary normalized to 0/255).");
        var maskSemantics = node.GetString("maskSemantics", "nonzero").Trim().ToLowerInvariant();
        if (maskSemantics is not ("nonzero" or "binaryonly"))
            throw new InvalidOperationException("image.morphology maskSemantics must be nonzero or binaryOnly.");
        var requestedIterations = node.GetInt("iterations", 1);
        if (requestedIterations is < 1 or > 10)
            throw new InvalidOperationException("image.morphology iterations must be within 1..10; out-of-range values are rejected instead of silently clamped.");

        Mat? customElement = null;
        MorphologyKernel kernel;
        if (shape == "custom")
        {
            customElement = ParseCustomKernel(node.GetString("customKernelJson", ""));
            kernel = new MorphologyKernel(
                customElement.Width, customElement.Height, "custom", requestedIterations,
                customElement.Width, customElement.Height, false, false, "customKernelJson", null);
        }
        else
        {
            kernel = MorphologySupport.ResolveBinaryKernel(node, shape, requestedIterations);
        }

        if (maxSafeKernelSize > 0 && Math.Max(kernel.Width, kernel.Height) > maxSafeKernelSize)
        {
            customElement?.Dispose();
            if (mergePolicy == "fail")
                throw new InvalidOperationException(
                    $"image.morphology.kernelTooLarge: kernel {kernel.Width}x{kernel.Height} exceeds maxSafeKernelSize={maxSafeKernelSize} and risks merging adjacent objects.");
        }

        var rawSource = ctx.SourceMat;
        Mat? grayConverted = null;
        var source = rawSource;
        if (channelPolicy == "gray" && rawSource.Channels() != 1)
        {
            grayConverted = PreprocessNodeAlgorithms.ConvertToGray(rawSource);
            source = grayConverted;
        }

        // inputMode=binary 要求严格二值并规范到 0/255；auto/gray 保持灰度语义（auto 不会自动识别二值图）。
        if (inputMode == "binary" && !PreprocessP1Diagnostics.IsBinary(source))
        {
            customElement?.Dispose();
            grayConverted?.Dispose();
            throw new InvalidOperationException("image.morphology inputMode=binary requires a binary image (at most one nonzero value); threshold first or use inputMode=auto/gray to preserve gray levels.");
        }
        if (maskSemantics == "binaryonly" && !PreprocessP1Diagnostics.IsBinary(source))
        {
            customElement?.Dispose();
            grayConverted?.Dispose();
            throw new InvalidOperationException("image.morphology maskSemantics=binaryOnly requires pixels to contain at most one nonzero value; threshold first or select nonzero semantics.");
        }
        var roi = ctx.Roi;
        var started = Stopwatch.StartNew();
        var binaryNormalized = inputMode == "binary";
        Mat? normalizedSource = null;
        Mat? morphed = new Mat();
        Mat? output = null;
        var mask = ctx.RoiMask;
        try
        {
            var effectiveSource = source;
            if (binaryNormalized)
            {
                normalizedSource = new Mat();
                ContourNodeAlgorithms.ThresholdBinary(source, normalizedSource);
                effectiveSource = normalizedSource;
            }
            var (fgBefore, ccBefore) = PreprocessNodeAlgorithms.MeasureForegroundAndComponents(effectiveSource, mask);

            using var element = customElement ?? JLVisionOperators.GetStructuringElement(
                shape switch { "ellipse" => MorphShapes.Ellipse, "cross" => MorphShapes.Cross, _ => MorphShapes.Rect },
                new Size(kernel.Width, kernel.Height));
            customElement = null;
            var target = morphed!;
            switch (operation)
            {
                case "erode": JLVisionOperators.Erode(effectiveSource, target, element, iterations: kernel.Iterations); break;
                case "dilate": JLVisionOperators.Dilate(effectiveSource, target, element, iterations: kernel.Iterations); break;
                case "close": JLVisionOperators.MorphologyEx(effectiveSource, target, MorphTypes.Close, element, iterations: kernel.Iterations); break;
                default: JLVisionOperators.MorphologyEx(effectiveSource, target, MorphTypes.Open, element, iterations: kernel.Iterations); break;
            }
            output = PreprocessImageHelpers.ApplyMask(target, mask, cancellationToken);
            morphed = null;
            if (output.Empty()) throw new InvalidOperationException("image.morphology produced an empty image.");

            var (fgAfter, ccAfter) = PreprocessNodeAlgorithms.MeasureForegroundAndComponents(output, mask);
            var fgDelta = fgAfter - fgBefore;
            var ccDelta = ccAfter - ccBefore;
            var warnings = new List<string>();
            if (maxSafeKernelSize > 0 && Math.Max(kernel.Width, kernel.Height) > maxSafeKernelSize)
                warnings.Add($"kernel-exceeds-safe-size:{kernel.Width}x{kernel.Height}");
            if (operation is "dilate" or "close" && ccBefore > 1 && ccAfter < ccBefore)
            {
                if (mergePolicy == "fail")
                    throw new InvalidOperationException(
                        $"image.morphology.targetMergePrevented: connected components dropped from {ccBefore} to {ccAfter} (kernel {kernel.Width}x{kernel.Height}).");
                warnings.Add($"targets-merged:{ccBefore}->{ccAfter}");
            }

            var (full, roiStats, roiBounds, roiApplied) = MorphologySupport.Measure(output, mask, cancellationToken);
            var diag = PreprocessP1Diagnostics.Diagnostics(Type, "morphology",
                [
                    .. PreprocessP1Diagnostics.DepthFields(rawSource, output, ctx.ExplicitInputBitDepth, 1d),
                    ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                    ("operation", operation), ("channelPolicy", channelPolicy),
                    ("kernelWidth", kernel.Width), ("kernelHeight", kernel.Height),
                    ("kernelSize", kernel.Width == kernel.Height ? kernel.Width : null),
                    ("kernelShape", kernel.Shape), ("kernelArea", kernel.Area),
                    ("requestedKernelWidth", kernel.RequestedWidth), ("requestedKernelHeight", kernel.RequestedHeight),
                    ("kernelWidthAdjusted", kernel.WidthAdjusted), ("kernelHeightAdjusted", kernel.HeightAdjusted),
                    ("kernelAdjusted", kernel.Adjusted), ("kernelParameterSource", kernel.ParameterSource),
                    ("legacyKernelSize", kernel.LegacyRequestedSize), ("iterations", kernel.Iterations),
                    ("shape", shape), ("inputMode", inputMode), ("effectiveInputMode", binaryNormalized ? "binary-normalized" : "gray"),
                    ("binaryNormalized", binaryNormalized), ("maskSemantics", maskSemantics),
                    ("foregroundAreaBefore", fgBefore), ("foregroundAreaAfter", fgAfter), ("foregroundAreaDelta", fgDelta),
                    ("connectedComponentsBefore", ccBefore), ("connectedComponentsAfter", ccAfter), ("connectedComponentsDelta", ccDelta),
                    ("maxSafeKernelSize", maxSafeKernelSize), ("mergePolicy", mergePolicy),
                    ("nonzeroValues", PreprocessP1Diagnostics.NonZeroValues(source)),
                    ("kernelAnchor", "center"), ("borderType", "OpenCV default (reflect101)"),
                    ("openCloseEquivalentToSequential", true), ("colorToGray", "BGR(A)->BT.601 gray for gray operations"),
                    .. MorphologySupport.StatisticsDiagnosticFields(full, roiStats, roiBounds, roiApplied),
                    ("width", output.Width), ("height", output.Height)
                ]);
            var image = VisionImage.Own(output);
            output = null;
            var kernelVis = VisualizeKernel(element);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(image),
                ["foregroundAreaBefore"] = VisionValue.Integer(fgBefore),
                ["foregroundAreaAfter"] = VisionValue.Integer(fgAfter),
                ["foregroundAreaDelta"] = VisionValue.Integer(fgDelta),
                ["connectedComponentsBefore"] = VisionValue.Integer(ccBefore),
                ["connectedComponentsAfter"] = VisionValue.Integer(ccAfter),
                ["connectedComponentsDelta"] = VisionValue.Integer(ccDelta),
                ["kernelMask"] = VisionValue.Image(kernelVis),
                ["diagnostics"] = VisionValue.String(diag)
            };
            var summary = new Dictionary<string, object?>
            {
                ["operation"] = operation, ["channelPolicy"] = channelPolicy,
                ["kernelWidth"] = kernel.Width, ["kernelHeight"] = kernel.Height,
                ["kernelShape"] = kernel.Shape, ["requestedKernelWidth"] = kernel.RequestedWidth,
                ["requestedKernelHeight"] = kernel.RequestedHeight, ["kernelAdjusted"] = kernel.Adjusted,
                ["iterations"] = kernel.Iterations, ["shape"] = shape,
                ["foregroundAreaBefore"] = fgBefore, ["foregroundAreaAfter"] = fgAfter, ["foregroundAreaDelta"] = fgDelta,
                ["connectedComponentsBefore"] = ccBefore, ["connectedComponentsAfter"] = ccAfter, ["connectedComponentsDelta"] = ccDelta,
                ["roi"] = roi?.Type.ToString() ?? "FullImage", ["diagnostics"] = diag
            };
            if (kernel.Width == kernel.Height) summary["kernelSize"] = kernel.Width;
            MorphologySupport.AddStatisticsOutputs(outputs, summary, full, roiStats);
            return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(outputs, summary),
                outputImage: image,
                outputColorSpace: image.Mat.Channels() == 1 ? "gray" : null,
                algorithmBackend: "jlvision",
                warnings: warnings));
        }
        finally
        {
            customElement?.Dispose();
            grayConverted?.Dispose();
            normalizedSource?.Dispose();
            morphed?.Dispose();
            output?.Dispose();
        }
    }

    private static Mat ParseCustomKernel(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("image.morphology shape=custom requires customKernelJson.");
        int[][]? parsed;
        try { parsed = JsonSerializer.Deserialize<int[][]>(json); }
        catch (JsonException ex) { throw new InvalidOperationException($"image.morphology customKernelJson is invalid JSON: {ex.Message}", ex); }
        if (parsed is null || parsed.Length is < 1 or > 63 || parsed.Length % 2 == 0)
            throw new InvalidOperationException("image.morphology customKernelJson must have an odd number of rows in 1..63.");
        var cols = parsed[0]?.Length ?? 0;
        if (cols is < 1 or > 63 || cols % 2 == 0 || parsed.Any(r => r is null || r.Length != cols))
            throw new InvalidOperationException("image.morphology customKernelJson must be rectangular with odd column count in 1..63.");
        var mat = new Mat(parsed.Length, cols, MatType.CV_8UC1);
        var nonzero = 0;
        for (var r = 0; r < parsed.Length; r++)
            for (var c = 0; c < cols; c++)
            {
                var v = parsed[r][c] > 0 ? (byte)1 : (byte)0;
                if (v != 0) nonzero++;
                mat.Set(r, c, v);
            }
        if (nonzero == 0)
        {
            mat.Dispose();
            throw new InvalidOperationException("image.morphology customKernelJson must contain at least one nonzero element.");
        }
        return mat;
    }

    private static VisionImage VisualizeKernel(Mat element)
    {
        var vis = new Mat();
        ContourNodeAlgorithms.ThresholdBinary(element, vis);
        return VisionImage.Own(vis);
    }

}
