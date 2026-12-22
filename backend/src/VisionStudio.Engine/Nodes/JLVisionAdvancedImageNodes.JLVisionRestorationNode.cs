using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionRestorationNode : IVisionNodeExecutor
{
    public string Type => "jlvision.restoration";

    private static readonly string SupportedAlgorithmsJson = JsonSerializer.Serialize(new
    {
        deblur = new[] { "wiener", "wienerNi" },
        denoise = new[] { "denoiseBilateral", "denoiseNlm" },
        inpaint = new[] { "harmonic", "inpaintingCt", "inpaintingMcf", "inpaintingCed", "inpaintingAniso" },
        psf = new[] { "psfMotion", "psfDefocus" }
    });

    private const string TraceabilityWarningText =
        "Restored image is a synthetic/filtered derivative and must NOT replace the original raw image for audit or metrology traceability.";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var operation = AdvancedJl.Choice(node, "operator", "harmonic",
            "harmonic", "inpaintingCt", "inpaintingMcf", "inpaintingCed", "inpaintingAniso",
            "wiener", "wienerNi", "denoiseBilateral", "denoiseNlm", "psfMotion", "psfDefocus");

        var category = operation switch
        {
            "wiener" or "wienerNi" => "deblur",
            "denoiseBilateral" or "denoiseNlm" => "denoise",
            "psfMotion" or "psfDefocus" => "psf",
            _ => "inpaint"
        };
        var requestedCategory = AdvancedJl.Choice(node, "restorationCategory", "auto", "auto", "deblur", "denoise", "inpaint", "psf");
        if (requestedCategory != "auto" && !string.Equals(requestedCategory, category, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"jlvision.restoration operator '{operation}' belongs to category '{category}', not '{requestedCategory}'.");

        var strengthBlend = AdvancedJl.Number(node, "strengthBlend", 1.0, 0.0, 1.0);
        var maxTextureGain = AdvancedJl.Number(node, "maxTextureGain", 3.0, 1.0, 100.0);
        var hallucinationPolicy = AdvancedJl.Choice(node, "hallucinationPolicy", "warn", "warn", "clamp", "fail");
        var denoiseStrength = AdvancedJl.Number(node, "denoiseStrength", 10.0, 0.1, 100.0);

        var maxIterationsBudget = node.GetInt("maxIterations", 0);
        if (maxIterationsBudget is < 0 or > 100000)
            throw new InvalidOperationException("jlvision.restoration maxIterations must be 0 (operator value) or within 1..100000.");
        var requestedIterations = node.GetInt("iterations", 10);
        if (maxIterationsBudget > 0 && requestedIterations > maxIterationsBudget)
            throw new InvalidOperationException(
                $"jlvision.restoration.iterationBudgetExceeded: iterations={requestedIterations} exceeds maxIterations={maxIterationsBudget}.");
        var timeBudgetMs = node.GetDouble("timeBudgetMs", 0);
        if (!double.IsFinite(timeBudgetMs) || timeBudgetMs is < 0 or > 3_600_000)
            throw new InvalidOperationException("jlvision.restoration timeBudgetMs must be 0 (off) or within 1..3600000.");

        JlImage? image = null; JlImage? second = null; JlImage? third = null; JlRegion? region = null; JlImage? result = null;
        Mat? managedMat = null;
        VisionImage? source = null;
        PreprocessContext? ctx = null;
        var warnings = new List<string>();
        try
        {
            if (operation is "psfMotion" or "psfDefocus")
            {
                result = new JlImage();
                var reference = context.TryGetValue("image", out _) ? context.RequireImage("image") : null;
                var width = reference?.Width ?? AdvancedJl.Integer(node, "width", 31, 1, 4095);
                var height = reference?.Height ?? AdvancedJl.Integer(node, "height", 31, 1, 4095);
                if ((long)width * height > 100000000) throw new InvalidOperationException("模糊核最多支持 100 MP，请降低参考图尺寸。");
                var blur = AdvancedJl.Number(node, "blur", 3, .01, 1000);
                if (operation == "psfMotion") result.GenPsfMotion(width, height, blur, AdvancedJl.Integer(node, "angle", 0, -180, 180), AdvancedJl.Integer(node, "psfType", 3, 1, 5));
                else result.GenPsfDefocus(width, height, blur);
                using var domain = result.GetDomain();
                var energy = domain.Intensity(result, out double _) * width * height;
                if (!double.IsFinite(energy) || energy <= 0) throw new InvalidOperationException("原生模糊核能量无效。");
                var normalized = result.ScaleImage(1 / energy, 0); result.Dispose(); result = normalized;
                managedMat = JLVisionImages.ToMat(result);
            }
            else
            {
                source = context.RequireImage("image");
                if (source.Mat.Empty())
                    throw new InvalidOperationException("jlvision.restoration requires a non-empty image.");
                ctx = PreprocessContract.PrepareFromImage(context, node, Type, source,
                    new PreprocessOptions(AllowRoi: true, DefaultBackend: operation is "denoiseBilateral" or "denoiseNlm" ? "opencv" : "jlvision"),
                    cancellationToken: cancellationToken);

                if (operation is "denoiseBilateral" or "denoiseNlm")
                {
                    managedMat = JlVisionRestorationAlgorithms.RunManagedDenoise(source.Mat, operation, denoiseStrength);
                }
                else
                {
                    image = JLVisionImages.FromMat(source.Mat);
                    if (operation != "wiener")
                    {
                        var mask = context.Require<VisionRegion>("region");
                        if (mask.Width != source.Width || mask.Height != source.Height || mask.Components.Count == 0)
                            throw new InvalidOperationException("修复或噪声区域必须非空并与图像尺寸一致。");
                        using var components = JLVisionRegions.ToNative(mask);
                        region = components.Union1();
                    }
                    if (operation is "wiener" or "wienerNi")
                    {
                        var psf = context.RequireImage("psf");
                        if (psf.Width != source.Width || psf.Height != source.Height || psf.Mat.Type() != MatType.CV_32FC1)
                            throw new InvalidOperationException("维纳复原需要与原图尺寸相同的单通道实数 PSF；请将原图接到模糊核生成节点的 image 输入以自动匹配尺寸。");
                        if (!AdvancedImageValidation.FiniteFloatImage(psf.Mat))
                            throw new InvalidOperationException("模糊核包含 NaN 或无穷值，请重新生成有效的实数 PSF。");
                        second = JLVisionImages.FromMat(psf.Mat);
                    }
                    switch (operation)
                    {
                        case "harmonic": result = image.HarmonicInterpolation(region!, AdvancedJl.Number(node, "precision", .01, 1e-9, 100)); break;
                        case "inpaintingCt": result = image.InpaintingCt(region!, AdvancedJl.Number(node, "epsilon", 5, 1, 20), AdvancedJl.Number(node, "kappa", 25, 0, 100), AdvancedJl.Number(node, "sigma", 1, 0), AdvancedJl.Number(node, "rho", 2, .01), AdvancedJl.Number(node, "channelCoefficient", 1, 1e-9)); break;
                        case "inpaintingMcf": result = image.InpaintingMcf(region!, AdvancedJl.Number(node, "sigma", 1, 0), AdvancedJl.Number(node, "theta", .5, .001, 1), AdvancedJl.Integer(node, "iterations", 10, 1, 10000)); break;
                        case "inpaintingCed": result = image.InpaintingCed(region!, AdvancedJl.Number(node, "sigma", 1, 0), AdvancedJl.Number(node, "rho", 2, .01), AdvancedJl.Number(node, "theta", .5, .001, 1), AdvancedJl.Integer(node, "iterations", 10, 1, 10000)); break;
                        case "inpaintingAniso": result = image.InpaintingAniso(region!, node.GetString("mode", "perona-malik"), AdvancedJl.Number(node, "contrast", 5, .01), AdvancedJl.Number(node, "theta", .5, .001, 1), AdvancedJl.Integer(node, "iterations", 10, 1, 10000), AdvancedJl.Number(node, "rho", 2, .01)); break;
                        case "wienerNi": result = image.WienerFilterNi(second!, region!, AdvancedJl.Integer(node, "maskWidth", 5, 1, 511), AdvancedJl.Integer(node, "maskHeight", 5, 1, 511)); break;
                        case "wiener":
                            var filtered = context.RequireImage("filteredImage");
                            if (filtered.Width != source.Width || filtered.Height != source.Height || filtered.Mat.Type() != source.Mat.Type())
                                throw new InvalidOperationException("平滑参考图必须与原图尺寸、通道数和像素类型一致。");
                            third = JLVisionImages.FromMat(filtered.Mat);
                            result = image.WienerFilter(second!, third);
                            break;
                    }
                    managedMat = JLVisionImages.ToMat(result!);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (timeBudgetMs > 0 && timer.Elapsed.TotalMilliseconds > timeBudgetMs)
                throw new InvalidOperationException(
                    $"jlvision.restoration.timeBudgetExceeded: operator '{operation}' took {timer.Elapsed.TotalMilliseconds:0} ms, above timeBudgetMs={timeBudgetMs:0}. Reduce iterations or the ROI.");

            if (!AdvancedImageValidation.FiniteFloatImage(managedMat))
                throw new InvalidOperationException(
                    $"jlvision.restoration.invalidRestorationResult: operator '{operation}' produced NaN or infinite pixels; the input may not satisfy this model's assumptions.");

            double restorationStrength = 0.0;
            double qualityChange = 0.0;
            double textureGain = 1.0;
            double confidence = 1.0;

            if (source is not null && managedMat.Size() == source.Mat.Size() && managedMat.Type() == source.Mat.Type())
            {
                // Apply strengthBlend if < 1.0
                if (strengthBlend < 1.0 - 1e-9)
                    JlVisionRestorationAlgorithms.BlendInPlace(source.Mat, managedMat, strengthBlend);

                // Apply ROI mask if provided
                if (ctx?.RoiMask is not null)
                    JlVisionRestorationAlgorithms.CompositeWithMaskInPlace(source.Mat, managedMat, ctx.RoiMask);

                // Measure texture gain (spurious texture / hallucination guard)
                var lapBefore = JlVisionRestorationAlgorithms.MeasureLaplacianEnergy(source.Mat, ctx?.RoiMask);
                var lapAfter = JlVisionRestorationAlgorithms.MeasureLaplacianEnergy(managedMat, ctx?.RoiMask);
                textureGain = lapAfter / Math.Max(lapBefore, 1e-6);

                if (textureGain > maxTextureGain)
                {
                    var msg = $"jlvision.restoration.spuriousTextureDetected: textureGain={textureGain:F2} exceeds maxTextureGain={maxTextureGain:F2}.";
                    if (hallucinationPolicy == "fail")
                        throw new InvalidOperationException(msg);
                    if (hallucinationPolicy == "clamp")
                    {
                        var atten = Math.Clamp(maxTextureGain / textureGain, 0.05, 1.0);
                        JlVisionRestorationAlgorithms.BlendInPlace(source.Mat, managedMat, atten);
                        textureGain = JlVisionRestorationAlgorithms.MeasureLaplacianEnergy(managedMat, ctx?.RoiMask) / Math.Max(lapBefore, 1e-6);
                    }
                    warnings.Add(msg);
                }

                // Measure restorationStrength & qualityChange
                restorationStrength = JlVisionRestorationAlgorithms.ComputeRestorationStrength(source.Mat, managedMat, ctx?.RoiMask);
                qualityChange = lapAfter - lapBefore;
                confidence = Math.Clamp(1.0 - (textureGain > maxTextureGain ? 0.35 : 0.0) - (restorationStrength > 0.5 ? 0.2 : 0.0), 0.1, 1.0);
            }

            var outVisionImage = VisionImage.Own(managedMat.Clone());
            outVisionImage.SetMetadata([
                new KeyValuePair<string, string>("isRestoredDerivative", "true"),
                new KeyValuePair<string, string>("notForRawTraceability", "true"),
                new KeyValuePair<string, string>("restorationOperator", operation),
                new KeyValuePair<string, string>("restorationCategory", category)
            ]);

            using var outputs = new AdvancedJl.OwnedOutputs
            {
                ["image"] = VisionValue.Image(outVisionImage)
            };
            outputs["width"] = VisionValue.Integer(outVisionImage.Width);
            outputs["height"] = VisionValue.Integer(outVisionImage.Height);
            outputs["elapsedMs"] = VisionValue.Double(timer.Elapsed.TotalMilliseconds);
            outputs["iterationBudget"] = VisionValue.Integer(maxIterationsBudget);
            outputs["restorationCategory"] = VisionValue.String(category);
            outputs["supportedAlgorithmsJson"] = VisionValue.String(SupportedAlgorithmsJson);
            outputs["restorationStrength"] = VisionValue.Double(restorationStrength);
            outputs["qualityChange"] = VisionValue.Double(qualityChange);
            outputs["confidence"] = VisionValue.Double(confidence);
            outputs["textureGain"] = VisionValue.Double(textureGain);
            outputs["isRestoredDerivative"] = VisionValue.Boolean(true);
            outputs["traceabilityWarning"] = VisionValue.String(TraceabilityWarningText);

            var rawResult = AdvancedJl.Result(node, operation, outputs);
            if (ctx is not null)
            {
                var validMaskImg = ctx.RoiMask is not null ? VisionImage.Own(ctx.RoiMask.Clone()) : null;
                return ValueTask.FromResult(PreprocessContract.Finish(
                    ctx, rawResult, outputImage: outVisionImage, validMaskImage: validMaskImg,
                    algorithmBackend: operation is "denoiseBilateral" or "denoiseNlm" ? "opencv" : "jlvision",
                    warnings: warnings.Count > 0 ? warnings : null));
            }
            return ValueTask.FromResult(rawResult);
        }
        finally
        {
            ctx?.Dispose();
            managedMat?.Dispose();
            result?.Dispose();
            region?.Dispose();
            third?.Dispose();
            second?.Dispose();
            image?.Dispose();
        }
    }

}
