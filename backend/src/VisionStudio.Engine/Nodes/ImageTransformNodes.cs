using System.Globalization;
using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using JLVisionLib;

namespace VisionStudio.Engine.Nodes;

public sealed class ImageCropNode : IVisionNodeExecutor
{
    public string Type => "image.crop";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.SourceMat;
        var boundaryMode = node.GetString("boundaryMode", "clip").Trim().ToLowerInvariant();
        if (boundaryMode is not ("clip" or "strict"))
            throw new InvalidOperationException($"image.crop.invalidBoundaryMode: boundaryMode must be clip or strict, got '{boundaryMode}'.");
        var outputMode = node.GetString("outputMode", "tight").Trim().ToLowerInvariant();
        if (outputMode is not ("tight" or "fixed"))
            throw new InvalidOperationException($"image.crop.invalidOutputMode: outputMode must be tight or fixed, got '{outputMode}'.");
        var fixedOutput = outputMode == "fixed";
        var fixedWidth = 0;
        var fixedHeight = 0;
        var edgePadding = true;
        if (fixedOutput)
        {
            fixedWidth = ReadFixedOutputSize(node, "outputWidth", 256);
            fixedHeight = ReadFixedOutputSize(node, "outputHeight", 256);
            var fixedPixels = (long)fixedWidth * fixedHeight;
            if (fixedPixels > 64_000_000)
                throw new InvalidOperationException(
                    $"image.crop.pixelBudgetExceeded: fixed output {fixedWidth}x{fixedHeight} needs {fixedPixels} pixels, above 64000000; reduce outputWidth or outputHeight.");
            edgePadding = node.GetBool("edgePadding", true);
        }

        var angleDeg = node.GetDouble("angleDeg", 0);
        if (!double.IsFinite(angleDeg))
            throw new InvalidOperationException("image.crop angleDeg must be finite.");
        var copyMode = node.GetString("copyMode", "deep").Trim().ToLowerInvariant();
        if (copyMode is not ("deep" or "zerocopy"))
            throw new InvalidOperationException("image.crop copyMode must be deep or zeroCopy.");
        var maxCropPixels = ProtocolFraming.RequireRange(node.GetInt("maxCropPixels", 64_000_000), 1000, 500_000_000, "image.crop maxCropPixels");

        var hasRotatedRect = context.TryGetValue("rotatedRect", out var rotRectVal);
        if (hasRotatedRect)
        {
            var rect2D = rotRectVal.Require<VisionRectangle2D>("rotatedRect");
            return ValueTask.FromResult(ExecuteRotatedRectCrop(ctx, source, rect2D, boundaryMode, maxCropPixels, cancellationToken));
        }

        string roiSource;
        VisionRoi roi;
        if (context.TryGetValue("roi", out var roiValue))
        {
            roi = roiValue.Require<VisionRoi>("roi");
            roiSource = "roiInput";
        }
        else if (node.GetRoi() is { } localRoi)
        {
            roi = localRoi;
            roiSource = "roiParameter";
        }
        else
        {
            var hasLegacyBounds = HasLegacyRectangle(node);
            roi = new VisionRoi(
                VisionRoiType.Rectangle,
                X: node.GetDouble("x", 0),
                Y: node.GetDouble("y", 0),
                Width: node.GetDouble("width", source.Width),
                Height: node.GetDouble("height", source.Height));
            roiSource = hasLegacyBounds ? "legacyRectangle" : "wholeImage";
        }
        ValidateCropRoi(roi, cancellationToken);

        if (Math.Abs(angleDeg) > 1e-6 && roi.Type == VisionRoiType.Rectangle)
        {
            var rect2D = new VisionRectangle2D(
                (roi.X ?? 0) + (roi.Width ?? source.Width) / 2.0,
                (roi.Y ?? 0) + (roi.Height ?? source.Height) / 2.0,
                roi.Width ?? source.Width,
                roi.Height ?? source.Height,
                angleDeg);
            return ValueTask.FromResult(ExecuteRotatedRectCrop(ctx, source, rect2D, boundaryMode, maxCropPixels, cancellationToken));
        }

        var requested = RequestedRoiBounds(roi, cancellationToken);
        var clippedLeft = Math.Max(0, -requested.Left);
        var clippedTop = Math.Max(0, -requested.Top);
        var clippedRight = Math.Max(0, requested.Right - source.Width);
        var clippedBottom = Math.Max(0, requested.Bottom - source.Height);
        var partiallyClipped = clippedLeft > 0 || clippedTop > 0 || clippedRight > 0 || clippedBottom > 0;

        var candidateBounds = CandidateRasterBounds(roi, source.Size(), cancellationToken);
        if (candidateBounds.Width <= 0 || candidateBounds.Height <= 0)
            throw NoSelectedPixels(roi, source.Size());
        if (boundaryMode == "strict" && partiallyClipped)
            throw new InvalidOperationException(
                $"image.crop.roiClipped: {roi.Type} ROI bounds ({requested.Left},{requested.Top})-({requested.Right},{requested.Bottom}) exceed the input image {source.Width}x{source.Height} " +
                $"(clipped left={clippedLeft}, top={clippedTop}, right={clippedRight}, bottom={clippedBottom} px) and boundaryMode=strict forbids partial crops.");

        var useLocalRaster = CanRasterizeAtOffset(roi, candidateBounds.X, candidateBounds.Y, cancellationToken);
        var rasterOriginX = useLocalRaster ? candidateBounds.X : 0;
        var rasterOriginY = useLocalRaster ? candidateBounds.Y : 0;
        var rasterSize = useLocalRaster ? candidateBounds.Size : source.Size();
        using var rasterMask = useLocalRaster
            ? VisionRoiOpenCvExtensions.BuildMaskForRegion(roi, rasterSize, rasterOriginX, rasterOriginY, cancellationToken)
            : roi.BuildMask(source.Size(), cancellationToken);
        using var cropMask = JLVisionOperators.CropBinaryMask(rasterMask, out var localBounds, out var selectedPixels, cancellationToken);
        if (selectedPixels == 0)
            throw NoSelectedPixels(roi, source.Size());
        var bounds = new Rect(rasterOriginX + localBounds.X, rasterOriginY + localBounds.Y, localBounds.Width, localBounds.Height);
        if (fixedOutput && (bounds.Width > fixedWidth || bounds.Height > fixedHeight))
            throw new InvalidOperationException(
                $"image.crop.fixedSizeTooSmall: fixed output {fixedWidth}x{fixedHeight} is smaller than the tight crop {bounds.Width}x{bounds.Height}; enlarge outputWidth/outputHeight or shrink the ROI (scaling is never implicit).");

        var outputWidth = fixedOutput ? fixedWidth : bounds.Width;
        var outputHeight = fixedOutput ? fixedHeight : bounds.Height;
        var cropPixels = (long)outputWidth * outputHeight;
        if (cropPixels > maxCropPixels)
            throw new InvalidOperationException(
                $"image.crop.pixelBudgetExceeded: crop output {outputWidth}x{outputHeight} needs {cropPixels} pixels, above maxCropPixels={maxCropPixels}.");
        var availableWidth = fixedOutput ? Math.Min(outputWidth, Math.Max(0, source.Width - bounds.X)) : bounds.Width;
        var availableHeight = fixedOutput ? Math.Min(outputHeight, Math.Max(0, source.Height - bounds.Y)) : bounds.Height;
        var paddingRight = fixedOutput ? outputWidth - availableWidth : 0;
        var paddingBottom = fixedOutput ? outputHeight - availableHeight : 0;
        var paddedPixels = fixedOutput
            ? (long)outputWidth * outputHeight - (long)availableWidth * availableHeight
            : 0;
        if (fixedOutput && !edgePadding && paddedPixels > 0)
            throw new InvalidOperationException(
                $"image.crop.paddingRequired: fixed output {outputWidth}x{outputHeight} at origin ({bounds.X},{bounds.Y}) needs {paddingRight} px right padding and {paddingBottom} px bottom padding outside the {source.Width}x{source.Height} image; enable edgePadding or reduce the fixed output size.");

        cancellationToken.ThrowIfCancellationRequested();
        var useZeroCopy = copyMode == "zerocopy" && !fixedOutput && roi.Type == VisionRoiType.Rectangle;
        var croppedImage = useZeroCopy
            ? new Mat(source, bounds)
            : new Mat(outputHeight, outputWidth, source.Type(), Scalar.All(0));
        var maskImage = new Mat(outputHeight, outputWidth, cropMask.Type(), Scalar.All(0));
        try
        {
            // 非矩形 ROI 输出紧包围框；区域外清零。BGRA 输入会同时得到透明外区。
            cancellationToken.ThrowIfCancellationRequested();
            using (var maskTarget = new Mat(maskImage, new Rect(0, 0, bounds.Width, bounds.Height)))
                cropMask.CopyTo(maskTarget);
            if (useZeroCopy)
            {
                // Submatrix view shares pixel memory with source without copying.
            }
            else if (!fixedOutput)
            {
                using var sourceCrop = new Mat(source, bounds);
                sourceCrop.CopyTo(croppedImage, cropMask);
            }
            else if (roi.Type == VisionRoiType.Rectangle)
            {
                // 固定尺寸窗口从裁剪原点向右下延伸；窗口内仍落在源图里的像素按真实像素保留，
                // 超出源图的部分补零，并在 roiMask 中保持 0（无效）。
                if (availableWidth > 0 && availableHeight > 0)
                {
                    using var sourceRegion = new Mat(source, new Rect(bounds.X, bounds.Y, availableWidth, availableHeight));
                    using var targetRegion = new Mat(croppedImage, new Rect(0, 0, availableWidth, availableHeight));
                    sourceRegion.CopyTo(targetRegion);
                    using var validMask = new Mat(maskImage, new Rect(0, 0, availableWidth, availableHeight));
                    validMask.SetTo(Scalar.All(255));
                }
            }
            else
            {
                using var sourceCrop = new Mat(source, bounds);
                using var targetRegion = new Mat(croppedImage, new Rect(0, 0, bounds.Width, bounds.Height));
                sourceCrop.CopyTo(targetRegion, cropMask);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var croppedRoi = TranslateRoiToCrop(roi, bounds.X, bounds.Y, cancellationToken);
            var cropDiag = CoordinateValidation.Diagnostics(Type,
                ("sourceWidth", source.Width), ("sourceHeight", source.Height),
                ("x", bounds.X), ("y", bounds.Y), ("width", outputWidth), ("height", outputHeight),
                ("tightWidth", bounds.Width), ("tightHeight", bounds.Height),
                ("roiType", roi.Type.ToString()), ("roiSource", roiSource), ("roiX", roi.X), ("roiY", roi.Y), ("roiWidth", roi.Width), ("roiHeight", roi.Height),
                ("requestedX", requested.Left), ("requestedY", requested.Top),
                ("requestedWidth", requested.Right - requested.Left), ("requestedHeight", requested.Bottom - requested.Top),
                ("partiallyClipped", partiallyClipped),
                ("clippedLeft", clippedLeft), ("clippedTop", clippedTop), ("clippedRight", clippedRight), ("clippedBottom", clippedBottom),
                ("boundaryMode", boundaryMode), ("outputMode", outputMode), ("outputWidth", outputWidth), ("outputHeight", outputHeight),
                ("edgePadding", edgePadding), ("paddingRight", paddingRight), ("paddingBottom", paddingBottom), ("paddedPixels", paddedPixels),
                ("requestedRoi", System.Text.Json.JsonSerializer.Serialize(roi)),
                ("selectedPixels", selectedPixels), ("coordinateConvention", "pixel centers; crop bounds are half-open [x,x+width)"),
                ("boundaryRounding", "rectangle ceil(left/top), ceil(right/bottom); circle/polygon/brush nearest plus antialias padding"),
                ("transformComposition", "apply roi.transform first, then CurrentImage->CropImage translation"),
                ("cropOriginX", bounds.X), ("cropOriginY", bounds.Y));
            var outImg = VisionImage.Own(croppedImage);
            var maskImg = VisionImage.Own(maskImage);
            return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(outImg),
                    ["roiMask"] = VisionValue.Image(maskImg),
                    ["croppedRoi"] = VisionValue.Roi(croppedRoi),
                    ["cropOrigin"] = VisionValue.Point(new VisionPoint2D(bounds.X, bounds.Y)),
                    ["transform"] = VisionValue.Transform(new VisionTransform2D(
                        "CurrentImage", "CropImage", "px",
                        1, 0, -bounds.X,
                        0, 1, -bounds.Y,
                        0, 0, 1)),
                    ["diagnostics"] = VisionValue.String(cropDiag)
                },
                new Dictionary<string, object?>
                {
                    ["x"] = bounds.X, ["y"] = bounds.Y, ["width"] = outputWidth, ["height"] = outputHeight,
                    ["cropOriginX"] = bounds.X, ["cropOriginY"] = bounds.Y,
                    ["tightWidth"] = bounds.Width, ["tightHeight"] = bounds.Height,
                    ["roiType"] = roi.Type.ToString(), ["roiSource"] = roiSource,
                    ["requestedX"] = requested.Left, ["requestedY"] = requested.Top,
                    ["requestedWidth"] = requested.Right - requested.Left, ["requestedHeight"] = requested.Bottom - requested.Top,
                    ["partiallyClipped"] = partiallyClipped,
                    ["clippedLeft"] = clippedLeft, ["clippedTop"] = clippedTop, ["clippedRight"] = clippedRight, ["clippedBottom"] = clippedBottom,
                    ["boundaryMode"] = boundaryMode, ["outputMode"] = outputMode,
                    ["outputWidth"] = outputWidth, ["outputHeight"] = outputHeight,
                    ["edgePadding"] = edgePadding, ["paddingRight"] = paddingRight, ["paddingBottom"] = paddingBottom,
                    ["paddedPixels"] = paddedPixels,
                    ["sourceWidth"] = source.Width, ["sourceHeight"] = source.Height,
                    ["copyMode"] = useZeroCopy ? "zeroCopy" : "deep",
                    ["selectedPixels"] = selectedPixels, ["diagnostics"] = cropDiag
                }), outputImage: outImg, validMaskImage: maskImg, algorithmBackend: "opencv"));
        }
        catch
        {
            croppedImage.Dispose();
            maskImage.Dispose();
            throw;
        }
    }

    private NodeExecutorResult ExecuteRotatedRectCrop(
        PreprocessContext ctx,
        Mat source,
        VisionRectangle2D rect2D,
        string boundaryMode,
        int maxCropPixels,
        CancellationToken cancellationToken)
    {
        if (!double.IsFinite(rect2D.X) || !double.IsFinite(rect2D.Y)
            || !double.IsFinite(rect2D.Width) || !double.IsFinite(rect2D.Height)
            || !double.IsFinite(rect2D.AngleDeg)
            || rect2D.Width <= 0 || rect2D.Height <= 0)
            throw new InvalidOperationException("image.crop rotatedRect must have finite coordinates, positive dimensions, and finite angleDeg.");

        var outW = Math.Max(1, (int)Math.Ceiling(rect2D.Width));
        var outH = Math.Max(1, (int)Math.Ceiling(rect2D.Height));
        if (outW > 16384 || outH > 16384)
            throw new InvalidOperationException($"image.crop rotatedRect output {outW}x{outH} exceeds 16384 axis limit.");
        var pixels = (long)outW * outH;
        if (pixels > maxCropPixels)
            throw new InvalidOperationException(
                $"image.crop.pixelBudgetExceeded: rotated crop {outW}x{outH} needs {pixels} pixels, above maxCropPixels={maxCropPixels}.");

        var crop = ImageTransformNodeAlgorithms.CropRotatedRect(source, rect2D, outW, outH, cancellationToken);
        using var matrix = crop.Matrix;
        try
        {
            var selectedPixels = crop.SelectedPixels;
            if (selectedPixels <= 0)
                throw new InvalidOperationException("image.crop.emptyRoi: rotatedRect covers no pixels in the source image.");
            if (boundaryMode == "strict" && selectedPixels < pixels)
                throw new InvalidOperationException(
                    $"image.crop.roiClipped: rotatedRect extends outside the {source.Width}x{source.Height} image ({pixels - selectedPixels} out-of-bounds pixels) and boundaryMode=strict forbids partial crops.");

            var outImg = VisionImage.Own(crop.Image);
            var maskImg = VisionImage.Own(crop.Mask);
            var croppedRoi = new VisionRoi(VisionRoiType.Rectangle, 0, 0, outW, outH);
            var transform = new VisionTransform2D(
                "CurrentImage", "CropImage", "px",
                matrix.At<double>(0, 0), matrix.At<double>(0, 1), matrix.At<double>(0, 2),
                matrix.At<double>(1, 0), matrix.At<double>(1, 1), matrix.At<double>(1, 2),
                0, 0, 1);

            var cropDiag = CoordinateValidation.Diagnostics(Type,
                ("sourceWidth", source.Width), ("sourceHeight", source.Height),
                ("width", outW), ("height", outH), ("angleDeg", rect2D.AngleDeg),
                ("roiType", "RotatedRectangle"), ("roiSource", "rotatedRect"),
                ("selectedPixels", selectedPixels), ("boundaryMode", boundaryMode),
                ("copyMode", "deep"), ("cropOriginX", rect2D.X), ("cropOriginY", rect2D.Y));

            return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(outImg),
                    ["roiMask"] = VisionValue.Image(maskImg),
                    ["croppedRoi"] = VisionValue.Roi(croppedRoi),
                    ["cropOrigin"] = VisionValue.Point(new VisionPoint2D(rect2D.X, rect2D.Y)),
                    ["transform"] = VisionValue.Transform(transform),
                    ["diagnostics"] = VisionValue.String(cropDiag)
                },
                new Dictionary<string, object?>
                {
                    ["width"] = outW, ["height"] = outH, ["angleDeg"] = rect2D.AngleDeg,
                    ["cropOriginX"] = rect2D.X, ["cropOriginY"] = rect2D.Y,
                    ["roiType"] = "RotatedRectangle", ["boundaryMode"] = boundaryMode,
                    ["selectedPixels"] = selectedPixels, ["copyMode"] = "deep",
                    ["diagnostics"] = cropDiag
                }), outputImage: outImg, validMaskImage: maskImg, algorithmBackend: "opencv");
        }
        catch
        {
            crop.Image.Dispose();
            crop.Mask.Dispose();
            throw;
        }
    }

    private static int ReadFixedOutputSize(NodeDefinition node, string name, int fallback)
    {
        if (node.Parameters is null || !node.Parameters.TryGetValue(name, out var value)
            || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number is >= 1 and <= 16384)
            return number;
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Trim();
            if (string.IsNullOrEmpty(text)) return fallback;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= 16384)
                return parsed;
            throw new InvalidOperationException($"image.crop.invalidOutputSize: {name} must be an integer between 1 and 16384; got '{text}'.");
        }
        throw new InvalidOperationException($"image.crop.invalidOutputSize: {name} must be an integer between 1 and 16384; got {value.GetRawText()}.");
    }

    private static bool HasLegacyRectangle(NodeDefinition node)
    {
        if (node.Parameters is null) return false;
        foreach (var name in new[] { "x", "y", "width", "height" })
            if (node.Parameters.TryGetValue(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                return true;
        return false;
    }

    private readonly record struct RoiBounds(long Left, long Top, long Right, long Bottom);

    private static RoiBounds RequestedRoiBounds(VisionRoi roi, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
            {
                var x = roi.X!.Value;
                var y = roi.Y!.Value;
                var width = roi.Width!.Value;
                var height = roi.Height!.Value;
                return new(
                    (long)Math.Ceiling(x), (long)Math.Ceiling(y),
                    (long)Math.Ceiling(x + width), (long)Math.Ceiling(y + height));
            }
            case VisionRoiType.Circle:
            {
                var centerX = (long)Math.Round(roi.X!.Value);
                var centerY = (long)Math.Round(roi.Y!.Value);
                var radius = (long)Math.Round(roi.Radius!.Value);
                return new(centerX - radius, centerY - radius, centerX + radius + 1, centerY + radius + 1);
            }
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                var minX = long.MaxValue;
                var minY = long.MaxValue;
                var maxX = long.MinValue;
                var maxY = long.MinValue;
                for (var index = 0; index < points.Count; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var x = (long)Math.Round(points[index].X);
                    var y = (long)Math.Round(points[index].Y);
                    minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
                }
                return new(minX, minY, maxX + 1, maxY + 1);
            }
            case VisionRoiType.Brush:
            {
                var strokes = roi.Strokes ?? [];
                var minX = long.MaxValue;
                var minY = long.MaxValue;
                var maxX = long.MinValue;
                var maxY = long.MinValue;
                var pointIndex = 0;
                foreach (var stroke in strokes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (stroke.Mode != VisionRoiStrokeMode.Add) continue;
                    var thickness = Math.Clamp((int)Math.Round(stroke.Width), 1, 1024);
                    var halfLow = thickness / 2;
                    foreach (var point in stroke.Points)
                    {
                        if ((pointIndex++ & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                        var x = (long)Math.Round(point.X);
                        var y = (long)Math.Round(point.Y);
                        var left = x - halfLow;
                        var right = left + thickness;
                        var top = y - halfLow;
                        var bottom = top + thickness;
                        minX = Math.Min(minX, left); minY = Math.Min(minY, top);
                        maxX = Math.Max(maxX, right); maxY = Math.Max(maxY, bottom);
                    }
                }
                if (minX == long.MaxValue) return new(0, 0, 0, 0);
                return new(minX, minY, maxX, maxY);
            }
            default:
                throw new InvalidOperationException($"Unsupported crop ROI type '{roi.Type}'.");
        }
    }

    private static InvalidOperationException NoSelectedPixels(VisionRoi roi, Size imageSize)
    {
        var roiName = roi.Type switch
        {
            VisionRoiType.Rectangle => "矩形",
            VisionRoiType.Circle => "圆形",
            VisionRoiType.Polygon => "多边形",
            VisionRoiType.Brush => "笔刷",
            _ => roi.Type.ToString()
        };
        var rectangleOverlapsImage = roi.Type == VisionRoiType.Rectangle
            && (roi.X ?? 0) < imageSize.Width && (roi.X ?? 0) + (roi.Width ?? 0) > 0
            && (roi.Y ?? 0) < imageSize.Height && (roi.Y ?? 0) + (roi.Height ?? 0) > 0;
        var guidance = rectangleOverlapsImage
            ? "矩形 ROI 与图像范围有重叠，但栅格化后没有覆盖任何像素；请增大 ROI 宽高或向图像内部移动。"
            : roi.Type == VisionRoiType.Brush
                ? "请确认添加笔迹与图像范围有重叠、且未被后续擦除笔迹全部擦除；检查上游位姿/坐标变换。"
                : "请将 ROI 移入图像范围，或检查上游位姿/坐标变换。";
        return new InvalidOperationException(
            $"{roiName}裁剪区域在输入图像（{imageSize.Width}×{imageSize.Height}）中没有覆盖任何像素。{guidance}");
    }

    private static Rect CandidateRasterBounds(VisionRoi roi, Size imageSize, CancellationToken cancellationToken)
    {
        static int Clip(double value, int maximum) => (int)Math.Clamp(value, 0, maximum);
        static Rect ClipBounds(long left, long top, long right, long bottom, Size size)
        {
            var clippedLeft = (int)Math.Clamp(left, 0, size.Width);
            var clippedTop = (int)Math.Clamp(top, 0, size.Height);
            var clippedRight = (int)Math.Clamp(right, 0, size.Width);
            var clippedBottom = (int)Math.Clamp(bottom, 0, size.Height);
            return new Rect(clippedLeft, clippedTop, Math.Max(0, clippedRight - clippedLeft), Math.Max(0, clippedBottom - clippedTop));
        }

        cancellationToken.ThrowIfCancellationRequested();
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
            {
                var x = roi.X!.Value; var y = roi.Y!.Value;
                var width = roi.Width!.Value; var height = roi.Height!.Value;
                return new Rect(
                    Clip(Math.Ceiling(x), imageSize.Width), Clip(Math.Ceiling(y), imageSize.Height),
                    Math.Max(0, Clip(Math.Ceiling(x + width), imageSize.Width) - Clip(Math.Ceiling(x), imageSize.Width)),
                    Math.Max(0, Clip(Math.Ceiling(y + height), imageSize.Height) - Clip(Math.Ceiling(y), imageSize.Height)));
            }
            case VisionRoiType.Circle:
            {
                var centerX = (int)Math.Round(roi.X!.Value);
                var centerY = (int)Math.Round(roi.Y!.Value);
                var radius = (int)Math.Round(roi.Radius!.Value);
                const int antialiasPadding = 2;
                return ClipBounds(centerX - (long)radius - antialiasPadding,
                    centerY - (long)radius - antialiasPadding,
                    centerX + (long)radius + antialiasPadding + 1,
                    centerY + (long)radius + antialiasPadding + 1, imageSize);
            }
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                var minX = int.MaxValue; var minY = int.MaxValue;
                var maxX = int.MinValue; var maxY = int.MinValue;
                for (var index = 0; index < points.Count; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var x = (int)Math.Round(points[index].X);
                    var y = (int)Math.Round(points[index].Y);
                    minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
                }
                const int antialiasPadding = 2;
                return ClipBounds(minX - (long)antialiasPadding, minY - (long)antialiasPadding,
                    maxX + (long)antialiasPadding + 1, maxY + (long)antialiasPadding + 1, imageSize);
            }
            case VisionRoiType.Brush:
            {
                var strokes = roi.Strokes ?? [];
                var minX = int.MaxValue; var minY = int.MaxValue;
                var maxX = int.MinValue; var maxY = int.MinValue;
                var pointIndex = 0;
                foreach (var stroke in strokes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (stroke.Mode != VisionRoiStrokeMode.Add) continue;
                    foreach (var point in stroke.Points)
                    {
                        if ((pointIndex++ & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                        var x = (int)Math.Round(point.X);
                        var y = (int)Math.Round(point.Y);
                        minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                        maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
                    }
                }
                if (minX == int.MaxValue) return default;
                var addPadding = strokes.Where(stroke => stroke.Mode == VisionRoiStrokeMode.Add)
                    .Max(stroke => Math.Clamp((int)Math.Round(stroke.Width), 1, 1024) / 2 + 2);
                var addLeft = (long)minX - addPadding;
                var addTop = (long)minY - addPadding;
                var addRight = (long)maxX + addPadding + 1;
                var addBottom = (long)maxY + addPadding + 1;
                var boundsLeft = addLeft; var boundsTop = addTop;
                var boundsRight = addRight; var boundsBottom = addBottom;
                foreach (var stroke in strokes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (stroke.Mode != VisionRoiStrokeMode.Erase) continue;
                    var eraserMinX = int.MaxValue; var eraserMinY = int.MaxValue;
                    var eraserMaxX = int.MinValue; var eraserMaxY = int.MinValue;
                    foreach (var point in stroke.Points)
                    {
                        if ((pointIndex++ & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                        var x = (int)Math.Round(point.X);
                        var y = (int)Math.Round(point.Y);
                        eraserMinX = Math.Min(eraserMinX, x); eraserMinY = Math.Min(eraserMinY, y);
                        eraserMaxX = Math.Max(eraserMaxX, x); eraserMaxY = Math.Max(eraserMaxY, y);
                    }
                    var padding = Math.Clamp((int)Math.Round(stroke.Width), 1, 1024) / 2 + 2;
                    var eraserLeft = (long)eraserMinX - padding;
                    var eraserTop = (long)eraserMinY - padding;
                    var eraserRight = (long)eraserMaxX + padding + 1;
                    var eraserBottom = (long)eraserMaxY + padding + 1;
                    // Keep the full context of erasers that can change an added pixel, since
                    // rasterizing the same segment at a clipped canvas edge shifts AA coverage.
                    // Unrelated erasers are ignored so a remote stroke cannot force a full-image mask.
                    if (eraserRight <= addLeft || eraserLeft >= addRight
                        || eraserBottom <= addTop || eraserTop >= addBottom) continue;
                    boundsLeft = Math.Min(boundsLeft, eraserLeft); boundsTop = Math.Min(boundsTop, eraserTop);
                    boundsRight = Math.Max(boundsRight, eraserRight); boundsBottom = Math.Max(boundsBottom, eraserBottom);
                }
                return ClipBounds(boundsLeft, boundsTop, boundsRight, boundsBottom, imageSize);
            }
            default:
                throw new InvalidOperationException($"Unsupported crop ROI type '{roi.Type}'.");
        }
    }

    private static bool CanRasterizeAtOffset(VisionRoi roi, int originX, int originY, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
                return true;
            case VisionRoiType.Circle:
                return (long)Math.Round(roi.X!.Value) - originX is >= int.MinValue and <= int.MaxValue
                    && (long)Math.Round(roi.Y!.Value) - originY is >= int.MinValue and <= int.MaxValue;
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                for (var index = 0; index < points.Count; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var point = points[index];
                    if ((long)Math.Round(point.X) - originX is < int.MinValue or > int.MaxValue
                        || (long)Math.Round(point.Y) - originY is < int.MinValue or > int.MaxValue)
                        return false;
                }
                return true;
            }
            case VisionRoiType.Brush:
            {
                var pointIndex = 0;
                foreach (var stroke in roi.Strokes ?? [])
                    foreach (var point in stroke.Points)
                    {
                        if ((pointIndex++ & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                        if ((long)Math.Round(point.X) - originX is < int.MinValue or > int.MaxValue
                            || (long)Math.Round(point.Y) - originY is < int.MinValue or > int.MaxValue)
                            return false;
                    }
                return true;
            }
            default:
                return false;
        }
    }

    private static VisionRoi TranslateRoiToCrop(VisionRoi roi, int cropX, int cropY, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
                return roi with { X = (roi.X ?? 0) - cropX, Y = (roi.Y ?? 0) - cropY };
            case VisionRoiType.Circle:
                return roi with
                {
                    X = Math.Round(roi.X ?? 0) - cropX,
                    Y = Math.Round(roi.Y ?? 0) - cropY,
                    Radius = (roi.Radius ?? 0) > 0 ? Math.Max(1, Math.Round(roi.Radius!.Value)) : 0
                };
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                var translated = new VisionRoiPoint[points.Count];
                for (var index = 0; index < translated.Length; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    translated[index] = new VisionRoiPoint(Math.Round(points[index].X) - cropX, Math.Round(points[index].Y) - cropY);
                }
                return roi with { Points = translated };
            }
            case VisionRoiType.Brush:
            {
                var strokes = roi.Strokes ?? [];
                var translatedStrokes = new VisionRoiBrushStroke[strokes.Count];
                for (var strokeIndex = 0; strokeIndex < translatedStrokes.Length; strokeIndex++)
                {
                    if ((strokeIndex & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var stroke = strokes[strokeIndex];
                    var points = stroke.Points;
                    var translatedPoints = new VisionRoiPoint[points.Count];
                    for (var pointIndex = 0; pointIndex < translatedPoints.Length; pointIndex++)
                    {
                        if ((pointIndex & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                        translatedPoints[pointIndex] = new VisionRoiPoint(
                            Math.Round(points[pointIndex].X) - cropX, Math.Round(points[pointIndex].Y) - cropY);
                    }
                    translatedStrokes[strokeIndex] = stroke with { Points = translatedPoints };
                }
                return roi with { Strokes = translatedStrokes };
            }
            default:
                throw new InvalidOperationException($"Unsupported crop ROI type '{roi.Type}'.");
        }
    }

    private static void ValidateCropRoi(VisionRoi roi, CancellationToken cancellationToken)
    {
        static bool Finite(params double?[] values) => values.All(value => value.HasValue && double.IsFinite(value.Value));
        static bool Bounded(params double?[] values) => values.All(value => value.HasValue && Math.Abs(value.Value) <= 10_000_000);
        cancellationToken.ThrowIfCancellationRequested();
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
            {
                var w = roi.Width ?? 0; var h = roi.Height ?? 0;
                if (!Finite(roi.X, roi.Y, roi.Width, roi.Height) || !Bounded(roi.X, roi.Y, roi.Width, roi.Height) || w <= 0 || h <= 0)
                    throw new InvalidOperationException("矩形裁剪区域必须为正尺寸，且坐标绝对值不超过 10000000 px。");
                break;
            }
            case VisionRoiType.Circle:
            {
                var radius = roi.Radius ?? 0;
                if (!Finite(roi.X, roi.Y, roi.Radius) || !Bounded(roi.X, roi.Y, roi.Radius) || radius <= 0)
                    throw new InvalidOperationException("圆形裁剪区域必须为正半径，且坐标绝对值不超过 10000000 px。");
                break;
            }
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                if (points.Count > VisionRoiOpenCvExtensions.MaxPolygonPoints)
                    throw new InvalidOperationException($"多边形裁剪区域最多允许 {VisionRoiOpenCvExtensions.MaxPolygonPoints} 个顶点。");
                if (points.Count < 3)
                    throw new InvalidOperationException("多边形裁剪区域需要至少三个有效顶点，且顶点坐标绝对值不超过 10000000 px。");
                var doubledArea = 0d;
                for (var index = 0; index < points.Count; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var point = points[index];
                    if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)
                        || Math.Abs(point.X) > 10_000_000 || Math.Abs(point.Y) > 10_000_000)
                        throw new InvalidOperationException("多边形裁剪区域需要至少三个有效顶点，且顶点坐标绝对值不超过 10000000 px。");
                    var next = points[(index + 1) % points.Count];
                    if (next is null)
                        throw new InvalidOperationException("多边形裁剪区域需要至少三个有效顶点，且顶点坐标绝对值不超过 10000000 px。");
                    doubledArea += point.X * next.Y - next.X * point.Y;
                }
                if (Math.Abs(doubledArea) < 1e-6)
                    throw new InvalidOperationException("多边形裁剪区域的顶点不能共线，且必须围成有效面积。");
                break;
            }
            case VisionRoiType.Brush:
            {
                var strokes = roi.Strokes ?? [];
                if (strokes.Count == 0 || strokes.Count > 10_000)
                    throw new InvalidOperationException("笔刷裁剪区域需要 1..10000 笔有效笔迹。");
                var totalPoints = 0;
                var hasAddStroke = false;
                for (var strokeIndex = 0; strokeIndex < strokes.Count; strokeIndex++)
                {
                    if ((strokeIndex & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var stroke = strokes[strokeIndex];
                    if (stroke is null)
                        throw new InvalidOperationException("笔刷裁剪区域需要 1..10000 笔有效笔迹。");
                    if (stroke.Mode is not (VisionRoiStrokeMode.Add or VisionRoiStrokeMode.Erase)
                        || !double.IsFinite(stroke.Width) || stroke.Width <= 0 || stroke.Width > 1024
                        || stroke.Points is null || stroke.Points.Count == 0)
                        throw new InvalidOperationException("笔刷笔迹需要有效模式、1..1024 px 笔宽和至少一个点。");
                    hasAddStroke |= stroke.Mode == VisionRoiStrokeMode.Add;
                    totalPoints = checked(totalPoints + stroke.Points.Count);
                    if (totalPoints > 500_000)
                        throw new InvalidOperationException("笔刷裁剪区域最多允许 500000 个笔迹点。");
                    for (var pointIndex = 0; pointIndex < stroke.Points.Count; pointIndex++)
                    {
                        if ((pointIndex & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                        var point = stroke.Points[pointIndex];
                        if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)
                            || Math.Abs(point.X) > 10_000_000 || Math.Abs(point.Y) > 10_000_000)
                            throw new InvalidOperationException("笔刷点必须为有限坐标，且绝对值不超过 10000000 px。");
                    }
                }
                if (!hasAddStroke)
                    throw new InvalidOperationException("笔刷裁剪区域必须至少包含一笔“添加”笔迹。");
                break;
            }
        }
    }
}
