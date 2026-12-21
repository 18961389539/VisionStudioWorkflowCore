using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 通用 JLVision 图像算子节点：用 <c>operator</c> 选择底层 <see cref="JlImage"/> 算子。
/// 支持算子分组约束（operatorGroup）、逐算子参数校验、JLVision/OpenCV 差异说明、
/// 原生错误码、ROI/Domain 作用域以及跨平台 OpenCV 回归对比。
/// </summary>
public sealed class JLVisionImageOpNode : IVisionNodeExecutor
{
    public string Type => "jlvision.imageOp";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = node.GetString("operator", "abs").Trim();
        var op = JlImageOperations.Resolve(key);
        var actualGroup = ResolveOperatorGroup(key, op.NeedsStructuringElement);
        var requestedGroup = node.GetString("operatorGroup", "all").Trim().ToLowerInvariant();
        if (requestedGroup is not ("all" or "arithmetic" or "trigonometry" or "bitwise" or "filter" or "morphology" or "channel" or "spatial"))
            throw new InvalidOperationException("jlvision.imageOp operatorGroup must be all, arithmetic, trigonometry, bitwise, filter, morphology, channel or spatial.");
        if (requestedGroup != "all" && !string.Equals(requestedGroup, actualGroup, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"jlvision.imageOp operator '{key}' belongs to group '{actualGroup}', not '{requestedGroup}'.");

        var preferredStandardNode = JlVisionPreferredEntries.All
            .FirstOrDefault(e => e.NodeType == "jlvision.imageOp" && string.Equals(e.OperationKey, key, StringComparison.Ordinal))
            .Preferred ?? "";
        var openCvDifferenceNote = DescribeOpenCvDifference(key, actualGroup);
        var compareWithOpenCv = node.GetBool("compareWithOpenCv", false);

        // 生成器算子不读输入图（IgnoresInput）：跳过 RequireImage，执行时用空句柄占位。
        // genImageProto 是模板式生成（输出尺寸跟输入图），仍走必填路径。
        VisionImage? source = op.IgnoresInput ? null : context.RequireImage("image");
        if (source is not null && source.Mat.Empty())
            throw new InvalidOperationException("jlvision.imageOp requires a non-empty image.");

        var maxOutputPixels = node.GetInt("maxOutputPixels", 100_000_000);
        if (maxOutputPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("jlvision.imageOp maxOutputPixels must be within 1000..500000000.");

        OperatorParameterForms.Validate(node);
        if (ImageOperationGeometry.IsSpatial(node))
        {
            var spatialRes = ImageOperationGeometry.Execute(source!, node, key, cancellationToken, maxOutputPixels);
            var spatialOutputs = new Dictionary<string, VisionValue>(spatialRes.Outputs, StringComparer.OrdinalIgnoreCase)
            {
                ["operatorGroup"] = VisionValue.String(actualGroup),
                ["preferredStandardNode"] = VisionValue.String(preferredStandardNode),
                ["openCvDifferenceNote"] = VisionValue.String(openCvDifferenceNote),
                ["nativeErrorCode"] = VisionValue.Integer(0),
                ["algorithmBackend"] = VisionValue.String("jlvision")
            };
            return ValueTask.FromResult(new NodeExecutorResult(spatialOutputs, spatialRes.Summary, spatialRes.Overlays));
        }

        // 参数守卫：把所有共用数值参数先做有限性校验，避免原生算子拿到 NaN/Inf 才报错。
        CoordinateValidation.RequireNonEmpty(key, "operator");
        var size = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "size", 3), "size");
        var size2 = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "size2", 3), "size2");
        var mult = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "mult", 1), "mult");
        var offset = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "offset", 0), "offset");
        var threshold = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "threshold", 128), "threshold");
        var count = node.GetInt("count", 1);
        var mode = node.GetString("mode", "byte").Trim();
        var lutJson = node.GetString("lutJson", JsonSerializer.Serialize(Enumerable.Range(0, 256)));
        ValidateOperatorParameters(key, actualGroup, size, size2, mult, offset, count, mode, lutJson);

        if (source is not null && op.Pixels == JlPixelKind.Color && source.Mat.Channels() != 3)
            throw new InvalidOperationException(
                $"JLVision operator '{key}' requires a 3-channel image; the input has {source.Mat.Channels()} channel(s).");
        if (source is not null && op.Pixels is JlPixelKind.Real or JlPixelKind.UnitReal && source.Mat.Depth() != MatType.CV_32F)
            throw new InvalidOperationException(
                $"JLVision operator '{key}' requires a real (CV_32F) image; the input is {source.Mat.Type()}. " +
                "Chain a convertType=real step first (this node exposes convertType as well).");
        if (source is not null && op.Pixels == JlPixelKind.UnitReal && key is "asin" or "acos")
        {
            source.Mat.GetArray(out float[] unitRealSamples);
            var firstInvalid = Array.FindIndex(unitRealSamples, value => !float.IsFinite(value) || value < -1f || value > 1f);
            if (firstInvalid >= 0)
                throw new InvalidOperationException(
                    $"jlvision.imageOp.unitRealDomain: operator '{key}' requires every pixel in [-1, 1]; sample {firstInvalid} is {unitRealSamples[firstInvalid]:0.######}. Normalize the real image first.");
        }
        if (key.StartsWith("genImage", StringComparison.Ordinal))
        {
            var generatedWidth = Math.Max(1, (int)Math.Round(size));
            var generatedHeight = Math.Max(1, (int)Math.Round(size2));
            if ((long)generatedWidth * generatedHeight > maxOutputPixels)
                throw new InvalidOperationException(
                    $"jlvision.imageOp.outputPixelBudgetExceeded: operator '{key}' would allocate {generatedWidth}x{generatedHeight} ({((long)generatedWidth * generatedHeight)} px), above maxOutputPixels={maxOutputPixels}.");
        }

        // Resolve optional ROI and Domain region
        using var ctx = source is not null
            ? PreprocessContract.PrepareFromImage(context, node, Type, source,
                new PreprocessOptions(AllowRoi: true, DefaultBackend: "jlvision"),
                cancellationToken: cancellationToken)
            : null;
        var hasDomain = context.TryGetValue("domain", out var domainVal);
        var domainRegion = hasDomain ? domainVal.Require<VisionRegion>("domain") : null;
        using var domainMask = source is not null
            ? BuildCombinedDomainMask(source.Mat.Size(), ctx?.RoiMask, domainRegion)
            : null;
        if (domainMask is not null && Cv2.CountNonZero(domainMask) <= 0)
            throw new InvalidOperationException("jlvision.imageOp.emptyDomain: ROI/domain selects no pixels.");

        using var third = key is "compose3" or "rgb3ToGray" ? JLVisionImages.FromMat(context.RequireImage("image3").Mat) : null;
        if (third is not null)
        {
            var second = context.RequireImage("image2"); var thirdSource = context.RequireImage("image3");
            if (source!.Mat.Channels() != 1 || second.Mat.Channels() != 1 || thirdSource.Mat.Channels() != 1 ||
                source.Mat.Type() != second.Mat.Type() || source.Mat.Type() != thirdSource.Mat.Type() ||
                source.Width != second.Width || source.Height != second.Height || source.Width != thirdSource.Width || source.Height != thirdSource.Height)
                throw new InvalidOperationException("通道合成需要三张尺寸和像素类型相同的单通道图像。");
        }

        using var primary = source is not null ? JLVisionImages.FromMat(source.Mat) : new JlImage();
        JlImage? ownedSecondary = null;
        JlImage? ownedStructuringElement = null;
        JlImage secondary;
        var secondConnected = false;
        if (context.TryGetValue("image2", out var secondValue) && secondValue.Value is IVisionImage secondImage)
        {
            var secondMat = secondImage.NativeImage as Mat;
            if (secondMat is null || secondMat.Empty())
                throw new InvalidOperationException("jlvision.imageOp received an empty image2 input.");
            ownedSecondary = JLVisionImages.FromMat(secondMat);
            secondary = ownedSecondary;
            secondConnected = true;
        }
        else if (op.NeedsStructuringElement)
        {
            var seSize = Math.Clamp((int)Math.Round(OperatorParameterForms.Number(node, "size", 3)), 1, 63);
            ownedStructuringElement = new JlImage();
            ownedStructuringElement.GenImageConst("byte", seSize, seSize);
            secondary = ownedStructuringElement;
        }
        else
        {
            secondary = primary;
        }

        var args = new JlImageOperatorArgs
        {
            Image = primary,
            Secondary = secondary,
            Third = third,
            LutJson = lutJson,
            Size = size,
            Row = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "row", 0), "row"),
            Column = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "column", 0), "column"),
            Size2 = size2,
            Mult = mult,
            Offset = offset,
            Threshold = threshold,
            Count = Math.Max(0, count),
            Mode = mode
        };

        JlImage? result = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            result = op.Run(args);
            if (result is null)
                throw new InvalidOperationException($"JLVision operator '{key}' returned no image.");

            using var rawMat = JLVisionImages.ToMat(result);
            using var mat = ApplyDomainMask(rawMat, source?.Mat, domainMask);
            using var preview = JLVisionNodeSupport.Preview(mat);

            string? crossPlatformDiffJson = null;
            if (compareWithOpenCv && source is not null)
            {
                var secondaryMat = secondConnected && context.TryGetValue("image2", out var sv) && sv.Value is IVisionImage si
                    ? si.NativeImage as Mat
                    : source.Mat;
                crossPlatformDiffJson = ComputeOpenCvComparison(key, source.Mat, secondaryMat, mat, size, mult, offset);
            }

            var diagnostics = JLVisionNodeSupport.Diagnostics(
                node.Type, "standard", NodeCompletionGuards.CountWarnings(secondConnected ? false : op.NeedsStructuringElement),
                ("operator", key), ("operatorGroup", actualGroup),
                ("preferredStandardNode", preferredStandardNode),
                ("openCvDifferenceNote", openCvDifferenceNote),
                ("nativeErrorCode", 0),
                ("domainApplied", domainMask is not null),
                ("inputWidth", source?.Width ?? 0), ("inputHeight", source?.Height ?? 0),
                ("outputWidth", mat.Width), ("outputHeight", mat.Height));
            var outImage = VisionImage.Own(mat.Clone());
            var validMaskImg = domainMask is not null ? VisionImage.Own(domainMask.Clone()) : null;

            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(outImage),
                ["overlay"] = VisionValue.Image(VisionImage.Own(preview.Clone())),
                ["operator"] = VisionValue.String(key),
                ["operatorGroup"] = VisionValue.String(actualGroup),
                ["preferredStandardNode"] = VisionValue.String(preferredStandardNode),
                ["openCvDifferenceNote"] = VisionValue.String(openCvDifferenceNote),
                ["nativeErrorCode"] = VisionValue.Integer(0),
                ["algorithmBackend"] = VisionValue.String("jlvision"),
                ["width"] = VisionValue.Integer(mat.Width),
                ["height"] = VisionValue.Integer(mat.Height),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            if (crossPlatformDiffJson is not null)
                outputs["crossPlatformDiffJson"] = VisionValue.String(crossPlatformDiffJson);

            var summary = new Dictionary<string, object?>
            {
                ["algorithmBackend"] = "jlvision",
                ["operator"] = key,
                ["operatorGroup"] = actualGroup,
                ["preferredStandardNode"] = preferredStandardNode,
                ["nativeErrorCode"] = 0,
                ["domainApplied"] = domainMask is not null,
                ["operatorLabel"] = op.Label,
                ["parametersUsed"] = op.Note,
                ["secondInputConnected"] = secondConnected,
                ["structuringElement"] = op.NeedsStructuringElement
                    ? (secondConnected ? "input" : "generated")
                    : null,
                ["inputWidth"] = source?.Width ?? 0,
                ["inputHeight"] = source?.Height ?? 0,
                ["outputWidth"] = mat.Width,
                ["outputHeight"] = mat.Height,
                ["pixelType"] = mat.Type().ToString()
            };
            var rawResult = new NodeExecutorResult(outputs, summary);
            return ValueTask.FromResult(ctx is not null
                ? PreprocessContract.Finish(ctx, rawResult, outputImage: outImage, validMaskImage: validMaskImg, algorithmBackend: "jlvision")
                : rawResult);
        }
        catch (JlOperatorException ex)
        {
            throw new InvalidOperationException(
                $"JLVision operator '{key}' failed [nativeErrorCode=0x{ex.HResult:X8}]: {ex.Message} (check pixel type and parameters: {op.Note}).", ex);
        }
        finally
        {
            result?.Dispose();
            ownedSecondary?.Dispose();
            ownedStructuringElement?.Dispose();
        }
    }

    private static string ResolveOperatorGroup(string key, bool needsStructuringElement)
    {
        if (key is "cropPart" or "cropRectangle2" or "cropDomainRel" or "rotateImage" or "zoomImageFactor" or "addBorder" or "changeFormat")
            return "spatial";
        if (needsStructuringElement || key.Contains("gray", StringComparison.OrdinalIgnoreCase) && (key.Contains("Erosion") || key.Contains("Dilation") || key.Contains("Opening") || key.Contains("Closing") || key.Contains("TopHat") || key.Contains("BottomHat") || key.Contains("Skeleton") || key.Contains("Inside")))
            return "morphology";
        if (key is "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "atan2")
            return "trigonometry";
        if (key.StartsWith("bit", StringComparison.Ordinal))
            return "bitwise";
        if (key is "compose3" or "decompose3" or "appendChannel" or "channelsToImage" or "imageToChannels" or "rgb3ToGray" or "rgb1ToGray" or "reduceDomain" or "fullDomain" or "getDomain" or "cropDomain")
            return "channel";
        if (key is "gauss" or "gaussImage" or "mean" or "binomial" or "medianRect" or "sigma" or "laplace" or "laplaceOfGauss" or "sobelAmp" or "smooth" or "equHisto" or "meanImage" or "deviationImage")
            return "filter";
        return "arithmetic";
    }

    private static void ValidateOperatorParameters(string key, string group, double size, double size2, double mult, double offset, int count, string mode, string lutJson)
    {
        if ((group is "filter" or "morphology") && (size < 1 || size > 511 || size2 < 1 || size2 > 511))
            throw new InvalidOperationException($"jlvision.imageOp operator '{key}' requires size and size2 within 1..511.");
        if (key is "bitLshift" or "bitRshift" or "bitSlice" && (count < 0 || count > 31))
            throw new InvalidOperationException($"jlvision.imageOp operator '{key}' requires count within 0..31.");
        if (key == "gamma" && mult <= 0)
            throw new InvalidOperationException("jlvision.imageOp operator 'gamma' requires mult (gamma) > 0.");
        if (key == "convertType" && !string.IsNullOrEmpty(mode) &&
            mode.ToLowerInvariant() is not ("byte" or "uint2" or "int2" or "int4" or "real"))
            throw new InvalidOperationException($"jlvision.imageOp convertType mode '{mode}' must be byte, uint2, int2, int4 or real.");
        if (key is "lut" or "grayLut")
        {
            int[]? lut;
            try { lut = JsonSerializer.Deserialize<int[]>(lutJson); }
            catch (JsonException ex) { throw new InvalidOperationException($"jlvision.imageOp invalid lutJson: {ex.Message}"); }
            if (lut is null || lut.Length != 256 || lut.Any(v => v < 0 || v > 255))
                throw new InvalidOperationException("jlvision.imageOp lutJson must be a JSON array of 256 integers in 0..255.");
        }
    }

    private static string DescribeOpenCvDifference(string key, string group) => group switch
    {
        "filter" => $"JLVision '{key}' operates within the image domain and uses Halcon-style border mirroring/amplitude scaling; OpenCV image.filter/image.gradient uses full-canvas BORDER_DEFAULT and unnormalized Sobel/Laplacian kernels.",
        "morphology" => $"JLVision '{key}' uses gray-value structuring elements (flat or image2); OpenCV image.morphology uses binary/rectangular structuring elements with direct min/max.",
        "spatial" => $"JLVision '{key}' uses pixel-center affine semantics matching VisionRegion/XLD coordinates; OpenCV warpAffine/resize may differ by 0.5px pixel-corner conventions.",
        "channel" => $"JLVision '{key}' preserves domain metadata across channel operations; OpenCV split/merge operates on full dense Mats.",
        _ => $"JLVision '{key}' uses saturating domain-aware pixel arithmetic; OpenCV Mat arithmetic operates on full dense buffers with C++ saturation."
    };

    private static Mat? BuildCombinedDomainMask(Size canvas, Mat? roiMask, VisionRegion? domain)
    {
        if (roiMask is null && domain is null) return null;
        var mask = roiMask is not null
            ? roiMask.Clone()
            : new Mat(canvas.Height, canvas.Width, MatType.CV_8UC1, Scalar.All(255));
        if (domain is null) return mask;

        using var domMask = new Mat(canvas.Height, canvas.Width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var comp in domain.Components)
        {
            foreach (var run in comp.Runs)
            {
                if (run.Row < 0 || run.Row >= canvas.Height) continue;
                var c0 = Math.Max(0, run.StartColumn);
                var c1 = Math.Min(canvas.Width - 1, run.EndColumn);
                if (c1 >= c0)
                    Cv2.Line(domMask, new Point(c0, run.Row), new Point(c1, run.Row), Scalar.All(255), 1);
            }
        }
        Cv2.BitwiseAnd(mask, domMask, mask);
        return mask;
    }

    private static Mat ApplyDomainMask(Mat output, Mat? source, Mat? domainMask)
    {
        if (domainMask is null || source is null || output.Size() != source.Size() || output.Type() != source.Type())
            return output.Clone();
        var masked = source.Clone();
        output.CopyTo(masked, domainMask);
        return masked;
    }

    private static string? ComputeOpenCvComparison(string key, Mat src1, Mat? src2, Mat jlOut, double size, double mult, double offset)
    {
        using var ocv = new Mat();
        switch (key)
        {
            case "invert":
                Cv2.BitwiseNot(src1, ocv);
                break;
            case "absDiff" when src2 is not null && src2.Size() == src1.Size() && src2.Type() == src1.Type():
                Cv2.Absdiff(src1, src2, ocv);
                break;
            case "min" when src2 is not null && src2.Size() == src1.Size() && src2.Type() == src1.Type():
                Cv2.Min(src1, src2, ocv);
                break;
            case "max" when src2 is not null && src2.Size() == src1.Size() && src2.Type() == src1.Type():
                Cv2.Max(src1, src2, ocv);
                break;
            case "gauss":
                var k = Math.Max(3, ((int)Math.Round(size)) | 1);
                Cv2.GaussianBlur(src1, ocv, new Size(k, k), 0);
                break;
            default:
                return JsonSerializer.Serialize(new { compared = false, @operator = key, reason = "no-direct-opencv-reference" });
        }

        if (ocv.Size() != jlOut.Size() || ocv.Type() != jlOut.Type())
            return JsonSerializer.Serialize(new { compared = false, @operator = key, reason = "output-type-mismatch" });

        using var diff = new Mat();
        Cv2.Absdiff(jlOut, ocv, diff);
        var mean = Cv2.Mean(diff);
        Cv2.MinMaxLoc(diff.Channels() == 1 ? diff : diff.Reshape(1), out double _, out double maxDiff);
        var mae = diff.Channels() == 1 ? mean.Val0 : (mean.Val0 + mean.Val1 + mean.Val2) / 3.0;
        return JsonSerializer.Serialize(new { compared = true, @operator = key, mae, maxAbsDiff = maxDiff });
    }
}
