using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 非局部均值降噪（image.denoise，2026-10-27）。
///
/// 现有 `image.blur.gaussian` / `image.blur.median` 只能做邻域平滑；对低照、高感、DPM 点阵
/// 这类"噪声颗粒大但边缘必须保留"的图像，高斯会同时糊掉边缘，中值只能压椒盐。OpenCV 5 的
/// fastNlMeansDenoising / fastNlMeansDenoisingColored 用图像块相似度降噪，适合作为测量前的
/// 可选预处理。节点只接受 8 位 1/3 通道输入（OpenCV NLM 的契约），16 位/浮点请先转换。
/// </summary>
public sealed class ImageDenoiseNode : IVisionNodeExecutor
{
    public string Type => "image.denoise";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedChannels: [1, 3], AllowedDepths: [MatType.CV_8U, MatType.CV_16U], DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        var sourceMat = ctx.SourceMat;

        var mode = node.GetString("mode", "auto").Trim().ToLowerInvariant();
        if (mode is not ("auto" or "gray" or "color"))
            throw new InvalidOperationException("image.denoise mode must be auto, gray or color.");
        if (mode == "gray" && sourceMat.Channels() != 1)
            throw new InvalidOperationException("image.denoise mode=gray requires a single-channel image; use mode=auto or color for BGR input.");
        if (mode == "color" && sourceMat.Channels() != 3)
            throw new InvalidOperationException("image.denoise mode=color requires a 3-channel BGR image; use mode=auto or gray for grayscale input.");

        var useColor = mode == "color" || (mode == "auto" && sourceMat.Channels() == 3);
        var algorithm = node.GetString("algorithm", "nlm").Trim().ToLowerInvariant();
        if (algorithm is not ("nlm" or "nativenlm" or "residualnlm" or "guided" or "bilateral" or "anisotropic" or "wavelet" or "temporal" or "depthaware"))
            throw new InvalidOperationException("image.denoise algorithm must be nlm, residualNlm, guided, bilateral, anisotropic, wavelet, temporal, or depthAware.");
        if (algorithm == "nativenlm") algorithm = "nlm";
        var priority = node.GetString("priority", "auto").Trim().ToLowerInvariant();
        if (priority is not ("auto" or "speed" or "precision"))
            throw new InvalidOperationException("image.denoise priority must be auto, speed, or precision.");
        var effectivePriority = priority == "auto"
            ? (sourceMat.Depth() == MatType.CV_16U ? "precision" : "speed")
            : priority;
        var h = node.GetDouble("h", 3);
        if (!double.IsFinite(h) || h is < 0 or > 100)
            throw new InvalidOperationException("image.denoise h must be finite and within 0..100.");
        var hColor = useColor ? node.GetDouble("hColor", 3) : 0;
        if (useColor && (!double.IsFinite(hColor) || hColor is < 0 or > 100))
            throw new InvalidOperationException("image.denoise hColor must be finite and within 0..100.");
        var templateWindowSize = node.GetInt("templateWindowSize", 7);
        if (templateWindowSize is < 3 or > 99 || templateWindowSize % 2 == 0)
            throw new InvalidOperationException("image.denoise templateWindowSize must be an odd integer within 3..99.");
        var searchWindowSize = node.GetInt("searchWindowSize", 21);
        if (searchWindowSize is < 3 or > 255 || searchWindowSize % 2 == 0)
            throw new InvalidOperationException("image.denoise searchWindowSize must be an odd integer within 3..255.");
        if (searchWindowSize < templateWindowSize)
            throw new InvalidOperationException($"image.denoise requires searchWindowSize >= templateWindowSize; received search={searchWindowSize}, template={templateWindowSize}.");
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("image.denoise maxPixels must be within 1000..500000000.");
        var totalPixels = (long)sourceMat.Width * sourceMat.Height;
        if (totalPixels > maxPixels)
            throw new InvalidOperationException(
                $"image.denoise.pixelBudgetExceeded: image is {sourceMat.Width}x{sourceMat.Height} ({totalPixels} px), above maxPixels={maxPixels}.");

        var strengthMode = node.GetString("strengthMode", "fixed").Trim().ToLowerInvariant();
        if (strengthMode is not ("fixed" or "auto"))
            throw new InvalidOperationException("image.denoise strengthMode must be fixed or auto.");
        var maxTimeMs = node.GetDouble("maxTimeMs", 0);
        if (!double.IsFinite(maxTimeMs) || maxTimeMs is < 0 or > 60_000)
            throw new InvalidOperationException("image.denoise maxTimeMs must be finite in 0..60000.");
        var maxDetailLoss = node.GetDouble("maxDetailLoss", 0);
        if (!double.IsFinite(maxDetailLoss) || maxDetailLoss is < 0 or > 1)
            throw new InvalidOperationException("image.denoise maxDetailLoss must be finite in 0..1.");
        var defectPolicy = node.GetString("defectProtectionPolicy", "warn").Trim().ToLowerInvariant();
        if (defectPolicy is not ("warn" or "fail"))
            throw new InvalidOperationException("image.denoise defectProtectionPolicy must be warn or fail.");

        var roi = ReadRoi(context, node);
        using var mask = roi?.BuildMask(sourceMat.Size(), cancellationToken);
        var roiStats = PreprocessP1Diagnostics.Roi(mask, sourceMat.Size());
        if (roi is not null && roiStats.Count <= 0)
            throw new InvalidOperationException("image.denoise ROI selects no pixels; move or enlarge it.");

        var beforeSnapshot = MeasureQualityWithBitDepth(sourceMat, mask, ctx.ExplicitInputBitDepth, cancellationToken);
        if (strengthMode == "auto")
        {
            h = Math.Round(Math.Clamp(beforeSnapshot.NoiseSigma * 0.85, 1.0, 25.0), 2);
            if (useColor) hColor = h;
        }

        var zeroStrength = h == 0 && (!useColor || hColor == 0);
        Rect? filterRegion = null;
        if (!zeroStrength && roi is not null && roiStats.Count < totalPixels)
        {
            // 搜索窗半径加模板窗半径决定真实依赖域；用 searchWindowSize 作 halo 足够覆盖。
            var halo = searchWindowSize;
            var bounds = roiStats.Bounds;
            var left = Math.Max(0, bounds.X - halo);
            var top = Math.Max(0, bounds.Y - halo);
            var right = Math.Min(sourceMat.Width, bounds.Right + halo);
            var bottom = Math.Min(sourceMat.Height, bounds.Bottom + halo);
            if (right > left && bottom > top) filterRegion = new Rect(left, top, right - left, bottom - top);
        }
        var filterRegionPixels = filterRegion is { } region ? (long)region.Width * region.Height : totalPixels;
        cancellationToken.ThrowIfCancellationRequested();
        var reportQualityDelta = node.GetBool("reportQualityDelta", false);
        var qualityBefore = reportQualityDelta ? beforeSnapshot : (PreprocessP1Diagnostics.QualitySnapshot?)null;

        using var timeBudgetCts = maxTimeMs > 0 ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        if (timeBudgetCts is not null) timeBudgetCts.CancelAfter(TimeSpan.FromMilliseconds(maxTimeMs));
        var effectiveToken = timeBudgetCts?.Token ?? cancellationToken;

        List<Mat>? temporalFrames = null;
        if (algorithm == "temporal" && context.TryGetValue("frameSet", out var frameSetVal) && frameSetVal.Value is IVisionFrameSet frameSet)
        {
            temporalFrames = new List<Mat>(frameSet.Images.Count);
            foreach (var f in frameSet.Images.Values)
            {
                if (f is VisionImage vi && !vi.Mat.Empty())
                    temporalFrames.Add(vi.Mat);
            }
        }

        Mat? filteredResult = null;
        Mat? output = null;
        try
        {
            try
            {
                if (zeroStrength)
                {
                    filteredResult = sourceMat.Clone();
                }
                else
                {
                    filteredResult = HighBitDepthDenoiseAlgorithms.Run(
                        sourceMat, ctx.ExplicitInputBitDepth, algorithm, priority, useColor, h, hColor,
                        templateWindowSize, searchWindowSize, filterRegion, temporalFrames, effectiveToken);
                }
            }
            catch (OperationCanceledException) when (timeBudgetCts is not null && !cancellationToken.IsCancellationRequested && timeBudgetCts.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    $"image.denoise.timeBudgetExceeded: processing exceeded maxTimeMs={maxTimeMs:0.##}ms.");
            }

            if (maxTimeMs > 0 && timer.Elapsed.TotalMilliseconds > maxTimeMs)
                throw new InvalidOperationException(
                    $"image.denoise.timeBudgetExceeded: elapsed {timer.Elapsed.TotalMilliseconds:0.##}ms exceeded maxTimeMs={maxTimeMs:0.##}ms.");

            if (mask is null)
            {
                output = filteredResult;
                filteredResult = null;
            }
            else
            {
                // ROI 语义：只替换选区内的像素，选区外保持原图，避免把"降噪范围"误解成"裁剪范围"。
                using var inverse = PreprocessEnhancementAlgorithms.InvertMask(mask);
                output = filteredResult;
                filteredResult = null;
                sourceMat.CopyTo(output, inverse);
            }

            var afterSnapshot = MeasureQualityWithBitDepth(output, mask, ctx.ExplicitInputBitDepth, cancellationToken);
            var noiseBefore = beforeSnapshot.NoiseSigma;
            var noiseAfter = afterSnapshot.NoiseSigma;
            var noiseDelta = noiseAfter - noiseBefore;
            var (edgeShiftPx, maxEdgeShiftPx) = zeroStrength
                ? (0d, 0d)
                : HighBitDepthDenoiseAlgorithms.MeasureEdgeShiftPx(sourceMat, output, mask, cancellationToken);
            var effectiveBitDepth = sourceMat.Depth() == MatType.CV_16U
                ? (ctx.ExplicitInputBitDepth is >= 8 and <= 16 ? ctx.ExplicitInputBitDepth.Value : 16)
                : 8;
            var canonicalAlgorithm = algorithm switch
            {
                "residualnlm" => "residualNlm",
                "depthaware" => "depthAware",
                _ => algorithm
            };
            var noiseReduction = noiseBefore > 1e-9
                ? Math.Clamp(1.0 - noiseAfter / noiseBefore, -10.0, 1.0)
                : 0d;
            var edgeRetention = beforeSnapshot.Sharpness > 1e-9
                ? Math.Clamp(afterSnapshot.Sharpness / beforeSnapshot.Sharpness, 0.0, 2.0)
                : 1.0;
            var detailLoss = Math.Clamp(1.0 - edgeRetention, 0.0, 1.0);

            var warnings = new List<string>();
            if (maxDetailLoss > 0 && detailLoss > maxDetailLoss)
            {
                if (defectPolicy == "fail")
                {
                    output.Dispose();
                    output = null;
                    throw new InvalidOperationException(
                        $"image.denoise.defectProtection: detailLoss={detailLoss:0.###} exceeded maxDetailLoss={maxDetailLoss:0.###}; reduce h or templateWindowSize.");
                }
                warnings.Add($"excess-detail-loss:{detailLoss:0.###}");
            }
            else if (h > 20 && detailLoss > 0.35)
            {
                warnings.Add($"over-smoothing-defect-risk:{detailLoss:0.###}");
            }

            var image = VisionImage.Own(output);
            output = null;
            timer.Stop();
            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var qualityFields = qualityBefore is { } before
                    ? PreprocessP1Diagnostics.QualityDeltaFields(before, afterSnapshot,
                        roi is null ? "full image" : "ROI pixels")
                    : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
                var diagnostics = PreprocessP1Diagnostics.Diagnostics(Type, "denoise",
                    [
                        .. PreprocessP1Diagnostics.DepthFields(sourceMat, image.Mat, ctx.ExplicitInputBitDepth, 1d),
                        .. qualityFields,
                        ("processingTimeMs", timer.Elapsed.TotalMilliseconds),
                        ("mode", useColor ? "color" : "gray"),
                        ("algorithm", canonicalAlgorithm),
                        ("priority", effectivePriority),
                        ("effectiveBitDepth", effectiveBitDepth),
                        ("strengthMode", strengthMode),
                        ("h", h),
                        ("hColor", useColor ? hColor : null),
                        ("templateWindowSize", templateWindowSize),
                        ("searchWindowSize", searchWindowSize),
                        ("noiseBefore", noiseBefore),
                        ("noiseAfter", noiseAfter),
                        ("noiseDelta", noiseDelta),
                        ("noiseReduction", noiseReduction),
                        ("edgeRetention", edgeRetention),
                        ("edgeShiftPx", edgeShiftPx),
                        ("maxEdgeShiftPx", maxEdgeShiftPx),
                        ("detailLoss", detailLoss),
                        ("maxTimeMs", maxTimeMs),
                        ("maxDetailLoss", maxDetailLoss),
                        ("defectProtectionPolicy", defectPolicy),
                        ("windowRelation", "searchWindowSize >= templateWindowSize"),
                        ("identitySkipped", zeroStrength),
                        ("filterRegion", filterRegion is { } filteredRegion ? $"{filteredRegion.X},{filteredRegion.Y},{filteredRegion.Width},{filteredRegion.Height}" : "full-image"),
                        ("filterRegionPixels", filterRegionPixels), ("maxPixels", maxPixels),
                        ("roiApplied", roi is not null), ("roiPixelCount", roiStats.Count),
                        ("roiBounds", $"{roiStats.Bounds.X},{roiStats.Bounds.Y},{roiStats.Bounds.Width},{roiStats.Bounds.Height}"),
                        ("roiComposite", "hard mask; pixels outside ROI are unchanged; roiMask exposes the exact valid domain"),
                        ("width", image.Width),
                        ("height", image.Height),
                        ("channels", image.Mat.Channels()),
                        ("elapsedMs", timer.Elapsed.TotalMilliseconds)
                    ]);
                var outputValues = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(image),
                    ["width"] = VisionValue.Integer(image.Width),
                    ["height"] = VisionValue.Integer(image.Height),
                    ["channels"] = VisionValue.Integer(image.Mat.Channels()),
                    ["noiseBefore"] = VisionValue.Double(noiseBefore),
                    ["noiseAfter"] = VisionValue.Double(noiseAfter),
                    ["noiseDelta"] = VisionValue.Double(noiseDelta),
                    ["noiseReduction"] = VisionValue.Double(noiseReduction),
                    ["edgeRetention"] = VisionValue.Double(edgeRetention),
                    ["edgeShiftPx"] = VisionValue.Double(edgeShiftPx),
                    ["maxEdgeShiftPx"] = VisionValue.Double(maxEdgeShiftPx),
                    ["detailLoss"] = VisionValue.Double(detailLoss),
                    ["algorithm"] = VisionValue.String(canonicalAlgorithm),
                    ["priority"] = VisionValue.String(effectivePriority),
                    ["effectiveBitDepth"] = VisionValue.Integer(effectiveBitDepth),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                };
                if (mask is not null) outputValues["roiMask"] = VisionValue.Image(VisionImage.Own(mask.Clone()));
                return PreprocessContract.Finish(ctx, new NodeExecutorResult(outputValues,
                    new Dictionary<string, object?>
                    {
                        ["mode"] = useColor ? "color" : "gray",
                        ["algorithm"] = canonicalAlgorithm,
                        ["priority"] = effectivePriority,
                        ["effectiveBitDepth"] = effectiveBitDepth,
                        ["strengthMode"] = strengthMode,
                        ["h"] = h,
                        ["hColor"] = useColor ? hColor : null,
                        ["templateWindowSize"] = templateWindowSize,
                        ["searchWindowSize"] = searchWindowSize,
                        ["noiseBefore"] = noiseBefore,
                        ["noiseAfter"] = noiseAfter,
                        ["noiseDelta"] = noiseDelta,
                        ["noiseReduction"] = noiseReduction,
                        ["edgeRetention"] = edgeRetention,
                        ["edgeShiftPx"] = edgeShiftPx,
                        ["maxEdgeShiftPx"] = maxEdgeShiftPx,
                        ["detailLoss"] = detailLoss,
                        ["roiApplied"] = roi is not null,
                        ["width"] = image.Width,
                        ["height"] = image.Height,
                        ["channels"] = image.Mat.Channels(),
                        ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                        ["algorithmBackend"] = "opencv",
                        ["diagnostics"] = diagnostics
                    }), outputImage: image, algorithmBackend: "opencv", warnings: warnings);
            }, cancellationToken));
        }
        finally
        {
            filteredResult?.Dispose();
            output?.Dispose();
        }
    }

    private static PreprocessP1Diagnostics.QualitySnapshot MeasureQualityWithBitDepth(
        Mat mat, Mat? mask, int? explicitBits, CancellationToken token)
    {
        if (mat.Depth() == MatType.CV_16U && explicitBits is >= 8 and < 16)
        {
            var maxVal = (1 << explicitBits.Value) - 1;
            using var scaled = new Mat();
            mat.ConvertTo(scaled, MatType.CV_16U, 65535.0 / maxVal);
            return PreprocessP1Diagnostics.MeasureQuality(scaled, mask, token);
        }
        return PreprocessP1Diagnostics.MeasureQuality(mat, mask, token);
    }

    private static VisionRoi? ReadRoi(NodeExecutionContext context, NodeDefinition node) =>
        context.TryGetValue("roi", out var value) ? value.Require<VisionRoi>("roi") : node.GetRoi();
}
