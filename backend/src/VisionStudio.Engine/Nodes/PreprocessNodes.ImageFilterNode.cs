using VisionStudio.Algorithms;
using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using System.Text.Json;

namespace VisionStudio.Engine.Nodes;

public sealed class ImageFilterNode : IVisionNodeExecutor
{
    public string Type => "image.filter";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var method = node.GetString("method", "gaussian").Trim().ToLowerInvariant();
        if (method is not ("mean" or "gaussian" or "median" or "bilateral" or "guided"))
            throw new InvalidOperationException("image.filter method must be mean, gaussian, median, bilateral or guided.");

        var parameterMode = node.GetString("parameterMode", "fixed").Trim().ToLowerInvariant();
        if (parameterMode is not ("fixed" or "adaptive"))
            throw new InvalidOperationException("image.filter parameterMode must be fixed or adaptive.");

        var maxKernelOps = node.GetInt("maxKernelOps", 0);
        if (maxKernelOps < 0)
            throw new InvalidOperationException("image.filter maxKernelOps must be >= 0 (0 disables).");

        var isOpenCvMethod = method is "mean" or "bilateral" or "guided";
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(DefaultBackend: isOpenCvMethod ? "opencv" : "jlvision"),
            cancellationToken: cancellationToken);
        var image = ctx.Source;
        if (method == "median" && (node.GetDouble("sigmaX", 0) != 0 || node.GetDouble("sigmaY", 0) != 0))
            throw new InvalidOperationException("image.filter method=median does not use sigmaX/sigmaY; set both to 0 or switch to gaussian.");

        var requested = node.GetInt("kernelSize", 5);
        if (method != "bilateral" && requested is < 1 or > 31)
            throw new InvalidOperationException("image.filter kernelSize must be between 1 and 31.");

        var effectiveKernel = method == "bilateral"
            ? Math.Max(1, BilateralFilter.ResolveDiameter(node.GetInt("diameter", 0), node.GetDouble("sigmaSpace", 25)))
            : PreprocessImageHelpers.OddKernel(requested, method == "median" ? 3 : 1, 31);
        if (maxKernelOps > 0)
        {
            var ops = (long)image.Width * image.Height * effectiveKernel * effectiveKernel;
            if (ops > maxKernelOps)
                throw new InvalidOperationException(
                    $"image.filter.kernelBudgetExceeded: {image.Width}x{image.Height} with kernel {effectiveKernel} requires {ops} ops, above maxKernelOps={maxKernelOps}.");
        }

        // Adaptive parameter mode: scale kernel / regularization gently from input noise sigma
        var effectiveNode = node;
        if (parameterMode == "adaptive")
        {
            var beforeQ = ctx.QualityBefore ?? PreprocessP1Diagnostics.MeasureQuality(ctx.SourceMat, ctx.RoiMask, cancellationToken);
            var adaptiveKernel = beforeQ.NoiseSigma switch
            {
                > 15 => Math.Min(31, Math.Max(effectiveKernel, 9) | 1),
                > 6 => Math.Min(31, Math.Max(effectiveKernel, 5) | 1),
                _ => Math.Max(3, effectiveKernel | 1)
            };
            var adaptiveSigma = Math.Round(Math.Clamp(beforeQ.NoiseSigma * 0.35, 0.8, 10.0), 3);
            var adaptiveEps = Math.Round(Math.Clamp((beforeQ.NoiseSigma / 255.0) * (beforeQ.NoiseSigma / 255.0) * 4.0, 1e-4, 0.1), 6);
            var clonedParams = node.Parameters is null
                ? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, JsonElement>(node.Parameters, StringComparer.OrdinalIgnoreCase);
            if (method != "bilateral")
                clonedParams["kernelSize"] = JsonSerializer.SerializeToElement(adaptiveKernel);
            if (method == "gaussian" && node.GetDouble("sigmaX", 0) == 0)
                clonedParams["sigmaX"] = JsonSerializer.SerializeToElement(adaptiveSigma);
            if (method == "guided")
                clonedParams["guidedEps"] = JsonSerializer.SerializeToElement(adaptiveEps);
            if (method == "bilateral")
                clonedParams["sigmaColor"] = JsonSerializer.SerializeToElement(Math.Round(Math.Clamp(beforeQ.NoiseSigma * 3.0, 10.0, 150.0), 2));
            effectiveNode = node with { Parameters = clonedParams };
        }

        var beforeEdgeSnapshot = ctx.QualityBefore ?? PreprocessP1Diagnostics.MeasureQuality(ctx.SourceMat, ctx.RoiMask, cancellationToken);

        var inner = method switch
        {
            "mean" => ExecuteMeanFilter(context, effectiveNode, Type, ctx, cancellationToken),
            "guided" => ExecuteGuidedFilter(context, effectiveNode, Type, ctx, cancellationToken),
            "gaussian" => GaussianBlurFilter.Execute(context, effectiveNode, Type, cancellationToken),
            "median" => MedianBlurFilter.Execute(context, effectiveNode, Type, cancellationToken),
            _ => BilateralFilter.Execute(context, effectiveNode, Type, cancellationToken)
        };

        var filteredMat = inner.Outputs["image"].Require<VisionImage>("image").Mat;
        var afterEdgeSnapshot = PreprocessP1Diagnostics.MeasureQuality(filteredMat, ctx.RoiMask, cancellationToken);
        var edgeLossRatio = beforeEdgeSnapshot.Sharpness > 1e-9
            ? Math.Clamp(1.0 - afterEdgeSnapshot.Sharpness / beforeEdgeSnapshot.Sharpness, -10.0, 1.0)
            : 0d;

        var innerDiag = inner.Outputs.TryGetValue("diagnostics", out var innerDiagValue)
            ? innerDiagValue.Require<string>("diagnostics")
            : "{}";
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        using (var document = JsonDocument.Parse(innerDiag))
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name is not ("node" or "valid"))
                    merged[property.Name] = property.Value.Clone();
        merged["method"] = method;
        merged["parameterMode"] = parameterMode;
        merged["edgeLossRatio"] = edgeLossRatio;
        if (method != "bilateral") merged["kernelSize"] = effectiveNode.GetInt("kernelSize", requested);
        merged["width"] = image.Width;
        merged["height"] = image.Height;
        merged["channels"] = image.Mat.Channels();
        var diag = CoordinateValidation.Diagnostics(Type, [.. merged.Select(pair => (pair.Key, pair.Value))]);
        var outputs = new Dictionary<string, VisionValue>(inner.Outputs) { ["diagnostics"] = VisionValue.String(diag) };
        outputs["width"] = VisionValue.Integer(image.Width);
        outputs["height"] = VisionValue.Integer(image.Height);
        outputs["channels"] = VisionValue.Integer(image.Mat.Channels());
        outputs["edgeLossRatio"] = VisionValue.Double(edgeLossRatio);
        JLVisionOperators.MinMax(filteredMat, out double filterMin, out double filterMax);
        var filterMean = JLVisionOperators.Mean(filteredMat);
        outputs["meanIntensity"] = VisionValue.Double(filterMean);
        outputs["minIntensity"] = VisionValue.Double(filterMin);
        outputs["maxIntensity"] = VisionValue.Double(filterMax);
        var outVisionImage = outputs["image"].Require<VisionImage>("image");
        var summary = new Dictionary<string, object?>(inner.Summary)
        {
            ["method"] = method,
            ["parameterMode"] = parameterMode,
            ["edgeLossRatio"] = edgeLossRatio,
            ["diagnostics"] = diag
        };
        return ValueTask.FromResult(PreprocessContract.Finish(ctx, inner with { Outputs = outputs, Summary = summary },
            outputImage: outVisionImage,
            algorithmBackend: isOpenCvMethod ? "opencv" : "jlvision"));
    }

    private static BorderTypes ParseFilterBorder(NodeDefinition node, string nodeType, out string borderName)
    {
        borderName = node.GetString("borderType", "reflect").Trim().ToLowerInvariant();
        return borderName switch
        {
            "default" => BorderTypes.Default,
            "reflect" => BorderTypes.Reflect,
            "reflect101" => BorderTypes.Reflect101,
            "replicate" => BorderTypes.Replicate,
            "constant" => BorderTypes.Constant,
            "wrap" => BorderTypes.Wrap,
            _ => throw new InvalidOperationException($"{nodeType} borderType '{borderName}' is unsupported.")
        };
    }

    private static NodeExecutorResult ExecuteMeanFilter(
        NodeExecutionContext context, NodeDefinition node, string nodeType, PreprocessContext ctx, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var source = ctx.SourceMat;
        var requested = node.GetInt("kernelSize", 5);
        var kernel = PreprocessImageHelpers.OddKernel(requested, 1, 31);
        var border = ParseFilterBorder(node, nodeType, out var borderName);
        if (border == BorderTypes.Wrap) border = BorderTypes.Reflect101;
        var filtered = PreprocessEnhancementAlgorithms.MeanFilter(source, kernel, border);
        var output = PreprocessImageHelpers.ApplyMask(filtered, ctx.RoiMask?.Clone(), cancellationToken);
        var outImg = VisionImage.Own(output);
        var diag = PreprocessP1Diagnostics.Diagnostics(nodeType, "mean",
            [
                .. PreprocessP1Diagnostics.DepthFields(source, output, ctx.ExplicitInputBitDepth, 1d),
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("kernelSize", kernel), ("borderType", borderName)
            ]);
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(outImg),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?> { ["kernelSize"] = kernel, ["borderType"] = borderName, ["diagnostics"] = diag });
    }

    private static NodeExecutorResult ExecuteGuidedFilter(
        NodeExecutionContext context, NodeDefinition node, string nodeType, PreprocessContext ctx, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var source = ctx.SourceMat;
        var requested = node.GetInt("kernelSize", 5);
        var kernel = PreprocessImageHelpers.OddKernel(requested, 3, 31);
        var eps = node.GetDouble("guidedEps", 0.01);
        if (!double.IsFinite(eps) || eps is < 1e-6 or > 1.0)
            throw new InvalidOperationException($"{nodeType} guidedEps must be finite in 1e-6..1.0.");
        var border = ParseFilterBorder(node, nodeType, out var borderName);
        if (border == BorderTypes.Wrap) border = BorderTypes.Reflect101;
        var filtered = PreprocessEnhancementAlgorithms.GuidedFilter(source, kernel, eps, border);
        var output = PreprocessImageHelpers.ApplyMask(filtered, ctx.RoiMask?.Clone(), cancellationToken);
        var outImg = VisionImage.Own(output);
        var diag = PreprocessP1Diagnostics.Diagnostics(nodeType, "guided",
            [
                .. PreprocessP1Diagnostics.DepthFields(source, output, ctx.ExplicitInputBitDepth, 1d),
                ("processingTimeMs", started.Elapsed.TotalMilliseconds),
                ("kernelSize", kernel), ("guidedEps", eps), ("borderType", borderName)
            ]);
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(outImg),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?> { ["kernelSize"] = kernel, ["guidedEps"] = eps, ["borderType"] = borderName, ["diagnostics"] = diag });
    }
}
