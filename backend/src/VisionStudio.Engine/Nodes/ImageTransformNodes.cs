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
        var source = context.RequireImage("image").Mat;
        if (source.Empty())
            throw new InvalidOperationException("Image crop requires a non-empty image.");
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
        var croppedImage = new Mat(outputHeight, outputWidth, source.Type(), Scalar.All(0));
        var maskImage = new Mat(outputHeight, outputWidth, cropMask.Type(), Scalar.All(0));
        try
        {
            // 非矩形 ROI 输出紧包围框；区域外清零。BGRA 输入会同时得到透明外区。
            cancellationToken.ThrowIfCancellationRequested();
            using (var maskTarget = new Mat(maskImage, new Rect(0, 0, bounds.Width, bounds.Height)))
                cropMask.CopyTo(maskTarget);
            if (!fixedOutput)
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
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(VisionImage.Own(croppedImage)),
                    ["roiMask"] = VisionValue.Image(VisionImage.Own(maskImage)),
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
                    ["selectedPixels"] = selectedPixels, ["diagnostics"] = cropDiag
                }));
        }
        catch
        {
            croppedImage.Dispose();
            maskImage.Dispose();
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

public sealed class ImageResizeNode : IVisionNodeExecutor
{
    public string Type => "image.resize";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var source = context.RequireImage("image").Mat;
        if (source.Empty()) throw new InvalidOperationException("image.resize.imageEmpty: the input image is empty.");
        var widthValue = ReadDimension(node, "width");
        var heightValue = ReadDimension(node, "height");
        var widthSet = widthValue.HasValue;
        var heightSet = heightValue.HasValue;
        var width = widthValue ?? source.Width;
        var height = heightValue ?? source.Height;
        var aspectMode = node.GetString("aspectMode", "stretch").Trim().ToLowerInvariant();
        if (aspectMode is not ("stretch" or "lock"))
            throw new InvalidOperationException("image.resize aspectMode must be stretch or lock.");
        if (aspectMode == "lock")
        {
            if (widthSet && !heightSet) height = Math.Max(1, (int)Math.Round(source.Height * (double)width / source.Width));
            else if (heightSet && !widthSet) width = Math.Max(1, (int)Math.Round(source.Width * (double)height / source.Height));
            else if (widthSet && heightSet && Math.Abs((double)width / source.Width - (double)height / source.Height) > 1.0 / Math.Max(source.Width, source.Height))
                throw new InvalidOperationException("image.resize aspectMode=lock requires width and height to preserve the source aspect ratio; leave one dimension empty or use stretch.");
        }
        if (width < 1 || height < 1 || width > 16384 || height > 16384) throw new InvalidOperationException("Resize width and height must be between 1 and 16384.");
        var maxOutputPixels = ProtocolFraming.RequireRange(node.GetInt("maxOutputPixels", 64_000_000), 1000, 500_000_000, "image.resize maxOutputPixels");
        var outputPixels = (long)width * height;
        if (outputPixels > maxOutputPixels)
            throw new InvalidOperationException(
                $"image.resize.pixelBudgetExceeded: {width}x{height} needs {outputPixels} pixels, above maxOutputPixels={maxOutputPixels}. " +
                "Reduce the output size or raise the budget explicitly.");
        var method = node.GetString("interpolation", "linear").Trim().ToLowerInvariant();
        var interpolation = method switch { "nearest" => InterpolationFlags.Nearest, "cubic" => InterpolationFlags.Cubic, "area" => InterpolationFlags.Area, "linear" => InterpolationFlags.Linear, _ => throw new InvalidOperationException("Interpolation must be nearest, linear, cubic, or area.") };
        var inputKind = node.GetString("inputKind", "auto").Trim().ToLowerInvariant();
        if (inputKind is not ("auto" or "gray" or "mask" or "label"))
            throw new InvalidOperationException("image.resize inputKind must be auto, gray, mask or label.");
        var detectedMask = inputKind is "mask" or "label" || (inputKind == "auto" && PreprocessP1Diagnostics.IsBinary(source));
        if (detectedMask && method != "nearest")
            throw new InvalidOperationException($"image.resize mask/label input requires nearest interpolation; received {method}, which can create invalid intermediate values.");
        var output = ImageTransformOutput.Create(mat => JLVisionOperators.Resize(source, mat, new Size(width, height), interpolation: interpolation));
        var scaleX = source.Width > 0 ? (double)width / source.Width : 0; var scaleY = source.Height > 0 ? (double)height / source.Height : 0;
        var diag = CoordinateValidation.Diagnostics(Type, ("inputWidth", source.Width), ("inputHeight", source.Height), ("outputWidth", width), ("outputHeight", height), ("outputPixels", outputPixels), ("maxOutputPixels", maxOutputPixels), ("scaleX", scaleX), ("scaleY", scaleY), ("interpolation", method), ("aspectMode", aspectMode), ("widthSpecified", widthSet), ("heightSpecified", heightSet), ("inputKind", detectedMask ? "mask/label" : "gray"), ("anisotropic", Math.Abs(scaleX - scaleY) > 1e-12));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(output)), ["outputWidth"] = VisionValue.Integer(width), ["outputHeight"] = VisionValue.Integer(height), ["diagnostics"] = VisionValue.String(diag) }, new Dictionary<string, object?> { ["width"] = width, ["height"] = height, ["interpolation"] = method, ["aspectMode"] = aspectMode, ["scaleX"] = scaleX, ["scaleY"] = scaleY, ["diagnostics"] = diag }));
    }

    private static int? ReadDimension(NodeDefinition node, string name)
    {
        if (node.Parameters is null || !node.Parameters.TryGetValue(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetInt32(out var number) || number is < 1 or > 16384)
                throw new InvalidOperationException(
                    $"image.resize {name} must be an integer between 1 and 16384; got {value.GetRawText()}. Leave it empty to inherit the source dimension.");
            return number;
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Trim();
            if (string.IsNullOrEmpty(text)) return null;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 16384)
                return number;
            throw new InvalidOperationException(
                $"image.resize {name} must be an integer between 1 and 16384; got '{text}'. Leave it empty to inherit the source dimension.");
        }
        throw new InvalidOperationException(
            $"image.resize {name} must be a number or an empty value; got {value.ValueKind}.");
    }
}

public sealed class ImageRotateNode : IVisionNodeExecutor
{
    public string Type => "image.rotate";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var source = context.RequireImage("image").Mat;
        if (source.Empty()) throw new InvalidOperationException("image.rotate.imageEmpty: the input image is empty.");
        var angle = node.GetDouble("angleDeg", 0);
        if (!double.IsFinite(angle)) throw new InvalidOperationException("Rotation angle must be finite.");
        var normalizedAngle = VisionTransform2D.NormalizeAngleDeg(angle);
        var maxOutputPixels = ProtocolFraming.RequireRange(node.GetInt("maxOutputPixels", 64_000_000), 1000, 500_000_000, "image.rotate maxOutputPixels");
        var expand = node.GetBool("expand", true);
        var requestedInterpolation = node.GetString("interpolation", "linear").Trim().ToLowerInvariant();
        var interpolation = requestedInterpolation switch
        {
            "nearest" => InterpolationFlags.Nearest,
            "linear" => InterpolationFlags.Linear,
            "cubic" => InterpolationFlags.Cubic,
            _ => throw new InvalidOperationException("image.rotate interpolation must be nearest, linear or cubic.")
        };
        var inputKind = node.GetString("inputKind", "auto").Trim().ToLowerInvariant();
        if (inputKind is not ("auto" or "gray" or "mask" or "label"))
            throw new InvalidOperationException("image.rotate inputKind must be auto, gray, mask or label.");
        var detectedMask = inputKind is "mask" or "label" || (inputKind == "auto" && PreprocessP1Diagnostics.IsBinary(source));
        var interpolationUsed = detectedMask ? "nearest" : requestedInterpolation;
        if (detectedMask) interpolation = InterpolationFlags.Nearest;
        var center = new Point2f((source.Width - 1) / 2f, (source.Height - 1) / 2f);
        using var matrix = JLVisionOperators.GetRotationMatrix2D(center, normalizedAngle, 1);
        var width = source.Width; var height = source.Height;
        if (expand)
        {
            var cos = Math.Abs(matrix.At<double>(0, 0)); var sin = Math.Abs(matrix.At<double>(0, 1));
            width = Math.Max(1, (int)Math.Ceiling(source.Width * cos + source.Height * sin - 1e-10));
            height = Math.Max(1, (int)Math.Ceiling(source.Width * sin + source.Height * cos - 1e-10));
            matrix.Set(0, 2, matrix.At<double>(0, 2) + (width - 1) / 2d - center.X);
            matrix.Set(1, 2, matrix.At<double>(1, 2) + (height - 1) / 2d - center.Y);
        }
        if (width > 32768 || height > 32768)
            throw new InvalidOperationException($"image.rotate.outputAxisExceeded: {width}x{height} exceeds the 32768-pixel axis limit.");
        var outputPixels = (long)width * height;
        if (outputPixels > maxOutputPixels)
            throw new InvalidOperationException(
                $"image.rotate.pixelBudgetExceeded: {width}x{height} needs {outputPixels} pixels, above maxOutputPixels={maxOutputPixels}. " +
                "Reduce the source size, disable expand, or raise the budget explicitly.");
        var output = ImageTransformOutput.Create(mat => JLVisionOperators.WarpAffine(source, mat, matrix, new Size(width, height), interpolation, BorderTypes.Constant, Scalar.All(0)));
        var transform = new VisionTransform2D("CurrentImage", "RotatedImage", "px",
            matrix.At<double>(0, 0), matrix.At<double>(0, 1), matrix.At<double>(0, 2),
            matrix.At<double>(1, 0), matrix.At<double>(1, 1), matrix.At<double>(1, 2), 0, 0, 1);
        var diag = CoordinateValidation.Diagnostics(Type, ("inputWidth", source.Width), ("inputHeight", source.Height), ("outputWidth", width), ("outputHeight", height), ("outputPixels", outputPixels), ("maxOutputPixels", maxOutputPixels), ("angleDeg", angle), ("normalizedAngleDeg", normalizedAngle), ("expand", expand),
            ("centerX", center.X), ("centerY", center.Y), ("cropWhenNotExpanded", "fixed source-sized canvas anchored at (0,0)"),
            ("interpolationRequested", requestedInterpolation), ("interpolationUsed", interpolationUsed),
            ("inputKind", detectedMask ? "mask/label" : "gray"), ("transformSource", "CurrentImage"), ("transformTarget", "RotatedImage"));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(output)), ["outputWidth"] = VisionValue.Integer(width), ["outputHeight"] = VisionValue.Integer(height), ["transform"] = VisionValue.Transform(transform), ["diagnostics"] = VisionValue.String(diag) }, new Dictionary<string, object?> { ["angleDeg"] = angle, ["expand"] = expand, ["width"] = width, ["height"] = height, ["interpolation"] = interpolationUsed, ["transform"] = transform, ["diagnostics"] = diag }));
    }
}

public sealed class PerspectiveCorrectionNode : IVisionNodeExecutor
{
    public string Type => "image.perspective";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var image = context.RequireImage("image");
        if (image.Width < 1 || image.Height < 1) throw new InvalidOperationException("image.perspective requires a non-empty image.");
        var source = image.Mat;
        double[] cornerDefaults = [0, 0, 100, 0, 100, 100, 0, 100];
        var points = Enumerable.Range(1, 4).Select(i => new Point2f(
            (float)node.GetDouble($"x{i}", cornerDefaults[(i - 1) * 2]),
            (float)node.GetDouble($"y{i}", cornerDefaults[(i - 1) * 2 + 1]))).ToArray();
        if (points.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y))) throw new InvalidOperationException("Four finite source corner points (x1,y1 through x4,y4) are required in top-left, top-right, bottom-right, bottom-left order.");
        for (var edge = 0; edge < 4; edge++)
        {
            var a = points[edge]; var b = points[(edge + 1) % 4];
            if (Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) < 1e-6)
                throw new InvalidOperationException($"Perspective source edge {edge + 1} is degenerate; corners {edge + 1} and {(edge + 1) % 4 + 1} coincide.");
        }
        if (SegmentsIntersect(points[0], points[1], points[2], points[3]) || SegmentsIntersect(points[1], points[2], points[3], points[0]))
            throw new InvalidOperationException("Perspective source corners self-intersect; reorder them around the perimeter as top-left, top-right, bottom-right, bottom-left.");
        var area = Math.Abs(JLVisionOperators.ContourArea(points, oriented: false));
        if (area < 1) throw new InvalidOperationException("Perspective source corners must enclose a non-degenerate quadrilateral; three corners are collinear or the area is too small.");
        if (!JLVisionOperators.IsContourConvex(points)) throw new InvalidOperationException("Perspective source corners must form a convex quadrilateral in perimeter order.");
        var outsideCorners = points.Count(point => point.X < 0 || point.Y < 0 || point.X > image.Width - 1 || point.Y > image.Height - 1);
        var maxOutside = points.Max(point => Math.Max(0, Math.Max(-point.X, Math.Max(-point.Y, Math.Max(point.X - (image.Width - 1), point.Y - (image.Height - 1))))));
        var width = node.GetInt("width", 0); var height = node.GetInt("height", 0);
        var autoWidth = width == 0; var autoHeight = height == 0;
        var method = node.GetString("interpolation", "linear").Trim().ToLowerInvariant();
        var interpolation = method switch
        {
            "nearest" => InterpolationFlags.Nearest,
            "linear" => InterpolationFlags.Linear,
            "cubic" => InterpolationFlags.Cubic,
            _ => throw new InvalidOperationException("Perspective interpolation must be nearest, linear, or cubic.")
        };
        static double EdgeLength(Point2f a, Point2f b)
        {
            var dx = (double)a.X - b.X; var dy = (double)a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }
        if (autoWidth) width = (int)Math.Round((EdgeLength(points[0], points[1]) + EdgeLength(points[3], points[2])) / 2) + 1;
        if (autoHeight) height = (int)Math.Round((EdgeLength(points[0], points[3]) + EdgeLength(points[1], points[2])) / 2) + 1;
        if (width < 2 || height < 2 || width > 16384 || height > 16384) throw new InvalidOperationException("Perspective output width and height must be between 2 and 16384; a one-pixel axis makes the target quadrilateral degenerate. Automatic size derives from the quadrilateral edges; set width/height explicitly if the edges exceed 16383 px.");
        Point2f[] target = [new(0, 0), new(width - 1, 0), new(width - 1, height - 1), new(0, height - 1)];
        using var matrix = JLVisionOperators.GetPerspectiveTransform(points, target);
        var homography = new[]
        {
            matrix.At<double>(0, 0), matrix.At<double>(0, 1), matrix.At<double>(0, 2),
            matrix.At<double>(1, 0), matrix.At<double>(1, 1), matrix.At<double>(1, 2),
            matrix.At<double>(2, 0), matrix.At<double>(2, 1), matrix.At<double>(2, 2)
        };
        var homographyJson = System.Text.Json.JsonSerializer.Serialize(homography);
        // 源图有效区域的像 ∩ 输出画布：源角点在图外时，输出里由画布外像素填充的部分不能标为有效。
        var validRegion = BuildPerspectiveValidRegion(homography, image.Width, image.Height, width, height, outsideCorners, cancellationToken);
        var output = ImageTransformOutput.Create(mat => JLVisionOperators.WarpPerspective(source, mat, matrix, new Size(width, height), interpolation, BorderTypes.Constant, Scalar.All(0)));
        try
        {
            JLVisionOperators.MinMax(output, out double minIntensity, out double maxIntensity);
            var meanIntensity = JLVisionOperators.Mean(output);
            cancellationToken.ThrowIfCancellationRequested();
            var diag = CoordinateValidation.Diagnostics(Type,
                ("inputWidth", image.Width), ("inputHeight", image.Height), ("width", width), ("height", height), ("autoWidth", autoWidth), ("autoHeight", autoHeight),
                ("sourceArea", area), ("convex", true), ("outsideCorners", outsideCorners), ("maxOutsidePixels", maxOutside),
                ("roundingRule", "auto size = round(mean opposite edge length)+1; explicit size used as-is"),
                ("mappingDirection", "source image -> rectified output"), ("homographyRowMajor", homography),
                ("validRegionRule", outsideCorners == 0
                    ? "source image corners all inside; the valid region is the full output"
                    : "projected source-image rectangle intersected with the output canvas"),
                ("meanIntensity", meanIntensity), ("minIntensity", minIntensity), ("maxIntensity", maxIntensity), ("interpolation", method));
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Own(output)), ["meanIntensity"] = VisionValue.Double(meanIntensity), ["minIntensity"] = VisionValue.Double(minIntensity), ["maxIntensity"] = VisionValue.Double(maxIntensity), ["homographyJson"] = VisionValue.String(homographyJson), ["validRegion"] = VisionValue.Region(validRegion), ["warningCount"] = VisionValue.Integer(outsideCorners > 0 ? 1 : 0), ["diagnostics"] = VisionValue.String(diag) },
                new Dictionary<string, object?> { ["width"] = width, ["height"] = height, ["autoWidth"] = autoWidth, ["autoHeight"] = autoHeight, ["sourceArea"] = area, ["outsideCorners"] = outsideCorners, ["homographyJson"] = homographyJson, ["interpolation"] = method, ["diagnostics"] = diag }));
        }
        catch { output.Dispose(); throw; }
    }

    private static bool SegmentsIntersect(Point2f a, Point2f b, Point2f c, Point2f d)
    {
        static double Cross(Point2f p, Point2f q, Point2f r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        var abC = Cross(a, b, c); var abD = Cross(a, b, d);
        var cdA = Cross(c, d, a); var cdB = Cross(c, d, b);
        return ((abC > 0 && abD < 0) || (abC < 0 && abD > 0)) && ((cdA > 0 && cdB < 0) || (cdA < 0 && cdB > 0));
    }

    private static VisionRegion BuildPerspectiveValidRegion(
        double[] homography, int sourceWidth, int sourceHeight, int width, int height,
        int outsideCorners, CancellationToken cancellationToken)
    {
        using var canvas = new JlRegion();
        canvas.GenRectangle1(0, 0, height - 1d, width - 1d);
        if (outsideCorners == 0)
            return JLVisionRegions.FromNative(canvas, width, height, cancellationToken);
        var sourceCorners = new (double X, double Y)[]
        {
            (0, 0), (sourceWidth - 1, 0), (sourceWidth - 1, sourceHeight - 1), (0, sourceHeight - 1)
        };
        var projected = new List<(double X, double Y)>(4);
        foreach (var (x, y) in sourceCorners)
        {
            var w = homography[6] * x + homography[7] * y + homography[8];
            if (!double.IsFinite(w) || Math.Abs(w) < 1e-12) continue;
            var px = (homography[0] * x + homography[1] * y + homography[2]) / w;
            var py = (homography[3] * x + homography[4] * y + homography[5]) / w;
            if (!double.IsFinite(px) || !double.IsFinite(py)) continue;
            projected.Add((Math.Clamp(px, 0, width - 1), Math.Clamp(py, 0, height - 1)));
        }
        if (projected.Count < 3)
            return JLVisionRegions.FromNative(canvas, width, height, cancellationToken);
        using var polygon = new JlRegion();
        using var rows = new JlTuple(projected.Select(point => point.Y).ToArray());
        using var columns = new JlTuple(projected.Select(point => point.X).ToArray());
        polygon.GenRegionPolygonFilled(rows, columns);
        using var clipped = polygon.Intersection(canvas);
        return JLVisionRegions.FromNative(clipped, width, height, cancellationToken);
    }
}
