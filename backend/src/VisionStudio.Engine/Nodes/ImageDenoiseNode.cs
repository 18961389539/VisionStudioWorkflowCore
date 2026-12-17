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

        var source = context.RequireImage("image");
        var sourceMat = source.Mat;
        if (sourceMat.Empty())
            throw new InvalidOperationException("image.denoise requires a non-empty image.");
        if (sourceMat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException("image.denoise requires an 8-bit image; convert 16-bit or float sources first.");
        if (sourceMat.Channels() is not (1 or 3))
            throw new InvalidOperationException($"image.denoise supports 1 or 3 channel images; received {sourceMat.Channels()}.");

        var mode = node.GetString("mode", "auto").Trim().ToLowerInvariant();
        if (mode is not ("auto" or "gray" or "color"))
            throw new InvalidOperationException("image.denoise mode must be auto, gray or color.");
        if (mode == "gray" && sourceMat.Channels() != 1)
            throw new InvalidOperationException("image.denoise mode=gray requires a single-channel image; use mode=auto or color for BGR input.");
        if (mode == "color" && sourceMat.Channels() != 3)
            throw new InvalidOperationException("image.denoise mode=color requires a 3-channel BGR image; use mode=auto or gray for grayscale input.");

        var useColor = mode == "color" || (mode == "auto" && sourceMat.Channels() == 3);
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

        var roi = ReadRoi(context, node);
        using var mask = roi?.BuildMask(sourceMat.Size(), cancellationToken);
        var roiStats = PreprocessP1Diagnostics.Roi(mask, sourceMat.Size());
        if (roi is not null && roiStats.Count <= 0)
            throw new InvalidOperationException("image.denoise ROI selects no pixels; move or enlarge it.");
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
        var qualityBefore = reportQualityDelta
            ? PreprocessP1Diagnostics.MeasureQuality(sourceMat, mask, cancellationToken)
            : (PreprocessP1Diagnostics.QualitySnapshot?)null;

        Mat? filteredResult = null;
        Mat? output = null;
        try
        {
            // 零强度是恒等变换：不调用 NLM，直接返回 owned 副本，像素与输入逐字节一致。
            filteredResult = zeroStrength
                ? sourceMat.Clone()
                : PreprocessEnhancementAlgorithms.NonLocalMeans(sourceMat, useColor, h, hColor,
                    templateWindowSize, searchWindowSize, filterRegion, cancellationToken);

            if (mask is null)
            {
                output = filteredResult;
                filteredResult = null;
            }
            else
            {
                // ROI 语义：只替换选区内的像素，选区外保持原图，避免把"降噪范围"误解成"裁剪范围"。
                using var inverse = new Mat();
                Cv2.BitwiseNot(mask, inverse);
                output = filteredResult;
                filteredResult = null;
                sourceMat.CopyTo(output, inverse);
            }

            var image = VisionImage.Own(output);
            output = null;
            timer.Stop();
            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var qualityFields = qualityBefore is { } before
                    ? PreprocessP1Diagnostics.QualityDeltaFields(before,
                        PreprocessP1Diagnostics.MeasureQuality(image.Mat, mask, cancellationToken),
                        roi is null ? "full image" : "ROI pixels")
                    : new (string Key, object? Value)[] { ("qualityDeltaReported", false) };
                var diagnostics = PreprocessP1Diagnostics.Diagnostics(Type, "denoise",
                    [
                        .. PreprocessP1Diagnostics.DepthFields(sourceMat, image.Mat, null, 1d),
                        .. qualityFields,
                        ("processingTimeMs", timer.Elapsed.TotalMilliseconds),
                        ("mode", useColor ? "color" : "gray"),
                        ("h", h),
                        ("hColor", useColor ? hColor : null),
                        ("templateWindowSize", templateWindowSize),
                        ("searchWindowSize", searchWindowSize),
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
                    ["diagnostics"] = VisionValue.String(diagnostics)
                };
                if (mask is not null) outputValues["roiMask"] = VisionValue.Image(VisionImage.Own(mask.Clone()));
                return new NodeExecutorResult(outputValues,
                    new Dictionary<string, object?>
                    {
                        ["mode"] = useColor ? "color" : "gray",
                        ["h"] = h,
                        ["hColor"] = useColor ? hColor : null,
                        ["templateWindowSize"] = templateWindowSize,
                        ["searchWindowSize"] = searchWindowSize,
                        ["roiApplied"] = roi is not null,
                        ["width"] = image.Width,
                        ["height"] = image.Height,
                        ["channels"] = image.Mat.Channels(),
                        ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                        ["algorithmBackend"] = "opencv",
                        ["diagnostics"] = diagnostics
                    });
            }, cancellationToken));
        }
        finally
        {
            filteredResult?.Dispose();
            output?.Dispose();
        }
    }

    private static VisionRoi? ReadRoi(NodeExecutionContext context, NodeDefinition node) =>
        context.TryGetValue("roi", out var value) ? value.Require<VisionRoi>("roi") : node.GetRoi();
}
