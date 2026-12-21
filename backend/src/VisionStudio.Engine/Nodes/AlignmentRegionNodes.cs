using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal static class PixelAffine
{
    public static VisionTransform2D Read(NodeExecutionContext context)
    {
        var t = context.Require<VisionTransform2D>("transform");
        var determinant = t.H00 * t.H11 - t.H01 * t.H10;
        if (t.SourceUnit != "px" || t.TargetUnit != "px" || t.Matrix.Any(v => !double.IsFinite(v)) ||
            Math.Abs(t.H20) > 1e-12 || Math.Abs(t.H21) > 1e-12 || Math.Abs(t.H22 - 1) > 1e-12 ||
            !double.IsFinite(determinant) || Math.Abs(determinant) < 1e-12)
            throw new InvalidOperationException("A finite nonsingular affine transform from px to px is required.");
        return t;
    }

    public static (int Width, int Height) Size(NodeDefinition node, int width, int height)
    {
        var w = node.GetInt("width", 0); var h = node.GetInt("height", 0);
        if (w == 0) w = width;
        if (h == 0) h = height;
        if (w is < 1 or > 16384 || h is < 1 or > 16384 || (long)w * h > 64_000_000)
            throw new InvalidOperationException("Output size must be 1..16384 per axis and at most 64000000 pixels.");
        return (w, h);
    }

    public static JlHomMat2D Native(VisionTransform2D t)
    {
        // Public matrices use x/y pixel centres. JLVision uses row/column pixel corners.
        using var values = new JlTuple(new[] { t.H11, t.H10, t.H12 + .5 * (1 - t.H11 - t.H10),
            t.H01, t.H00, t.H02 + .5 * (1 - t.H01 - t.H00) });
        return new(values);
    }

    public static VisionRegion Transform(VisionRegion source, VisionTransform2D t, int width, int height, CancellationToken token)
        => TransformWithStats(source, t, width, height, token).Region;

    public static (VisionRegion Region, int ObjectsBeforeClip, long AreaBeforeClip, int RemovedEmptyObjects) TransformWithStats(
        VisionRegion source, VisionTransform2D t, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Components.Count == 0) return (new(width, height, []), 0, 0, 0);
        using var native = JLVisionRegions.ToNative(source);
        var matrix = Native(t);
        using var matrixData = matrix.RawData;
        using var transformed = native.AffineTransRegion(matrix, "nearest_neighbor");
        var beforeCount = transformed.CountObj();
        var beforeArea = (long)Math.Round((double)transformed.AreaCenter(out double _, out double _));
        using var bounds = new JlRegion(0d, 0d, (double)height - 1, (double)width - 1);
        using var clipped = transformed.Intersection(bounds);
        var region = JLVisionRegions.FromNative(clipped, width, height, token)
            .WithMetadata(source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
        return (region, beforeCount, beforeArea, Math.Max(0, beforeCount - region.Components.Count));
    }
}

public sealed class ImageRegisterNode : IVisionNodeExecutor
{
    public string Type => "image.register";

    private enum RegisterOperation { Auto, GenerateMatrix, TransformImage, TransformCoordinates }

    private sealed record TemplateOutcome(
        bool Found, double Score, VisionTransform2D? Transform, double Angle, double CenterX, double CenterY,
        string TemplateBox, int X, int Y, int Width, int Height, double AngleRangeDeg, double AngleStepDeg,
        double RefineOffsetX, double RefineOffsetY, bool Refined, double RefinementScore,
        string? RefineRejectedReason, NodeExecutorResult? Failure, IReadOnlyList<VisionOverlay>? Overlays);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var operation = ResolveOperation(node.GetString("operation", "auto"), node);
        var modelText = ResolveModelText(node);
        var directionText = ResolveAliasIfCanonicalAbsent(node, "direction", node.GetString("direction", "forward"), "mappingDirection", "mapping", "mappingMode", "transformDirection");
        var interpolationText = ResolveAliasIfCanonicalAbsent(node, "interpolation", node.GetString("interpolation", "linear"), "resample", "interpolationMode", "resampleMode");
        var borderModeText = ResolveAliasIfCanonicalAbsent(node, "borderMode", node.GetString("borderMode", "constant"), "borderType", "borderPolicy", "borderFillMode", "borderStrategy");
        var borderValue = ReadBorderValue(node);
        var outputWidthParam = node.GetInt("outputWidth", 0);
        var outputHeightParam = node.GetInt("outputHeight", 0);
        var legacyWidth = node.GetInt("width", 0);
        var legacyHeight = node.GetInt("height", 0);
        var preserveSize = node.GetBool("preserveSize", false);
        if (!HasParameter(node, "preserveSize"))
        {
            var alias = RawBool(node, "sameSize", "keepSize", "maintainSize", "unchangedSize");
            if (alias is not null) preserveSize = alias.Value;
        }
        var tileSize = node.GetInt("tileSize", 0);
        if (tileSize == 0 && RawBool(node, "enableTiling", "tiled") == true) tileSize = 256;
        var maxPixels = node.GetInt("maxPixels", 64000000);
        var emitImage = node.GetBool("emitImage", true);
        if (!HasParameter(node, "emitImage"))
        {
            var alias = RawBool(node, "outputImage", "generateImage", "returnImage", "emitWarpedImage");
            if (alias is not null) emitImage = alias.Value;
        }
        var minOverlapRatio = node.GetDouble("minOverlapRatio", 0);
        var maxRegistrationError = node.GetDouble("maxRegistrationError", 0);
        var sourceFrameParam = node.GetString("sourceFrame", "").Trim();
        var targetFrameParam = node.GetString("targetFrame", "").Trim();
        if (outputWidthParam < 0 || outputHeightParam < 0 || tileSize < 0)
            throw new InvalidOperationException("image.register.invalidSize: outputWidth/outputHeight/tileSize must be non-negative.");
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("image.register.maxPixels must be within 1000..500000000.");
        if (!double.IsFinite(minOverlapRatio) || minOverlapRatio is < 0 or > 1)
            throw new InvalidOperationException("image.register.minOverlapRatio must be within 0..1.");
        if (!double.IsFinite(maxRegistrationError) || maxRegistrationError < 0)
            throw new InvalidOperationException("image.register.maxRegistrationError must be >= 0 (0 disables the gate).");

        VisionImage? source = null;
        if (context.TryGetValue("image", out var imageValue))
            source = imageValue.Require<VisionImage>("image");
        VisionImage? reference = null;
        if (context.TryGetValue("reference", out var referenceValue))
            reference = referenceValue.Require<VisionImage>("reference");
        VisionTransform2D? portTransform = null;
        if (context.TryGetValue("transform", out var transformValue))
            portTransform = transformValue.Require<VisionTransform2D>("transform");
        string matrixText;
        if (context.TryGetValue("transformMatrixJson", out var transformJsonValue))
            matrixText = (transformJsonValue.Require<string>("transformMatrixJson") ?? string.Empty).Trim();
        else if (context.TryGetValue("matrixJson", out var matrixJsonValue))
            matrixText = (matrixJsonValue.Require<string>("matrixJson") ?? string.Empty).Trim();
        else
            matrixText = node.GetString("transformMatrixJson", "").Trim();
        if (matrixText.Length == 0)
            matrixText = (RawString(node, "matrixJson", "homographyJson", "registrationMatrixJson", "transformJson", "transformMatrix", "matrix", "registrationMatrix", "homography") ?? string.Empty).Trim();

        IReadOnlyList<VisionPoint2D>? mapPoints = null;
        if (context.TryGetValue("points", out var pointsValue))
            mapPoints = pointsValue.Require<IReadOnlyList<VisionPoint2D>>("points");
        VisionPoint2D? singlePoint = null;
        if (context.TryGetValue("point", out var pointValue))
            singlePoint = pointValue.Require<VisionPoint2D>("point");
        VisionCoordinatePoint2D? coordinatePoint = null;
        if (context.TryGetValue("coordinatePoint", out var coordinatePointValue))
            coordinatePoint = coordinatePointValue.Require<VisionCoordinatePoint2D>("coordinatePoint");
        if (mapPoints is null && RawParameter(node, "points", "pointsJson") is { } rawPoints &&
            rawPoints.ValueKind is JsonValueKind.Array or JsonValueKind.String)
            mapPoints = ParsePointsJson(rawPoints.ValueKind == JsonValueKind.String ? rawPoints.GetString() ?? "[]" : rawPoints.GetRawText());
        if (singlePoint is null && RawDouble(node, "pointX") is { } pointX && RawDouble(node, "pointY") is { } pointY)
            singlePoint = new VisionPoint2D(pointX, pointY);

        IReadOnlyList<VisionPoint2D>? sourcePoints = null;
        if (context.TryGetValue("sourcePoints", out var sourcePointsValue))
            sourcePoints = sourcePointsValue.Require<IReadOnlyList<VisionPoint2D>>("sourcePoints");
        IReadOnlyList<VisionPoint2D>? targetPoints = null;
        if (context.TryGetValue("targetPoints", out var targetPointsValue))
            targetPoints = targetPointsValue.Require<IReadOnlyList<VisionPoint2D>>("targetPoints");
        if (sourcePoints is null && RawParameter(node, "sourcePoints", "sourcePointsJson", "srcPointsJson", "fromPointsJson") is { } rawSourcePoints &&
            rawSourcePoints.ValueKind is JsonValueKind.Array or JsonValueKind.String)
            sourcePoints = ParsePointsJson(rawSourcePoints.ValueKind == JsonValueKind.String ? rawSourcePoints.GetString() ?? "[]" : rawSourcePoints.GetRawText());
        if (targetPoints is null && RawParameter(node, "targetPoints", "targetPointsJson", "dstPointsJson", "toPointsJson") is { } rawTargetPoints &&
            rawTargetPoints.ValueKind is JsonValueKind.Array or JsonValueKind.String)
            targetPoints = ParsePointsJson(rawTargetPoints.ValueKind == JsonValueKind.String ? rawTargetPoints.GetString() ?? "[]" : rawTargetPoints.GetRawText());
        if ((sourcePoints is null) != (targetPoints is null))
            throw new InvalidOperationException("image.register.pointCorrespondenceIncomplete: sourcePoints and targetPoints must be provided together.");

        var hasCoordinateInput = mapPoints is not null || singlePoint is not null || coordinatePoint is not null;
        var hasExplicitTransform = portTransform is not null || matrixText.Length > 0;
        var hasPointFitInput = sourcePoints is not null && targetPoints is not null;
        if (operation == RegisterOperation.Auto)
        {
            var coordinateOnly = RawBool(node, "coordinateOnly", "coordinatesOnly", "coordinateMode", "transformCoordinatesOnly", "transformOnlyCoordinates", "noImage", "skipImage", "noImageOutput") ?? false;
            if (coordinateOnly) operation = RegisterOperation.TransformCoordinates;
            else if (hasCoordinateInput) operation = RegisterOperation.TransformCoordinates;
            else if (hasExplicitTransform && source is not null && emitImage) operation = RegisterOperation.TransformImage;
            else if (hasExplicitTransform || hasPointFitInput) operation = RegisterOperation.GenerateMatrix;
            else if (reference is not null && source is not null) operation = RegisterOperation.GenerateMatrix;
            else operation = RegisterOperation.GenerateMatrix;
        }

        double[]? givenMatrix = null;
        ImageRegistrationAlgorithms.PointFitResult? fitResult = null;
        TemplateOutcome? templateOutcome = null;
        string frameSource;
        string frameTarget;
        var fromTemplate = false;
        if (portTransform is not null)
        {
            givenMatrix = portTransform.Matrix.ToArray();
            frameSource = string.IsNullOrWhiteSpace(portTransform.SourceFrame)
                ? sourceFrameParam.Length > 0 ? sourceFrameParam : source?.CoordinateFrame ?? "SourceImage"
                : portTransform.SourceFrame;
            frameTarget = string.IsNullOrWhiteSpace(portTransform.TargetFrame)
                ? targetFrameParam.Length > 0 ? targetFrameParam : reference?.CoordinateFrame ?? "TargetImage"
                : portTransform.TargetFrame;
        }
        else if (matrixText.Length > 0)
        {
            givenMatrix = ParseMatrixJson(matrixText);
            frameSource = sourceFrameParam.Length > 0 ? sourceFrameParam : source?.CoordinateFrame ?? "SourceImage";
            frameTarget = targetFrameParam.Length > 0 ? targetFrameParam : reference?.CoordinateFrame ?? "TargetImage";
        }
        else if (sourcePoints is not null && targetPoints is not null)
        {
            fitResult = ImageRegistrationAlgorithms.FitTransform(sourcePoints, targetPoints, modelText, cancellationToken);
            givenMatrix = fitResult.Matrix;
            frameSource = sourceFrameParam.Length > 0 ? sourceFrameParam : source?.CoordinateFrame ?? "SourceImage";
            frameTarget = targetFrameParam.Length > 0 ? targetFrameParam : reference?.CoordinateFrame ?? "TargetImage";
        }
        else
        {
            if (reference is null || source is null)
                throw new InvalidOperationException("image.register.inputsMissing: connect reference and image, or provide transform/transformMatrixJson/sourcePoints+targetPoints.");
            templateOutcome = RunTemplateRegistration(node, source, reference, cancellationToken);
            if (!templateOutcome.Found) return ValueTask.FromResult(templateOutcome.Failure!);
            givenMatrix = templateOutcome.Transform!.Matrix.ToArray();
            fromTemplate = true;
            frameSource = sourceFrameParam.Length > 0
                ? sourceFrameParam
                : !string.IsNullOrWhiteSpace(source.CoordinateFrame) && source.CoordinateFrame != "CurrentImage"
                    ? source.CoordinateFrame
                    : templateOutcome.Transform.SourceFrame;
            frameTarget = targetFrameParam.Length > 0
                ? targetFrameParam
                : !string.IsNullOrWhiteSpace(reference.CoordinateFrame) && reference.CoordinateFrame != "CurrentImage"
                    ? reference.CoordinateFrame
                    : templateOutcome.Transform.TargetFrame;
        }

        if (!ImageRegistrationAlgorithms.NormalizeMatrix(givenMatrix!, out var normalizedGiven))
            throw new InvalidOperationException("image.register.transformInvalid: registration matrix is singular, non-finite or cannot be normalized.");
        givenMatrix = normalizedGiven;
        var modelType = fromTemplate && NormalizeToken(modelText) is "auto" or ""
            ? "rigid"
            : ImageRegistrationAlgorithms.ValidateModel(givenMatrix, modelText);
        var inverseDirection = ParseInverseDirection(directionText);
        double[] effectiveMatrix;
        if (inverseDirection)
        {
            if (!ImageRegistrationAlgorithms.TryInvert(givenMatrix, out effectiveMatrix))
                throw new InvalidOperationException("image.register.transformSingular: direction=inverse requires an invertible registration matrix.");
        }
        else
        {
            effectiveMatrix = givenMatrix;
        }
        var effectiveSourceFrame = inverseDirection ? frameTarget : frameSource;
        var effectiveTargetFrame = inverseDirection ? frameSource : frameTarget;
        var sourceUnit = portTransform?.SourceUnit ?? "px";
        var targetUnit = portTransform?.TargetUnit ?? "px";
        var effectiveSourceUnit = inverseDirection ? targetUnit : sourceUnit;
        var effectiveTargetUnit = inverseDirection ? sourceUnit : targetUnit;
        var effectiveTransform = new VisionTransform2D(
            effectiveSourceFrame, effectiveTargetFrame, effectiveTargetUnit,
            effectiveMatrix[0], effectiveMatrix[1], effectiveMatrix[2],
            effectiveMatrix[3], effectiveMatrix[4], effectiveMatrix[5],
            effectiveMatrix[6], effectiveMatrix[7], effectiveMatrix[8],
            effectiveSourceUnit);
        var matrixJson = JsonSerializer.Serialize(effectiveMatrix);

        var score = fromTemplate ? templateOutcome!.Score : 1d;
        var registrationError = 0d;
        var registrationErrorAvailable = false;
        var registrationErrorUnit = "none";
        double meanAbsError = 0;
        double maxError = 0;
        double? reprojectionRms = null;
        string? residualsJson = null;
        var inlierCount = 0;
        if (sourcePoints is not null && targetPoints is not null)
        {
            if (sourcePoints.Count != targetPoints.Count)
                throw new InvalidOperationException($"image.register.pointCountMismatch: sourcePoints has {sourcePoints.Count}, targetPoints has {targetPoints.Count}.");
            var evaluation = fitResult is not null
                ? (Rms: fitResult.Rms, MaxError: fitResult.MaxError, Errors: fitResult.PointErrors)
                : ImageRegistrationAlgorithms.EvaluatePointErrors(givenMatrix, sourcePoints, targetPoints);
            reprojectionRms = evaluation.Rms;
            maxError = evaluation.MaxError;
            residualsJson = JsonSerializer.Serialize(evaluation.Errors);
            inlierCount = sourcePoints.Count;
            if (!fromTemplate)
            {
                registrationError = evaluation.Rms;
                registrationErrorAvailable = true;
                registrationErrorUnit = "pixel-rms";
            }
        }
        if (fromTemplate)
        {
            registrationError = Math.Max(0, 1 - templateOutcome!.Score);
            registrationErrorAvailable = true;
            registrationErrorUnit = "normalized-correlation";
        }

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase);
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var imageGenerated = false;
        var warpPerformed = false;
        var validPixelCount = 0;
        double overlapRatio = 0;
        var canvasWidth = 0;
        var canvasHeight = 0;
        var tileCount = 0;
        var tileColumns = 0;
        var tileRows = 0;
        var tileWidth = 0;
        var tileHeight = 0;
        var found = true;
        var reason = fromTemplate ? "matched" : fitResult is not null ? "matrix-fitted" : "matrix";
        VisionImage? outImg = null;
        VisionImage? validMaskImg = null;
        var validMaskJson = (string?)null;
        var transformedPointCount = 0;
        IReadOnlyList<VisionPoint2D>? transformedPoints = null;
        VisionPoint2D? transformedSinglePoint = null;
        VisionCoordinatePoint2D? transformedCoordinatePoint = null;

        if (operation == RegisterOperation.TransformImage && emitImage)
        {
            if (source is null)
                throw new InvalidOperationException("image.register.imageRequired: transformImage requires the image input.");
            int width;
            int height;
            if (preserveSize)
            {
                width = source.Width;
                height = source.Height;
            }
            else
            {
                width = outputWidthParam > 0 ? outputWidthParam : !fromTemplate && legacyWidth > 0 ? legacyWidth : 0;
                height = outputHeightParam > 0 ? outputHeightParam : !fromTemplate && legacyHeight > 0 ? legacyHeight : 0;
                if (width == 0) width = fromTemplate && reference is not null ? reference.Width : source.Width;
                if (height == 0) height = fromTemplate && reference is not null ? reference.Height : source.Height;
            }
            if (width < 1 || height < 1 || width > 32768 || height > 32768 || (long)width * height > maxPixels)
                throw new InvalidOperationException($"image.register.invalidOutputSize: output {width}x{height} must be 1..32768 per axis and within maxPixels={maxPixels}.");
            var interpolation = ParseInterpolation(interpolationText);
            var border = ParseBorderMode(borderModeText);
            var tileW = RawInt(node, "tileWidth") ?? tileSize;
            var tileH = RawInt(node, "tileHeight") ?? tileSize;
            if (tileW < 0 || tileH < 0)
                throw new InvalidOperationException("image.register.invalidTileSize: tileWidth/tileHeight must be non-negative.");
            if (tileW == 0) tileW = width;
            if (tileH == 0) tileH = height;
            ImageRegistrationAlgorithms.WarpResult warpResult;
            try
            {
                warpResult = ImageRegistrationAlgorithms.Warp(source.Mat, effectiveMatrix, width, height,
                    interpolation, border, borderValue, tileW, tileH, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            outImg = VisionImage.Own(warpResult.Image);
            validMaskImg = VisionImage.Own(warpResult.ValidMask);
            try
            {
                outImg.InheritMetadataFrom(source);
                outImg.SetCoordinateFrame(effectiveTargetFrame);
                validMaskImg.InheritMetadataFrom(source);
                validMaskImg.SetCoordinateFrame(effectiveTargetFrame);
                imageGenerated = true;
                warpPerformed = true;
                canvasWidth = width;
                canvasHeight = height;
                tileCount = warpResult.TileCount;
                tileColumns = warpResult.TileColumns;
                tileRows = warpResult.TileRows;
                tileWidth = warpResult.TileWidth;
                tileHeight = warpResult.TileHeight;
                validPixelCount = warpResult.ValidPixelCount;
                overlapRatio = warpResult.OverlapRatio;
                validMaskJson = JsonSerializer.Serialize(new
                {
                    width,
                    height,
                    validPixelCount,
                    overlapRatio,
                    validRatio = overlapRatio
                });
                if (reference is not null)
                {
                    var photoError = ImageRegistrationAlgorithms.Compare(outImg.Mat, reference.Mat, warpResult.ValidMask, cancellationToken);
                    if (photoError.Available)
                    {
                        registrationError = photoError.Rms;
                        meanAbsError = photoError.MeanAbsError;
                        registrationErrorAvailable = true;
                        registrationErrorUnit = "intensity-rms";
                        if (!fromTemplate) score = Math.Clamp(photoError.Ncc, 0, 1);
                    }
                }
                if (validPixelCount == 0)
                {
                    found = false;
                    reason = "no-overlap";
                }
                else if (minOverlapRatio > 0 && overlapRatio < minOverlapRatio)
                {
                    found = false;
                    reason = "overlap-below-minimum";
                }
                else if (maxRegistrationError > 0 && registrationErrorAvailable && registrationError > maxRegistrationError)
                {
                    found = false;
                    reason = "registration-error-above-maximum";
                }
                else
                {
                    reason = fromTemplate ? "matched" : "warped";
                }
            }
            catch
            {
                outImg.Dispose();
                validMaskImg.Dispose();
                throw;
            }
        }
        else
        {
            if (source is not null)
            {
                if (preserveSize)
                {
                    canvasWidth = source.Width;
                    canvasHeight = source.Height;
                }
                else
                {
                    canvasWidth = outputWidthParam > 0 ? outputWidthParam : !fromTemplate && legacyWidth > 0 ? legacyWidth : 0;
                    canvasHeight = outputHeightParam > 0 ? outputHeightParam : !fromTemplate && legacyHeight > 0 ? legacyHeight : 0;
                    if (canvasWidth == 0) canvasWidth = fromTemplate && reference is not null ? reference.Width : source.Width;
                    if (canvasHeight == 0) canvasHeight = fromTemplate && reference is not null ? reference.Height : source.Height;
                }
                if (canvasWidth > 0 && canvasHeight > 0)
                {
                    overlapRatio = ImageRegistrationAlgorithms.EstimateOverlapRatio(effectiveMatrix, source.Width, source.Height, canvasWidth, canvasHeight);
                    validPixelCount = (int)Math.Round(overlapRatio * canvasWidth * canvasHeight);
                }
                if (!registrationErrorAvailable && operation == RegisterOperation.GenerateMatrix && reference is not null &&
                    canvasWidth > 0 && canvasHeight > 0 && (long)canvasWidth * canvasHeight <= maxPixels)
                {
                    var interpolation = ParseInterpolation(interpolationText);
                    var border = ParseBorderMode(borderModeText);
                    var tempTileW = RawInt(node, "tileWidth") ?? tileSize;
                    var tempTileH = RawInt(node, "tileHeight") ?? tileSize;
                    if (tempTileW <= 0) tempTileW = canvasWidth;
                    if (tempTileH <= 0) tempTileH = canvasHeight;
                    var temporaryWarp = ImageRegistrationAlgorithms.Warp(source.Mat, effectiveMatrix, canvasWidth, canvasHeight,
                        interpolation, border, borderValue, tempTileW, tempTileH, cancellationToken);
                    try
                    {
                        var photoError = ImageRegistrationAlgorithms.Compare(temporaryWarp.Image, reference.Mat, temporaryWarp.ValidMask, cancellationToken);
                        if (photoError.Available)
                        {
                            registrationError = photoError.Rms;
                            meanAbsError = photoError.MeanAbsError;
                            registrationErrorAvailable = true;
                            registrationErrorUnit = "intensity-rms";
                            score = Math.Clamp(photoError.Ncc, 0, 1);
                        }
                    }
                    finally
                    {
                        temporaryWarp.Image.Dispose();
                        temporaryWarp.ValidMask.Dispose();
                    }
                }
            }
            if (operation == RegisterOperation.TransformCoordinates)
            {
                var mappedPoints = new List<VisionPoint2D>();
                if (mapPoints is not null)
                {
                    var mapped = ImageRegistrationAlgorithms.TransformPoints(effectiveMatrix, mapPoints, cancellationToken);
                    mappedPoints.AddRange(mapped);
                    transformedPoints = mapped;
                    transformedPointCount += mapped.Length;
                    if (mapped.Length == 1 && singlePoint is null)
                        transformedSinglePoint = mapped[0];
                }
                if (singlePoint is not null)
                {
                    var mapped = ImageRegistrationAlgorithms.TransformPoints(effectiveMatrix, [singlePoint.Value], cancellationToken);
                    transformedSinglePoint = mapped[0];
                    transformedPointCount++;
                    if (mapPoints is null)
                        transformedPoints = mapped;
                }
                if (coordinatePoint is not null)
                {
                    var input = coordinatePoint.Value;
                    var sourceCoordFrame = string.IsNullOrWhiteSpace(input.Frame) ? effectiveSourceFrame : input.Frame;
                    var sourceCoordUnit = string.IsNullOrWhiteSpace(input.Unit) ? "px" : input.Unit;
                    var targetCoordUnit = string.Equals(sourceCoordUnit, effectiveSourceUnit, StringComparison.OrdinalIgnoreCase)
                        ? effectiveTargetUnit
                        : sourceCoordUnit;
                    var coordinateTransform = new VisionTransform2D(
                        sourceCoordFrame, effectiveTargetFrame, targetCoordUnit,
                        effectiveMatrix[0], effectiveMatrix[1], effectiveMatrix[2],
                        effectiveMatrix[3], effectiveMatrix[4], effectiveMatrix[5],
                        effectiveMatrix[6], effectiveMatrix[7], effectiveMatrix[8],
                        sourceCoordUnit);
                    transformedCoordinatePoint = VisionTransform2DMath.Apply(coordinateTransform, input);
                    transformedPointCount++;
                }
                reason = "coordinates";
            }
            else
            {
                reason = fromTemplate ? "matched" : fitResult is not null ? "matrix-fitted" : "matrix";
            }
        }

        if (!registrationErrorAvailable && fromTemplate)
        {
            registrationError = Math.Max(0, 1 - templateOutcome!.Score);
            registrationErrorAvailable = true;
            registrationErrorUnit = "normalized-correlation";
        }
        if (operation == RegisterOperation.TransformImage && emitImage && found == false)
        {
            // 输出仍保留图像、有效掩膜与质量指标，方便调用方诊断，但 found=false 已由 reason 说明原因。
        }
        var metadataSource = outImg ?? source;
        var metadataJson = JsonSerializer.Serialize(metadataSource?.Metadata ?? new Dictionary<string, string>());
        var preservedMetadataKeys = metadataSource?.Metadata.Count ?? 0;

        if (operation == RegisterOperation.TransformCoordinates)
        {
            if (transformedPoints is not null)
                outputs["transformedPoints"] = VisionValue.PointList(transformedPoints);
            if (transformedSinglePoint is not null)
                outputs["transformedPoint"] = VisionValue.Point(transformedSinglePoint.Value);
            if (transformedCoordinatePoint is not null)
                outputs["transformedCoordinatePoint"] = VisionValue.CoordinatePoint(transformedCoordinatePoint.Value);
            outputs["pointCount"] = VisionValue.Integer(transformedPointCount);
        }
        else if (fitResult is not null || sourcePoints is not null)
        {
            outputs["pointCount"] = VisionValue.Integer(sourcePoints?.Count ?? 0);
        }

        if (outImg is not null)
        {
            outputs["image"] = VisionValue.Image(outImg);
            outputs["warpedImage"] = VisionValue.Image(outImg);
        }
        if (validMaskImg is not null)
            outputs["validMask"] = VisionValue.Image(validMaskImg);

        outputs["found"] = VisionValue.Boolean(found);
        outputs["score"] = VisionValue.Double(score);
        outputs["transform"] = VisionValue.Transform(effectiveTransform);
        outputs["transformMatrixJson"] = VisionValue.String(matrixJson);
        outputs["matrixJson"] = VisionValue.String(matrixJson);
        outputs["modelType"] = VisionValue.String(modelType);
        outputs["transformType"] = VisionValue.String(modelType);
        outputs["mappingDirection"] = VisionValue.String(inverseDirection ? "inverse" : "forward");
        outputs["sourceFrame"] = VisionValue.String(effectiveSourceFrame);
        outputs["targetFrame"] = VisionValue.String(effectiveTargetFrame);
        outputs["sourceCoordinateFrame"] = VisionValue.String(effectiveSourceFrame);
        outputs["targetCoordinateFrame"] = VisionValue.String(effectiveTargetFrame);
        outputs["reason"] = VisionValue.String(reason);
        outputs["registrationError"] = VisionValue.Double(registrationError);
        outputs["registrationRms"] = VisionValue.Double(registrationError);
        outputs["registrationErrorAvailable"] = VisionValue.Boolean(registrationErrorAvailable);
        outputs["registrationErrorUnit"] = VisionValue.String(registrationErrorUnit);
        outputs["meanAbsError"] = VisionValue.Double(meanAbsError);
        outputs["maxError"] = VisionValue.Double(maxError);
        outputs["overlapRatio"] = VisionValue.Double(overlapRatio);
        outputs["validRatio"] = VisionValue.Double(overlapRatio);
        outputs["validPixelRatio"] = VisionValue.Double(overlapRatio);
        outputs["overlapArea"] = VisionValue.Double(validPixelCount);
        outputs["validPixelCount"] = VisionValue.Integer(validPixelCount);
        outputs["imageGenerated"] = VisionValue.Boolean(imageGenerated);
        outputs["warpPerformed"] = VisionValue.Boolean(warpPerformed);
        outputs["tiled"] = VisionValue.Boolean(tileCount > 1);
        outputs["tileCount"] = VisionValue.Integer(tileCount);
        outputs["tileColumns"] = VisionValue.Integer(tileColumns);
        outputs["tileRows"] = VisionValue.Integer(tileRows);
        outputs["tileSize"] = VisionValue.Integer(Math.Max(tileWidth, tileHeight));
        outputs["outputWidth"] = VisionValue.Integer(canvasWidth);
        outputs["outputHeight"] = VisionValue.Integer(canvasHeight);
        outputs["width"] = VisionValue.Integer(canvasWidth);
        outputs["height"] = VisionValue.Integer(canvasHeight);
        outputs["metadataJson"] = VisionValue.String(metadataJson);
        outputs["preservedMetadataKeys"] = VisionValue.Integer(preservedMetadataKeys);
        if (validMaskJson is not null)
            outputs["validMaskJson"] = VisionValue.String(validMaskJson);
        if (reprojectionRms is not null)
            outputs["reprojectionRms"] = VisionValue.Double(reprojectionRms.Value);
        if (residualsJson is not null)
            outputs["residualsJson"] = VisionValue.String(residualsJson);
        if (sourcePoints is not null)
            outputs["inlierCount"] = VisionValue.Integer(inlierCount);
        if (fromTemplate && templateOutcome is not null)
        {
            outputs["angle"] = VisionValue.Double(templateOutcome.Angle);
            outputs["center"] = VisionValue.Point(new VisionPoint2D(templateOutcome.CenterX, templateOutcome.CenterY));
            outputs["templateBox"] = VisionValue.String(templateOutcome.TemplateBox);
            if (double.IsFinite(templateOutcome.RefinementScore))
                outputs["refinementScore"] = VisionValue.Double(templateOutcome.RefinementScore);
            if (templateOutcome.RefineRejectedReason is not null)
                outputs["refineRejectedReason"] = VisionValue.String(templateOutcome.RefineRejectedReason);
        }
        else
        {
            var rotationDeg = Math.Atan2(effectiveMatrix[3], effectiveMatrix[0]) * 180.0 / Math.PI;
            var center = source is not null
                ? effectiveTransform.Apply(new VisionPoint2D((source.Width - 1) / 2d, (source.Height - 1) / 2d))
                : new VisionPoint2D(0, 0);
            outputs["angle"] = VisionValue.Double(rotationDeg);
            outputs["center"] = VisionValue.Point(center);
            outputs["templateBox"] = VisionValue.String(string.Empty);
        }

        var diagItems = new List<(string Name, object? Value)>
        {
            ("found", found), ("operation", OperationName(operation)), ("reason", reason),
            ("modelType", modelType), ("mappingDirection", inverseDirection ? "inverse" : "forward"),
            ("sourceFrame", effectiveSourceFrame), ("targetFrame", effectiveTargetFrame),
            ("sourceCoordinateFrame", effectiveSourceFrame), ("targetCoordinateFrame", effectiveTargetFrame),
            ("sourceUnit", effectiveSourceUnit), ("targetUnit", effectiveTargetUnit),
            ("matrix", effectiveMatrix), ("matrixRowMajor", effectiveMatrix),
            ("inputWidth", source?.Width), ("inputHeight", source?.Height),
            ("outputWidth", canvasWidth), ("outputHeight", canvasHeight),
            ("imageGenerated", imageGenerated), ("warpPerformed", warpPerformed),
            ("interpolation", interpolationText), ("borderMode", borderModeText),
            ("borderValue", borderValue), ("preserveSize", preserveSize), ("emitImage", emitImage),
            ("tileSize", tileSize), ("tiled", tileCount > 1), ("tileCount", tileCount),
            ("tileColumns", tileColumns), ("tileRows", tileRows),
            ("validPixelCount", validPixelCount), ("overlapRatio", overlapRatio),
            ("registrationError", registrationError), ("registrationErrorAvailable", registrationErrorAvailable),
            ("registrationErrorUnit", registrationErrorUnit), ("meanAbsError", meanAbsError),
            ("maxError", maxError), ("score", score),
            ("metadataKeyCount", preservedMetadataKeys)
        };
        if (reprojectionRms is not null) diagItems.Add(("reprojectionRms", reprojectionRms.Value));
        if (fromTemplate && templateOutcome is not null)
        {
            diagItems.Add(("angleDeg", templateOutcome.Angle));
            diagItems.Add(("centerX", templateOutcome.CenterX));
            diagItems.Add(("centerY", templateOutcome.CenterY));
            diagItems.Add(("subpixelRefined", templateOutcome.Refined));
            diagItems.Add(("refinementScore", double.IsFinite(templateOutcome.RefinementScore) ? templateOutcome.RefinementScore : null));
            diagItems.Add(("refineRejectedReason", templateOutcome.RefineRejectedReason));
            diagItems.Add(("patchX", templateOutcome.X));
            diagItems.Add(("patchY", templateOutcome.Y));
            diagItems.Add(("patchWidth", templateOutcome.Width));
            diagItems.Add(("patchHeight", templateOutcome.Height));
            diagItems.Add(("templateBox", templateOutcome.TemplateBox));
            diagItems.Add(("angleRangeDeg", templateOutcome.AngleRangeDeg));
            diagItems.Add(("angleStepDeg", templateOutcome.AngleStepDeg));
            diagItems.Add(("angleWindowCoveredDeg", templateOutcome.AngleRangeDeg * 2));
        }
        var diagnostics = CoordinateValidation.Diagnostics(Type, diagItems.ToArray());
        outputs["diagnostics"] = VisionValue.String(diagnostics);

        summary["found"] = found;
        summary["score"] = score;
        summary["transform"] = effectiveTransform;
        summary["transformMatrixJson"] = matrixJson;
        summary["matrixJson"] = matrixJson;
        summary["modelType"] = modelType;
        summary["mappingDirection"] = inverseDirection ? "inverse" : "forward";
        summary["sourceFrame"] = effectiveSourceFrame;
        summary["targetFrame"] = effectiveTargetFrame;
        summary["reason"] = reason;
        summary["operation"] = OperationName(operation);
        summary["imageGenerated"] = imageGenerated;
        summary["warpPerformed"] = warpPerformed;
        summary["overlapRatio"] = overlapRatio;
        summary["validPixelCount"] = validPixelCount;
        summary["registrationError"] = registrationError;
        summary["registrationErrorAvailable"] = registrationErrorAvailable;
        summary["registrationErrorUnit"] = registrationErrorUnit;
        summary["meanAbsError"] = meanAbsError;
        summary["maxError"] = maxError;
        summary["tiled"] = tileCount > 1;
        summary["tileCount"] = tileCount;
        summary["outputWidth"] = canvasWidth;
        summary["outputHeight"] = canvasHeight;
        summary["metadataKeyCount"] = preservedMetadataKeys;
        summary["diagnostics"] = diagnostics;
        summary["algorithmBackend"] = "opencv";
        if (fromTemplate && templateOutcome is not null)
        {
            summary["angleDeg"] = templateOutcome.Angle;
            summary["centerX"] = templateOutcome.CenterX;
            summary["centerY"] = templateOutcome.CenterY;
            summary["templateBox"] = templateOutcome.TemplateBox;
            summary["angleRangeDeg"] = templateOutcome.AngleRangeDeg;
            summary["angleStepDeg"] = templateOutcome.AngleStepDeg;
            summary["subpixelRefined"] = templateOutcome.Refined;
            summary["refineOffsetX"] = templateOutcome.RefineOffsetX;
            summary["refineOffsetY"] = templateOutcome.RefineOffsetY;
            summary["refinementScore"] = double.IsFinite(templateOutcome.RefinementScore) ? templateOutcome.RefinementScore : null;
            summary["refineRejectedReason"] = templateOutcome.RefineRejectedReason;
            summary["algorithmBackend"] = "jlvision";
        }
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, templateOutcome?.Overlays));
    }

    private static string OperationName(RegisterOperation operation) => operation switch
    {
        RegisterOperation.GenerateMatrix => "generateMatrix",
        RegisterOperation.TransformImage => "transformImage",
        RegisterOperation.TransformCoordinates => "transformCoordinates",
        _ => "auto"
    };

    private static RegisterOperation ResolveOperation(string canonical, NodeDefinition node)
    {
        var text = canonical;
        if (!HasParameter(node, "operation"))
        {
            var alias = RawString(node, "mode", "action", "task", "operationMode", "registrationMode");
            if (string.IsNullOrWhiteSpace(alias))
            {
                var transformMode = RawString(node, "transformMode");
                if (!string.IsNullOrWhiteSpace(transformMode) && LooksLikeOperation(transformMode)) alias = transformMode;
            }
            if (!string.IsNullOrWhiteSpace(alias)) text = alias;
        }
        var normalized = NormalizeToken(text);
        return normalized switch
        {
            "" or "auto" => RegisterOperation.Auto,
            "register" or "registration" or "template" or "templatematching" or "templateregistration" or "templatematch" or "ncc"
                or "estimatematrix" or "estimate" or "generatematrix" or "generateregistrationmatrix" or "matrix"
                or "registrationmatrix" or "computematrix" or "solve" or "findtransform" => RegisterOperation.GenerateMatrix,
            "transformimage" or "warp" or "warpimage" or "applyimage" or "imagewarp" or "resample" or "apply" or "transform" or "imagetransform" => RegisterOperation.TransformImage,
            "transformcoordinates" or "transformcoordinate" or "coordinates" or "coordinate" or "transformpoints"
                or "transformpoint" or "points" or "point" or "mapcoordinates" or "map" or "coordinatetransform" or "coordinateonly"
                or "transformonly" => RegisterOperation.TransformCoordinates,
            _ => throw new InvalidOperationException($"image.register.operationUnsupported: unsupported operation '{text}'; use auto, generateMatrix, transformImage or transformCoordinates.")
        };
    }

    private static bool LooksLikeOperation(string text)
    {
        var normalized = NormalizeToken(text);
        return normalized is "auto" or "register" or "registration" or "template" or "templatematching" or "templateregistration"
            or "templatematch" or "ncc" or "estimatematrix" or "estimate" or "generatematrix" or "generateregistrationmatrix"
            or "matrix" or "registrationmatrix" or "computematrix" or "solve" or "findtransform" or "transformimage" or "warp"
            or "warpimage" or "applyimage" or "imagewarp" or "resample" or "apply" or "transform" or "imagetransform" or "transformcoordinates" or "transformcoordinate"
            or "coordinates" or "coordinate" or "transformpoints" or "transformpoint" or "points" or "point" or "mapcoordinates" or "map" or "coordinatetransform" or "coordinateonly" or "transformonly";
    }

    private static string ResolveModelText(NodeDefinition node)
    {
        var canonical = node.GetString("model", "auto");
        if (HasParameter(node, "model")) return canonical;
        var alias = RawString(node, "transformType", "transformModel", "registrationModel", "registrationType", "geometryModel", "transformKind");
        if (!string.IsNullOrWhiteSpace(alias)) return alias;
        var transformMode = RawString(node, "transformMode");
        if (!string.IsNullOrWhiteSpace(transformMode) && !LooksLikeOperation(transformMode)) return transformMode;
        return canonical;
    }

    private static string NormalizeToken(string? text)
        => (text ?? string.Empty).Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");

    private static bool ParseInverseDirection(string text)
    {
        var normalized = NormalizeToken(text);
        return normalized switch
        {
            "" or "forward" or "forwardmapping" or "sourcetotarget" or "source2target" or "standard" or "normal" => false,
            "inverse" or "reverse" or "backward" or "targettosource" or "target2source" or "inversemapping" or "backwardmapping" or "reversemapping" => true,
            _ => throw new InvalidOperationException($"image.register.directionUnsupported: unsupported direction '{text}'; use forward or inverse.")
        };
    }

    private static ImageRegistrationAlgorithms.RegistrationInterpolation ParseInterpolation(string text)
    {
        var normalized = NormalizeToken(text);
        return normalized switch
        {
            "" or "linear" or "bilinear" or "bilinearinterpolation" or "linearinterpolation" => ImageRegistrationAlgorithms.RegistrationInterpolation.Linear,
            "nearest" or "nearestneighbor" or "nearestneighbour" or "nearestneighborinterpolation" or "nearestneighbourinterpolation" or "nn" => ImageRegistrationAlgorithms.RegistrationInterpolation.Nearest,
            "cubic" or "bicubic" or "bicubicinterpolation" or "cubicinterpolation" or "cubicconvolution" => ImageRegistrationAlgorithms.RegistrationInterpolation.Cubic,
            _ => throw new InvalidOperationException($"image.register.interpolationUnsupported: unsupported interpolation '{text}'; use nearest, linear/bilinear or cubic/bicubic.")
        };
    }

    private static ImageRegistrationAlgorithms.RegistrationBorder ParseBorderMode(string text)
    {
        var normalized = NormalizeToken(text);
        return normalized switch
        {
            "" or "constant" or "constantborder" or "zero" or "zeroborder" or "zeropadding" or "fill" or "black" or "custom" => ImageRegistrationAlgorithms.RegistrationBorder.Constant,
            "replicate" or "replicateborder" or "replicated" or "edge" or "clamp" or "clamped" => ImageRegistrationAlgorithms.RegistrationBorder.Replicate,
            "reflect" or "reflectborder" or "mirrorreflect" => ImageRegistrationAlgorithms.RegistrationBorder.Reflect,
            "reflect101" or "reflect101border" or "default" or "mirror" or "mirror101" => ImageRegistrationAlgorithms.RegistrationBorder.Reflect101,
            "wrap" or "repeat" or "wrapborder" or "periodic" or "circular" => ImageRegistrationAlgorithms.RegistrationBorder.Wrap,
            _ => throw new InvalidOperationException($"image.register.borderModeUnsupported: unsupported border mode '{text}'; use constant, replicate, reflect, reflect101 or wrap.")
        };
    }

    private static double[] ReadBorderValue(NodeDefinition node)
    {
        if (HasParameter(node, "borderValue"))
        {
            var raw = RawParameter(node, "borderValue");
            if (raw is { ValueKind: JsonValueKind.String })
            {
                var text = raw.Value.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
                if (text is "white") return [255];
                if (text is "black" or "zero" or "") return [0];
            }
            var value = node.GetDouble("borderValue", 0);
            if (!double.IsFinite(value))
                throw new InvalidOperationException("image.register.borderValue must be finite.");
            return [value];
        }
        var alias = RawParameter(node, "fillValue", "borderFillValue", "borderFill", "fillColor", "borderColor", "constantValue");
        if (alias is null) return [0];
        if (alias.Value.ValueKind == JsonValueKind.Array)
        {
            var values = new List<double>();
            foreach (var item in alias.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var number) || !double.IsFinite(number))
                    throw new InvalidOperationException("image.register.borderValue array must contain finite numbers.");
                values.Add(number);
            }
            return values.Count == 0 ? [0] : values.ToArray();
        }
        if (alias.Value.ValueKind == JsonValueKind.Number && alias.Value.TryGetDouble(out var numeric) && double.IsFinite(numeric))
            return [numeric];
        if (alias.Value.ValueKind == JsonValueKind.String)
        {
            var text = alias.Value.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
            if (text is "white") return [255];
            if (text is "black" or "zero" or "") return [0];
            if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
                return [parsed];
        }
        throw new InvalidOperationException("image.register.borderValue must be a finite number, a finite number array or black/white.");
    }

    private static double[] ParseMatrixJson(string text)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(text); }
        catch (JsonException ex) { throw new InvalidOperationException($"image.register.matrixInvalid: transformMatrixJson is not valid JSON: {ex.Message}", ex); }
        using (document)
        {
            var root = document.RootElement;
            double[] values;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var items = root.EnumerateArray().ToArray();
                if (items.Length == 9 && items.All(item => item.ValueKind == JsonValueKind.Number))
                    values = items.Select(item => item.GetDouble()).ToArray();
                else if (items.Length == 6 && items.All(item => item.ValueKind == JsonValueKind.Number))
                {
                    var flat = items.Select(item => item.GetDouble()).ToArray();
                    values = [flat[0], flat[1], flat[2], flat[3], flat[4], flat[5], 0, 0, 1];
                }
                else if (items.Length is 2 or 3 && items.All(item => item.ValueKind == JsonValueKind.Array))
                {
                    var rows = items.Select(row => row.EnumerateArray().ToArray()).ToArray();
                    if (rows.All(row => row.All(item => item.ValueKind == JsonValueKind.Number)))
                    {
                        if (rows.Length == 3 && rows.All(row => row.Length == 3))
                            values = rows.SelectMany(row => row.Select(item => item.GetDouble())).ToArray();
                        else if (rows.Length == 2 && rows.All(row => row.Length == 3))
                        {
                            var flat = rows.SelectMany(row => row.Select(item => item.GetDouble())).ToArray();
                            values = [flat[0], flat[1], flat[2], flat[3], flat[4], flat[5], 0, 0, 1];
                        }
                        else throw new InvalidOperationException("image.register.matrixInvalid: nested transformMatrixJson must be 2x3 (affine) or 3x3 (homography).");
                    }
                    else throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson must contain finite numbers.");
                }
                else throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson must be a flat 6/9 number array or 2x3/3x3 nested array.");
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("matrix", out var matrixElement) ||
                    root.TryGetProperty("homography", out matrixElement) ||
                    root.TryGetProperty("transformMatrix", out matrixElement))
                    return ParseMatrixJson(matrixElement.GetRawText());
                if (root.TryGetProperty("row0", out var row0) && root.TryGetProperty("row1", out var row1) && root.TryGetProperty("row2", out var row2))
                {
                    static double[] Row(JsonElement row)
                    {
                        if (row.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("image.register.matrixInvalid: matrix row must be an array.");
                        var values = row.EnumerateArray().ToArray();
                        if (values.Length != 3 || values.Any(item => item.ValueKind != JsonValueKind.Number))
                            throw new InvalidOperationException("image.register.matrixInvalid: matrix row must contain 3 finite numbers.");
                        return values.Select(item => item.GetDouble()).ToArray();
                    }
                    values = [.. Row(row0), .. Row(row1), .. Row(row2)];
                }
                else throw new InvalidOperationException("image.register.matrixInvalid: object transformMatrixJson must contain matrix/homography or row0/row1/row2.");
            }
            else throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson must be a JSON array or object.");
            if (values.Length != 9 || values.Any(value => !double.IsFinite(value)))
                throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson must contain 9 finite numbers.");
            if (!ImageRegistrationAlgorithms.NormalizeMatrix(values, out var normalized))
                throw new InvalidOperationException("image.register.matrixInvalid: transformMatrixJson is singular or cannot be normalized.");
            return normalized;
        }
    }

    private static IReadOnlyList<VisionPoint2D> ParsePointsJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("image.register.pointsInvalid: pointsJson must be a JSON array.");
            var result = new List<VisionPoint2D>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                double x;
                double y;
                if (item.ValueKind == JsonValueKind.Array)
                {
                    var values = item.EnumerateArray().ToArray();
                    if (values.Length < 2 || values[0].ValueKind != JsonValueKind.Number || values[1].ValueKind != JsonValueKind.Number)
                        throw new InvalidOperationException("image.register.pointsInvalid: each point array must contain [x,y] finite numbers.");
                    x = values[0].GetDouble();
                    y = values[1].GetDouble();
                }
                else if (item.ValueKind == JsonValueKind.Object &&
                         (item.TryGetProperty("x", out var xElement) || item.TryGetProperty("X", out xElement)) &&
                         (item.TryGetProperty("y", out var yElement) || item.TryGetProperty("Y", out yElement)) &&
                         xElement.ValueKind == JsonValueKind.Number && yElement.ValueKind == JsonValueKind.Number)
                {
                    x = xElement.GetDouble();
                    y = yElement.GetDouble();
                }
                else throw new InvalidOperationException("image.register.pointsInvalid: each point must be [x,y] or {x,y} with finite numbers.");
                if (!double.IsFinite(x) || !double.IsFinite(y))
                    throw new InvalidOperationException("image.register.pointsInvalid: point coordinates must be finite.");
                result.Add(new VisionPoint2D(x, y));
            }
            return result;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"image.register.pointsInvalid: pointsJson is not valid JSON: {ex.Message}", ex);
        }
    }

    private static bool HasParameter(NodeDefinition node, string name)
    {
        if (node.Parameters is null) return false;
        foreach (var key in node.Parameters.Keys)
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static JsonElement? RawParameter(NodeDefinition node, params string[] names)
    {
        if (node.Parameters is null) return null;
        foreach (var name in names)
        {
            if (node.Parameters.TryGetValue(name, out var exact)) return exact;
            foreach (var pair in node.Parameters)
                if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        }
        return null;
    }

    private static string? RawString(NodeDefinition node, params string[] names)
    {
        var raw = RawParameter(node, names);
        if (raw is null) return null;
        return raw.Value.ValueKind switch
        {
            JsonValueKind.String => raw.Value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => raw.Value.GetRawText()
        };
    }

    private static bool? RawBool(NodeDefinition node, params string[] names)
    {
        var raw = RawParameter(node, names);
        if (raw is null) return null;
        if (raw.Value.ValueKind == JsonValueKind.True) return true;
        if (raw.Value.ValueKind == JsonValueKind.False) return false;
        if (raw.Value.ValueKind == JsonValueKind.String && bool.TryParse(raw.Value.GetString(), out var parsed)) return parsed;
        return null;
    }

    private static double? RawDouble(NodeDefinition node, params string[] names)
    {
        var raw = RawParameter(node, names);
        if (raw is null) return null;
        if (raw.Value.ValueKind == JsonValueKind.Number && raw.Value.TryGetDouble(out var number)) return number;
        if (raw.Value.ValueKind == JsonValueKind.String && double.TryParse(raw.Value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static int? RawInt(NodeDefinition node, params string[] names)
    {
        var value = RawDouble(node, names);
        if (value is null || !double.IsFinite(value.Value)) return null;
        return (int)Math.Round(value.Value);
    }

    private static string ResolveAliasIfCanonicalAbsent(NodeDefinition node, string canonicalName, string canonicalValue, params string[] aliases)
    {
        if (HasParameter(node, canonicalName)) return canonicalValue;
        var alias = RawString(node, aliases);
        return string.IsNullOrWhiteSpace(alias) ? canonicalValue : alias;
    }

    private TemplateOutcome RunTemplateRegistration(
        NodeDefinition node, VisionImage source, VisionImage reference, CancellationToken cancellationToken)
    {
        var x = node.GetInt("x", 0); var y = node.GetInt("y", 0);
        var width = node.GetInt("width", 0); var height = node.GetInt("height", 0);
        if (width == 0) width = reference.Width - x;
        if (height == 0) height = reference.Height - y;
        var range = node.GetDouble("angleRangeDeg", 15); var step = node.GetDouble("angleStepDeg", 1); var score = node.GetDouble("minScore", .7);
        if (x < 0 || y < 0 || width < 8 || height < 8 || (long)x + width > reference.Width || (long)y + height > reference.Height || width > source.Width || height > source.Height)
            throw new InvalidOperationException("Reference patch must be at least 8x8, inside the reference, and fit in the scene.");
        if (!double.IsFinite(range) || range is < 0 or > 180 || !double.IsFinite(step) || step is < .1 or > 30 || !double.IsFinite(score) || score is <= 0 or > 1)
            throw new InvalidOperationException("Invalid registration angle range, step or minimum score.");
        using var referenceNative = JLVisionImages.FromMat(reference.Mat);
        using var patchNative = referenceNative.CropRectangle1(y, x, y + height - 1, x + width - 1);
        using var patch = VisionImage.Own(JLVisionImages.ToMat(patchNative));
        using (var native = JLVisionImages.FromMat(patch.Mat))
        using (var channels = native.CountChannels())
        using (var gray = channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray())
        using (var domain = gray.GetDomain())
        {
            _ = gray.Intensity(domain, out double deviation);
            if (deviation < 1e-6)
                return new TemplateOutcome(false, 0, null, 0, 0, 0, $"{x},{y},{width},{height}", x, y, width, height, range, step, 0, 0, false, double.NaN, null,
                    Missing("reference-patch-has-no-texture", x, y, width, height, range, step), null);
        }
        var parameters = new Dictionary<string, JsonElement>
        {
            ["angleRangeDeg"] = JsonSerializer.SerializeToElement(range), ["angleStepDeg"] = JsonSerializer.SerializeToElement(step),
            ["minScore"] = JsonSerializer.SerializeToElement(score)
        };
        var match = JLVisionMatching.Execute(new(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source), ["template"] = VisionValue.Image(patch) }),
            new NodeDefinition(node.Id, "match.template", null, null, parameters), false, cancellationToken);
        if (!match.Outputs["found"].Require<bool>("found"))
        {
            var reason = "angle-window-no-candidate";
            if (match.Summary.TryGetValue("rawCandidateCount", out var raw) && Convert.ToInt64(raw) > 0)
                reason = "score-below-minimum";
            else
            {
                var diagnosticParameters = new Dictionary<string, JsonElement>(parameters) { ["minScore"] = JsonSerializer.SerializeToElement(0d) };
                var diagnostic = JLVisionMatching.Execute(
                    new(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source), ["template"] = VisionValue.Image(patch) }),
                    new NodeDefinition(node.Id, "match.template", null, null, diagnosticParameters), false, cancellationToken);
                if (diagnostic.Outputs["found"].Require<bool>("found") ||
                    diagnostic.Summary.TryGetValue("rawCandidateCount", out var diagnosticRaw) && Convert.ToInt64(diagnosticRaw) > 0)
                    reason = "score-below-minimum";
            }
            return new TemplateOutcome(false, 0, null, 0, 0, 0, $"{x},{y},{width},{height}", x, y, width, height, range, step, 0, 0, false, double.NaN, null,
                Missing(reason, x, y, width, height, range, step), null);
        }
        var angle = match.Outputs["angle"].Require<double>("angle") * Math.PI / 180;
        var c = Math.Cos(angle); var s = Math.Sin(angle);
        var halfX = (width - 1) / 2d; var halfY = (height - 1) / 2d;
        var centerX = match.Outputs["x"].Require<double>("x") + Math.Abs(c) * halfX + Math.Abs(s) * halfY;
        var centerY = match.Outputs["y"].Require<double>("y") + Math.Abs(s) * halfX + Math.Abs(c) * halfY;
        var refineOffsetX = 0d; var refineOffsetY = 0d; var refined = false;
        var refinementScore = double.NaN; string? refineRejectedReason = null;
        if (node.GetBool("subpixelRefine", false) && Math.Abs(match.Outputs["angle"].Require<double>("angle")) <= 5)
        {
            using var sceneGray = RecognitionImageHelpers.ToGray8(source.Mat);
            using var patchGray = RecognitionImageHelpers.ToGray8(patch.Mat);
            sceneGray.GetArray(out byte[] sceneBytes); patchGray.GetArray(out byte[] patchBytes);
            var originX = (int)Math.Round(match.Outputs["x"].Require<double>("x"));
            var originY = (int)Math.Round(match.Outputs["y"].Require<double>("y"));
            var refinement = RegistrationRefinement.Refine(sceneBytes, source.Width, patchBytes, width, height, originX, originY);
            refinementScore = refinement.RecomputedScore;
            if (!refinement.LocalMaximum)
                refineRejectedReason = "peak-not-local-maximum";
            else if (refinement.RecomputedScore < score - 1e-12)
                refineRejectedReason = "refined-score-below-minimum";
            else if (refinement.PeakScore > 0)
            {
                refineOffsetX = refinement.OffsetX; refineOffsetY = refinement.OffsetY; refined = true;
                centerX += refineOffsetX; centerY += refineOffsetY;
            }
        }
        var transform = new VisionTransform2D("CurrentImage", "ReferenceImage", "px", c, -s, x + halfX - c * centerX + s * centerY,
            s, c, y + halfY - s * centerX - c * centerY, 0, 0, 1);
        cancellationToken.ThrowIfCancellationRequested();
        return new TemplateOutcome(true, match.Outputs["score"].Require<double>("score"), transform,
            match.Outputs["angle"].Require<double>("angle"), centerX, centerY, $"{x},{y},{width},{height}",
            x, y, width, height, range, step, refineOffsetX, refineOffsetY, refined, refinementScore, refineRejectedReason, null, match.Overlays);
    }

    private static NodeExecutorResult Missing(string reason, int x, int y, int width, int height, double range, double step)
    {
        var templateBox = $"{x},{y},{width},{height}";
        var diag = CoordinateValidation.Diagnostics("image.register", ("found", false), ("reason", reason),
            ("templateBox", templateBox), ("patchX", x), ("patchY", y), ("patchWidth", width), ("patchHeight", height),
            ("angleRangeDeg", range), ("angleStepDeg", step), ("angleWindowCoveredDeg", range * 2));
        return new(new Dictionary<string, VisionValue>
        { ["found"] = VisionValue.Boolean(false), ["score"] = VisionValue.Double(0), ["reason"] = VisionValue.String(reason),
          ["templateBox"] = VisionValue.String(templateBox), ["diagnostics"] = VisionValue.String(diag) },
        new Dictionary<string, object?> { ["found"] = false, ["reason"] = reason, ["templateBox"] = templateBox,
            ["angleRangeDeg"] = range, ["angleStepDeg"] = step, ["algorithmBackend"] = "jlvision", ["diagnostics"] = diag });
    }
}

public sealed class ImageWarpAffineNode : IVisionNodeExecutor
{
    public string Type => "image.warpAffine";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "jlvision"),
            cancellationToken: cancellationToken);
var source = ctx.Source;
var rawT = PixelAffine.Read(context);

var mappingDirection = node.GetString("mappingDirection", "forward").Trim().ToLowerInvariant();
if (mappingDirection is not ("forward" or "inverse"))
    throw new InvalidOperationException("image.warpAffine mappingDirection must be forward or inverse.");
var t = mappingDirection == "inverse" ? VisionTransform2DMath.Inverse(rawT) : rawT;

var determinant = t.H00 * t.H11 - t.H01 * t.H10;
var minDet = node.GetDouble("minDeterminant", 1e-6);
var maxCond = node.GetDouble("maxConditionNumber", 10_000);
if (!double.IsFinite(minDet) || minDet <= 0)
    throw new InvalidOperationException("image.warpAffine minDeterminant must be finite and > 0.");
if (!double.IsFinite(maxCond) || maxCond < 1)
    throw new InvalidOperationException("image.warpAffine maxConditionNumber must be finite and >= 1.");

var norm1A = Math.Max(Math.Abs(t.H00) + Math.Abs(t.H10), Math.Abs(t.H01) + Math.Abs(t.H11));
var norm1InvA = Math.Max(Math.Abs(t.H11) + Math.Abs(t.H10), Math.Abs(t.H01) + Math.Abs(t.H00)) / Math.Max(1e-18, Math.Abs(determinant));
var conditionNumber = norm1A * norm1InvA;
if (Math.Abs(determinant) < minDet || conditionNumber > maxCond)
    throw new InvalidOperationException(
        $"image.warpAffine.nearSingularMatrix: determinant={determinant:E3} (min={minDet:E3}), conditionNumber={conditionNumber:0.##} (max={maxCond:0.##}).");

var (width, height) = PixelAffine.Size(node, source.Width, source.Height);
var interpolation = node.GetString("interpolation", "linear").Trim().ToLowerInvariant();
if (interpolation is not ("nearest" or "linear" or "cubic" or "lanczos"))
    throw new InvalidOperationException("Interpolation must be nearest, linear, cubic or lanczos.");

var borderModeName = node.GetString("borderMode", "constant").Trim().ToLowerInvariant();
var borderType = borderModeName switch
{
    "constant" => BorderTypes.Constant,
    "reflect" => BorderTypes.Reflect,
    "reflect101" => BorderTypes.Reflect101,
    "replicate" => BorderTypes.Replicate,
    _ => throw new InvalidOperationException("image.warpAffine borderMode must be constant, reflect, reflect101 or replicate.")
};
var borderValue = node.GetDouble("borderValue", 0);
if (!double.IsFinite(borderValue) || borderValue is < 0 or > 65535)
    throw new InvalidOperationException("image.warpAffine borderValue must be finite in 0..65535.");

var tileSize = node.GetInt("tileSize", 0);
if (tileSize != 0 && (tileSize is < 64 or > 4096))
    throw new InvalidOperationException("image.warpAffine tileSize must be 0 (off) or within 64..4096.");

var useOpenCvPath = interpolation is "cubic" or "lanczos"
    || borderModeName != "constant"
    || borderValue != 0
    || tileSize > 0
    || source.Mat.Depth() != MatType.CV_8U
    || source.Mat.Channels() == 4;

Mat warpedMat;
var tileCount = 1;
string backendUsed;
if (!useOpenCvPath)
{
    backendUsed = "jlvision";
    using var native = JLVisionImages.FromMat(source.Mat);
    var matrix = PixelAffine.Native(t);
    using var matrixData = matrix.RawData;
    using var warped = native.AffineTransImageSize(matrix, interpolation == "nearest" ? "nearest_neighbor" : "bilinear", width, height);
    warpedMat = JLVisionImages.ToMat(warped);
}
else
{
    backendUsed = "opencv";
    var cvInter = interpolation switch
    {
        "nearest" => InterpolationFlags.Nearest,
        "cubic" => InterpolationFlags.Cubic,
        "lanczos" => InterpolationFlags.Lanczos4,
        _ => InterpolationFlags.Linear
    };
    warpedMat = new Mat(height, width, source.Mat.Type(), Scalar.All(borderValue));
    try
    {
        if (tileSize > 0 && (width > tileSize || height > tileSize))
        {
            tileCount = 0;
            for (var ty = 0; ty < height; ty += tileSize)
            {
                var th = Math.Min(tileSize, height - ty);
                for (var tx = 0; tx < width; tx += tileSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tw = Math.Min(tileSize, width - tx);
                    using var tileMat = new Mat(2, 3, MatType.CV_64FC1);
                    tileMat.Set(0, 0, t.H00); tileMat.Set(0, 1, t.H01); tileMat.Set(0, 2, t.H02 - tx);
                    tileMat.Set(1, 0, t.H10); tileMat.Set(1, 1, t.H11); tileMat.Set(1, 2, t.H12 - ty);
                    using var dstView = new Mat(warpedMat, new Rect(tx, ty, tw, th));
                    Cv2.WarpAffine(source.Mat, dstView, tileMat, new Size(tw, th), cvInter, borderType, Scalar.All(borderValue));
                    tileCount++;
                }
            }
        }
        else
        {
            using var m = new Mat(2, 3, MatType.CV_64FC1);
            m.Set(0, 0, t.H00); m.Set(0, 1, t.H01); m.Set(0, 2, t.H02);
            m.Set(1, 0, t.H10); m.Set(1, 1, t.H11); m.Set(1, 2, t.H12);
            Cv2.WarpAffine(source.Mat, warpedMat, m, new Size(width, height), cvInter, borderType, Scalar.All(borderValue));
        }
    }
    catch
    {
        warpedMat.Dispose();
        throw;
    }
}

// Exclude a one-pixel source margin for bilinear/higher-order interpolation.
var margin = interpolation == "nearest" ? 0 : 1;
using var support = new JlRegion();
if (source.Width > 2 * margin && source.Height > 2 * margin)
    support.GenRectangle1((double)margin, (double)margin, (double)source.Height - 1 - margin, (double)source.Width - 1 - margin);
else
    support.GenEmptyRegion();
var valid = PixelAffine.Transform(JLVisionRegions.FromNative(support, source.Width, source.Height, cancellationToken), t, width, height, cancellationToken);
var validPixelCount = valid.Components.Sum(component => component.Runs.Sum(run => (long)run.EndColumn - run.StartColumn + 1));
if (validPixelCount <= 0)
{
    warpedMat.Dispose();
    throw new InvalidOperationException("image.warpAffine validRegion is empty; the transform maps all source support outside the output canvas.");
}

var validMaskMat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
var validMaskRows = validMaskMat.AsRows<byte>();
foreach (var comp in valid.Components)
    foreach (var run in comp.Runs)
    {
        if (run.Row < 0 || run.Row >= height) continue;
        var c0 = Math.Max(0, run.StartColumn);
        var c1 = Math.Min(width - 1, run.EndColumn);
        var span = validMaskRows[run.Row];
        for (var c = c0; c <= c1; c++) span[c] = 255;
    }
var validMaskImg = VisionImage.Own(validMaskMat);

// Affine decomposition: scaleX, scaleY, rotationDeg, shear
var scaleX = Math.Sqrt(t.H00 * t.H00 + t.H10 * t.H10);
var rotationDeg = Math.Atan2(t.H10, t.H00) * 180.0 / Math.PI;
var shear = scaleX > 1e-12 ? (t.H00 * t.H01 + t.H10 * t.H11) / (scaleX * scaleX) : 0d;
var scaleY = scaleX > 1e-12 ? determinant / scaleX : 0d;
var affineComponentsJson = JsonSerializer.Serialize(new
{
    mappingDirection,
    scaleX = Math.Round(scaleX, 6),
    scaleY = Math.Round(scaleY, 6),
    rotationDeg = Math.Round(rotationDeg, 6),
    shear = Math.Round(shear, 6),
    translationX = Math.Round(t.H02, 6),
    translationY = Math.Round(t.H12, 6),
    determinant = Math.Round(determinant, 8),
    conditionNumber = Math.Round(conditionNumber, 4)
});

VisionRoi? inputRoi = context.TryGetValue("roi", out var roiVal) ? roiVal.Require<VisionRoi>("roi") : node.GetRoi();
var warpedRoi = inputRoi is null ? null : TransformRoiAffine(inputRoi, t);

cancellationToken.ThrowIfCancellationRequested();
var diag = CoordinateValidation.Diagnostics(Type,
    ("width", width), ("height", height), ("interpolation", interpolation),
    ("mappingDirection", mappingDirection), ("borderMode", borderModeName), ("borderValue", borderValue),
    ("tileSize", tileSize), ("tileCount", tileCount),
    ("sourceWidth", source.Width), ("sourceHeight", source.Height), ("algorithmBackend", backendUsed),
    ("canvasAnchor", "output (0,0); translation terms are preserved when width/height change"),
    ("determinant", determinant), ("conditionNumber", conditionNumber),
    ("scaleX", scaleX), ("scaleY", scaleY), ("rotationDeg", rotationDeg), ("shear", shear),
    ("supportMarginPx", margin), ("validPixelCount", validPixelCount),
    ("roiWarped", warpedRoi is not null),
    ("validRegionContract", interpolation == "nearest" ? "nearest-neighbor source pixel support" : "interpolated source support eroded by 1 px"),
    ("coordinateContract", "source-to-target pixel-centre affine; origin top-left; homogeneous normalized; JLVision row/column corner conversion +0.5"),
    ("matrix", new[] { t.H00, t.H01, t.H02, t.H10, t.H11, t.H12, t.H20, t.H21, t.H22 }));

var outImg = VisionImage.Own(warpedMat);
var outputs = new Dictionary<string, VisionValue>
{
    ["image"] = VisionValue.Image(outImg),
    ["validRegion"] = VisionValue.Region(valid),
    ["validPixelCount"] = VisionValue.Integer(validPixelCount),
    ["affineComponentsJson"] = VisionValue.String(affineComponentsJson),
    ["diagnostics"] = VisionValue.String(diag)
};
if (warpedRoi is not null) outputs["warpedRoi"] = VisionValue.Roi(warpedRoi);

var summary = new Dictionary<string, object?>
{
    ["width"] = width, ["height"] = height, ["interpolation"] = interpolation,
    ["mappingDirection"] = mappingDirection, ["borderMode"] = borderModeName,
    ["tileSize"] = tileSize, ["tileCount"] = tileCount,
    ["scaleX"] = scaleX, ["scaleY"] = scaleY, ["rotationDeg"] = rotationDeg, ["shear"] = shear,
    ["determinant"] = determinant, ["conditionNumber"] = conditionNumber,
    ["affineComponentsJson"] = affineComponentsJson,
    ["validPixelCount"] = validPixelCount, ["algorithmBackend"] = backendUsed, ["diagnostics"] = diag
};
return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(outputs, summary),
    outputImage: outImg, validMaskImage: validMaskImg, algorithmBackend: backendUsed));
    }

    private static VisionRoi TransformRoiAffine(VisionRoi roi, VisionTransform2D t)
    {
VisionRoiPoint MapPt(double x, double y)
{
    var q = t.Apply(new VisionPoint2D(x, y));
    return new VisionRoiPoint(q.X, q.Y);
}

return roi.Type switch
{
    VisionRoiType.Rectangle => new VisionRoi(
        VisionRoiType.Polygon,
        Points:
        [
            MapPt(roi.X ?? 0, roi.Y ?? 0),
            MapPt((roi.X ?? 0) + (roi.Width ?? 0), roi.Y ?? 0),
            MapPt((roi.X ?? 0) + (roi.Width ?? 0), (roi.Y ?? 0) + (roi.Height ?? 0)),
            MapPt(roi.X ?? 0, (roi.Y ?? 0) + (roi.Height ?? 0))
        ]),
    VisionRoiType.Circle => roi with
    {
        X = t.Apply(new VisionPoint2D(roi.X ?? 0, roi.Y ?? 0)).X,
        Y = t.Apply(new VisionPoint2D(roi.X ?? 0, roi.Y ?? 0)).Y
    },
    VisionRoiType.Polygon => roi with
    {
        Points = roi.Points?.Select(p => MapPt(p.X, p.Y)).ToArray()
    },
    VisionRoiType.Brush => roi with
    {
        Strokes = roi.Strokes?.Select(s => s with
        {
            Points = s.Points.Select(p => MapPt(p.X, p.Y)).ToArray()
        }).ToArray()
    },
    _ => roi
};
    }
}

public sealed class RegionMorphologyNode : IVisionNodeExecutor
{
    public string Type => "region.morphology";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var source = context.Require<VisionRegion>("region");
        if (source.Width < 1 || source.Height < 1) throw new InvalidOperationException("region.morphology requires positive canvas dimensions.");
        if (source.Components is null) throw new InvalidOperationException("region.morphology region.Components must be non-null.");
        if (source.Width > 16384 || source.Height > 16384)
            throw new InvalidOperationException("region.morphology canvas must be at most 16384 per axis.");
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("region.morphology maxPixels must be within 1000..500000000.");
        if ((long)source.Width * source.Height > maxPixels)
            throw new InvalidOperationException(
                $"region.morphology.pixelBudgetExceeded: canvas is {source.Width}x{source.Height} ({(long)source.Width * source.Height} px), above maxPixels={maxPixels}.");
        var width = node.GetInt("kernelWidth", 3); var height = node.GetInt("kernelHeight", 3);
        if (width is < 1 or > 255 || height is < 1 or > 255 || width % 2 == 0 || height % 2 == 0)
            throw new InvalidOperationException("Region kernel width and height must be odd integers in 1..255.");
        var op = CoordinateValidation.RequireNonEmpty(node.GetString("operation", "open"), "operation").ToLowerInvariant();
        if (op is not ("erode" or "dilate" or "open" or "close"))
            throw new InvalidOperationException("Unsupported region morphology operation.");
        var unionFirst = node.GetBool("unionFirst", false);
        var emptyPolicy = CoordinateValidation.RequireNonEmpty(node.GetString("emptyPolicy", "empty"), "emptyPolicy").ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail")) throw new InvalidOperationException("region.morphology emptyPolicy must be empty or fail.");
        using var native = JLVisionRegions.ToNative(source);
        using var input = unionFirst ? native.Union1() : native.CopyObj(1, -1);
        using var processed = op switch
        {
            "erode" => input.ErosionRectangle1(width, height), "dilate" => input.DilationRectangle1(width, height),
            "open" => input.OpeningRectangle1(width, height), "close" => input.ClosingRectangle1(width, height),
            _ => throw new InvalidOperationException("Unsupported region morphology operation.")
        };
        using var bounds = new JlRegion(0d, 0d, (double)source.Height - 1, (double)source.Width - 1);
        using var clipped = processed.Intersection(bounds);
        var outputRegion = JLVisionRegions.FromNative(clipped, source.Width, source.Height, cancellationToken)
            .WithMetadata(source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
        var baseResult = RegionNodeHelpers.Result(outputRegion, cancellationToken);
        return ValueTask.FromResult(RegionNodeHelpers.Complete(baseResult, cancellationToken, () =>
        {
            var outCount = baseResult.Summary.TryGetValue("count", out var cs) ? Convert.ToInt32(cs) : 0;
            if (outCount == 0 && emptyPolicy == "fail")
                throw new InvalidOperationException("region.morphology produced an empty region and emptyPolicy=fail.");
            var inputArea = JLVisionRegions.PixelArea(source);
            var outputArea = JLVisionRegions.PixelArea(outputRegion);
            var mappings = RegionNodeHelpers.SourceMappings(outputRegion, source, null, "morphology", cancellationToken);
            var bridgedPairs = RegionNodeHelpers.BridgedPairs(mappings);
            var warnings = bridgedPairs.Count > 0 ? new[] { new { code = "objects-bridged", pairs = bridgedPairs } } : Array.Empty<object>();
            var diag = CoordinateValidation.Diagnostics(Type, ("operation", op), ("kernelWidth", width), ("kernelHeight", height),
                ("unionFirst", unionFirst), ("emptyPolicy", emptyPolicy), ("outputCount", outCount), ("inputObjects", source.Components.Count),
                ("inputArea", inputArea), ("outputArea", outputArea), ("addedPixels", outputArea - inputArea), ("maxPixels", maxPixels),
                ("coordinateSystem", source.CoordinateSystem), ("schemaVersion", source.SchemaVersion), ("sourceRegionId", source.SourceRegionId),
                ("bridgedObjectPairs", bridgedPairs), ("warningCount", warnings.Length));
            var outputs = new Dictionary<string, VisionValue>(baseResult.Outputs)
            {
                ["diagnostics"] = VisionValue.String(diag), ["sourceMappings"] = VisionValue.String(mappings),
                ["warningCount"] = VisionValue.Integer(warnings.Length)
            };
            var summary = new Dictionary<string, object?>(baseResult.Summary)
            {
                ["operation"] = op, ["kernelWidth"] = width, ["kernelHeight"] = height, ["unionFirst"] = unionFirst,
                ["inputArea"] = inputArea, ["outputArea"] = outputArea, ["addedPixels"] = outputArea - inputArea,
                ["bridgedObjectPairs"] = bridgedPairs, ["sourceMappings"] = mappings,
                ["warningCount"] = warnings.Length, ["diagnostics"] = diag
            };
            return baseResult with { Outputs = outputs, Summary = summary };
        }));
    }
}

public sealed class RegionTransformNode : IVisionNodeExecutor
{
    public string Type => "region.transform";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var source = context.Require<VisionRegion>("region");
        if (source.Width < 1 || source.Height < 1) throw new InvalidOperationException("region.transform requires a non-empty region canvas.");
        if (source.Components.Count > 100_000) throw new InvalidOperationException("region.transform refuses more than 100000 region objects.");
        var transform = PixelAffine.Read(context);
        var (width, height) = PixelAffine.Size(node, source.Width, source.Height);
        var det = transform.H00 * transform.H11 - transform.H01 * transform.H10;
        var transformed = PixelAffine.TransformWithStats(source, transform, width, height, cancellationToken);
        var result = RegionNodeHelpers.Result(transformed.Region, cancellationToken);
        var area = result.Outputs.TryGetValue("area", out var a) ? a.Value : null;
        var count = result.Outputs.TryGetValue("count", out var c) ? c.Value : null;
        var clippedPixels = Math.Max(0, transformed.AreaBeforeClip - JLVisionRegions.PixelArea(transformed.Region));
        var matrix = new[] { transform.H00, transform.H01, transform.H02, transform.H10, transform.H11, transform.H12, transform.H20, transform.H21, transform.H22 };
        var diag = CoordinateValidation.Diagnostics(Type,
            ("sourceWidth", source.Width), ("sourceHeight", source.Height), ("width", width), ("height", height),
            ("determinant", det), ("sourceObjects", source.Components.Count), ("objectsBeforeClip", transformed.ObjectsBeforeClip),
            ("areaBeforeClip", transformed.AreaBeforeClip), ("area", area), ("count", count),
            ("clippedPixels", clippedPixels),
            ("objectsLostAfterClip", transformed.RemovedEmptyObjects),
            ("objectsLostDefinition", "beforeClipObjectCount - outputObjectCount; includes objects fully outside the canvas and objects merged by nearest-neighbour rasterization"),
            ("coordinateSystem", source.CoordinateSystem), ("schemaVersion", source.SchemaVersion), ("sourceRegionId", source.SourceRegionId),
            ("coordinateContract", "source-to-target pixel-centre affine; origin top-left; homogeneous normalized; JLVision row/column corner conversion +0.5"),
            ("matrix", matrix));
        var outputs = new Dictionary<string, VisionValue>(result.Outputs) { ["diagnostics"] = VisionValue.String(diag) };
        var summary = new Dictionary<string, object?>(result.Summary)
        {
            ["determinant"] = det, ["clippedPixels"] = clippedPixels, ["objectsLostAfterClip"] = transformed.RemovedEmptyObjects,
            ["coordinateContract"] = "image-pixel-center-affine-v1", ["matrix"] = matrix,
            ["coordinateSystem"] = source.CoordinateSystem, ["schemaVersion"] = source.SchemaVersion, ["sourceRegionId"] = source.SourceRegionId,
            ["diagnostics"] = diag
        };
        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }
}

internal sealed record RegionObjectProperties(int Index, double Area, VisionPoint2D Center, double Orientation,
    double Perimeter, double Circularity, double Rectangularity, VisionRectangle2D Rectangle, VisionCircle Circle,
    string? SourceRegionId, bool GeometryValid = true, string? InvalidFields = null);

internal static class RegionMeasurements
{
    public static IReadOnlyList<RegionObjectProperties> Read(VisionRegion source, CancellationToken token)
    {
        var result = new List<RegionObjectProperties>();
        using var native = JLVisionRegions.ToNative(source);
        for (var i = 0; i < source.Components.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            using var item = native.SelectObj(i + 1);
            var area = item.AreaCenter(out double row, out double col);
            item.SmallestRectangle1(out int top, out int left, out int bottom, out int right);
            // DetectionList consumers use Circle's centre for flow.forEach.center/x/y.
            // Centre the enclosing circle at the pixel centroid rather than at the
            // smallest-circle centre, which differs for asymmetric regions.
            var radius = Math.Sqrt(source.Components[i].Runs.Max(run =>
                Math.Max(Math.Pow(run.StartColumn - col, 2), Math.Pow(run.EndColumn - col, 2)) + Math.Pow(run.Row - row, 2)));
            using var orientation = item.OrientationRegion(); using var perimeter = item.Contlength();
            using var circularity = item.Circularity(); using var rectangularity = item.Rectangularity();
            var orientationDeg = -orientation.D * 180 / Math.PI;
            // 单个退化对象不能让整个 propertiesJson 变成 NaN（System.Text.Json 会直接抛错）。
            // 保留面积与索引，逐对象标记哪些几何量无效，并把无效值归零。
            var invalid = new List<string>(6);
            if (!double.IsFinite(area) || area < 0) invalid.Add("area");
            if (!double.IsFinite(row) || !double.IsFinite(col)) invalid.Add("center");
            if (!double.IsFinite(orientationDeg)) invalid.Add("orientation");
            if (!double.IsFinite(perimeter.D) || perimeter.D < 0) invalid.Add("perimeter");
            if (!double.IsFinite(circularity.D)) invalid.Add("circularity");
            if (!double.IsFinite(rectangularity.D)) invalid.Add("rectangularity");
            if (!double.IsFinite(radius) || radius < 0) invalid.Add("circle");
            static double FiniteOrZero(double value) => double.IsFinite(value) ? value : 0;
            result.Add(new(i, double.IsFinite(area) && area >= 0 ? area : 0,
                new(FiniteOrZero(col), FiniteOrZero(row)), FiniteOrZero(orientationDeg),
                FiniteOrZero(perimeter.D), FiniteOrZero(circularity.D), FiniteOrZero(rectangularity.D),
                new(left, top, right - left + 1, bottom - top + 1),
                new(FiniteOrZero(col), FiniteOrZero(row), FiniteOrZero(radius)), source.SourceRegionId,
                invalid.Count == 0, invalid.Count == 0 ? null : string.Join(",", invalid)));
        }
        return result;
    }
}

public sealed class RegionPropertiesNode : IVisionNodeExecutor
{
    public string Type => "region.properties";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var selectBy = node.GetString("selectBy", "index").Trim().ToLowerInvariant();
        if (selectBy is not ("index" or "largest")) throw new InvalidOperationException("region.properties selectBy must be index or largest.");
        var index = node.GetInt("index", 0);
        if (index < 0) throw new InvalidOperationException("region.properties index must be nonnegative.");
        var emptyPolicy = node.GetString("emptyPolicy", "empty").Trim().ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail")) throw new InvalidOperationException("region.properties emptyPolicy must be empty or fail.");
        var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1) throw new InvalidOperationException("region.properties requires a non-empty region canvas.");
        if (region.Components.Count > 100_000) throw new InvalidOperationException("region.properties refuses more than 100000 region objects.");
        var properties = RegionMeasurements.Read(region, cancellationToken);
        var requestedIndex = index;
        if (selectBy == "largest" && properties.Count > 0)
            index = properties.OrderByDescending(p => p.Area).ThenBy(p => p.Center.X).ThenBy(p => p.Center.Y).ThenBy(p => p.Index).First().Index;
        var found = index < properties.Count;
        if (!found && emptyPolicy == "fail")
            throw new InvalidOperationException($"region.properties found no object: requestedIndex={requestedIndex}, selectedIndex={index}, objectCount={properties.Count}, selectBy={selectBy}.");
        RegionObjectProperties? selected = found ? properties[index] : null;
        double aspect = 0, equiv = 0, rectW = 0, rectH = 0;
        if (selected is { } p0)
        {
            rectW = p0.Rectangle.Width; rectH = p0.Rectangle.Height;
            aspect = rectH > 1e-12 ? rectW / rectH : 0;
            equiv = Math.Sqrt(Math.Max(0, p0.Area) / Math.PI) * 2;
        }
        var diag = CoordinateValidation.Diagnostics(Type, ("count", properties.Count), ("requestedIndex", requestedIndex),
            ("selectedIndex", found ? index : -1), ("selectBy", selectBy), ("found", found), ("emptyPolicy", emptyPolicy),
            ("sourceRegionId", region.SourceRegionId), ("coordinateSystem", region.CoordinateSystem),
            ("width", region.Width), ("height", region.Height),
            ("area", selected?.Area ?? 0), ("orientation", selected?.Orientation ?? 0),
            ("aspectRatio", aspect), ("equivalentDiameter", equiv),
            ("invalidGeometryCount", properties.Count(p => !p.GeometryValid)),
            ("geometryValid", selected?.GeometryValid), ("invalidFields", selected?.InvalidFields));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["propertiesJson"] = VisionValue.String(JsonSerializer.Serialize(properties)),
            ["count"] = VisionValue.Integer(properties.Count),
            ["found"] = VisionValue.Boolean(found),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (selected is { } p)
        {
            outputs["area"] = VisionValue.Double(p.Area); outputs["center"] = VisionValue.Point(p.Center);
            outputs["orientation"] = VisionValue.Double(p.Orientation); outputs["perimeter"] = VisionValue.Double(p.Perimeter);
            outputs["circularity"] = VisionValue.Double(p.Circularity); outputs["rectangularity"] = VisionValue.Double(p.Rectangularity);
            outputs["rectangle"] = VisionValue.Rectangle(p.Rectangle);
            outputs["rectWidth"] = VisionValue.Double(rectW); outputs["rectHeight"] = VisionValue.Double(rectH);
            outputs["aspectRatio"] = VisionValue.Double(aspect); outputs["equivalentDiameter"] = VisionValue.Double(equiv);
            outputs["selectedIndex"] = VisionValue.Integer(index);
        }
        var summary = new Dictionary<string, object?> { ["count"] = properties.Count, ["found"] = found, ["requestedIndex"] = requestedIndex, ["selectedIndex"] = found ? index : -1, ["selectBy"] = selectBy, ["emptyPolicy"] = emptyPolicy, ["sourceRegionId"] = region.SourceRegionId, ["properties"] = properties, ["diagnostics"] = diag };
        if (selected is { } s) { summary["area"] = s.Area; summary["orientation"] = s.Orientation; summary["aspectRatio"] = aspect; }
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }
}

public sealed class RegionToDetectionsNode : IVisionNodeExecutor
{
    public string Type => "region.toDetections";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

        var emptyPolicy = (node.GetString("emptyPolicy", "empty") ?? "empty").Trim().ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail"))
            throw new InvalidOperationException(Type + " emptyPolicy must be empty or fail.");

var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1) throw new InvalidOperationException("region.toDetections requires a non-empty region canvas.");
        var maxCount = node.GetInt("maxCount", 0);
        if (maxCount < 0 || maxCount > 100000) throw new InvalidOperationException("region.toDetections maxCount must be 0 (unlimited) or 1..100000.");
        var truncationPolicy = node.GetString("truncationPolicy", "truncate").Trim().ToLowerInvariant();
        if (truncationPolicy is not ("truncate" or "fail")) throw new InvalidOperationException("region.toDetections truncationPolicy must be truncate or fail.");
        var sortBy = node.GetString("sortBy", "area").Trim().ToLowerInvariant();
        if (sortBy is not ("area" or "x" or "y"))
            throw new InvalidOperationException("region.toDetections sortBy must be area, x, or y.");
        var properties = RegionMeasurements.Read(region, cancellationToken);
        var ordered = sortBy switch
        {
            "x" => properties.OrderBy(p => p.Center.X).ThenBy(p => p.Center.Y).ThenBy(p => p.Index),
            "y" => properties.OrderBy(p => p.Center.Y).ThenBy(p => p.Center.X).ThenBy(p => p.Index),
            _ => properties.OrderByDescending(p => p.Area).ThenBy(p => p.Center.X).ThenBy(p => p.Center.Y).ThenBy(p => p.Index)
        };
        var truncated = maxCount > 0 && properties.Count > maxCount;
        if (truncated && truncationPolicy == "fail")
            throw new InvalidOperationException($"region.toDetections sourceCount={properties.Count} exceeds maxCount={maxCount}; truncationPolicy=fail.");
        var selected = (maxCount > 0 ? ordered.Take(maxCount) : ordered).ToArray();
        var detections = selected.Select(p => new VisionDetection(p.Index, p.Center.X, p.Center.Y, p.Rectangle.Width, p.Rectangle.Height,
            p.Area, p.Perimeter, p.Circularity, p.Circle, p.Rectangle,
            CoordinateFrame: region.CoordinateSystem, SourceIndex: p.Index)).ToArray();
        if (detections.Length == 0 && emptyPolicy == "fail")
            throw new InvalidOperationException("region.toDetections produced no detections and emptyPolicy=fail.");
        var diag = CoordinateValidation.Diagnostics(Type, ("count", detections.Length), ("sourceCount", properties.Count),
            ("truncated", truncated), ("truncationPolicy", truncationPolicy),
            ("found", detections.Length > 0), ("maxCount", maxCount), ("sortBy", sortBy), ("emptyPolicy", emptyPolicy), ("width", region.Width), ("height", region.Height),
            ("anchor", "X/Y are the pixel centroid; BoundingBox is the axis-aligned top-left/size rectangle"),
            ("sourceIndexRule", "Detection.SourceIndex keeps the pre-sort region object index so truncation remains traceable"),
            ("coordinateSystem", region.CoordinateSystem));
        // 截断必须可见：maxCount 会静默丢弃多余连通域，调用方需要 truncated 才能把"只有 3 个"和"被裁到 3 个"区分开。
        var emittedArea = 0d;
        foreach (var detection in detections) emittedArea += detection.Area;
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections),
            ["count"] = VisionValue.Integer(detections.Length),
            ["sourceCount"] = VisionValue.Integer(properties.Count),
            ["found"] = VisionValue.Boolean(detections.Length > 0),
            ["emitted"] = VisionValue.Integer(detections.Length),
            ["truncated"] = VisionValue.Boolean(truncated),
            ["totalArea"] = VisionValue.Double(emittedArea),
            ["diagnostics"] = VisionValue.String(diag)
        },
            new Dictionary<string, object?> { ["count"] = detections.Length, ["found"] = detections.Length > 0, ["sourceCount"] = properties.Count, ["truncated"] = truncated, ["truncationPolicy"] = truncationPolicy, ["totalArea"] = emittedArea, ["diagnostics"] = diag }));
    }
}

public sealed class LineSpacingNode : IVisionNodeExecutor
{
    public string Type => "measure.lineSpacing";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var a = context.Require<VisionLine2D>("a"); var b = context.Require<VisionLine2D>("b");
        CoordinateValidation.RequireLine(a, "a"); CoordinateValidation.RequireLine(b, "b");
        var count = node.GetInt("sampleCount", 11); var direction = node.GetString("direction", "normal"); var angle = node.GetDouble("angleDeg", 90);
        if (!double.IsFinite(angle) || count is < 2 or > 1000)
            throw new InvalidOperationException("Line spacing angleDeg must be finite; sampleCount must be 2..1000.");
        if (direction is not ("normal" or "angle")) throw new InvalidOperationException("Spacing direction must be normal or angle.");
        var nominal = node.GetDouble("nominalDistance", 0);
        var tolerance = node.GetDouble("tolerance", 0);
        var minCoverageRatio = node.GetDouble("minCoverageRatio", 0);
        var minValidSamples = node.GetInt("minValidSamples", 0);
        var toleranceMode = node.GetString("toleranceMode", "mean").Trim().ToLowerInvariant();
        if (!double.IsFinite(nominal) || nominal < 0) throw new InvalidOperationException("nominalDistance must be finite and non-negative (0 disables the gate).");
        if (!double.IsFinite(tolerance) || tolerance < 0) throw new InvalidOperationException("tolerance must be finite and non-negative.");
        if (nominal > 0 && tolerance <= 0) throw new InvalidOperationException("tolerance must be > 0 when nominalDistance is set.");
        if (!double.IsFinite(minCoverageRatio) || minCoverageRatio is < 0 or > 1) throw new InvalidOperationException("minCoverageRatio must be within 0..1.");
        if (minValidSamples < 0 || minValidSamples > count) throw new InvalidOperationException("minValidSamples must be within 0..sampleCount.");
        if (toleranceMode is not ("mean" or "allsamples")) throw new InvalidOperationException("toleranceMode must be mean or allSamples.");
        var dx = direction == "normal" ? -(a.End.Y - a.Start.Y) / a.Length : Math.Cos(angle * Math.PI / 180);
        var dy = direction == "normal" ? (a.End.X - a.Start.X) / a.Length : Math.Sin(angle * Math.PI / 180);
        var bx = b.End.X - b.Start.X; var by = b.End.Y - b.Start.Y;
        var determinant = dx * by - dy * bx;
        if (Math.Abs(determinant) < b.Length * 1e-10) throw new InvalidOperationException("Sampling direction is parallel to line B.");
        var samples = new List<SpacingSample>(count); var distances = new List<double>();
        var signedDistances = new List<double>(); var uValues = new List<double>(); var overlays = new List<VisionOverlay>
        {
            new("line-a", VisionOverlayType.Line, X: a.Start.X, Y: a.Start.Y, X2: a.End.X, Y2: a.End.Y, Stroke: "#1677ff", StrokeWidth: 2),
            new("line-b", VisionOverlayType.Line, X: b.Start.X, Y: b.Start.Y, X2: b.End.X, Y2: b.End.Y, Stroke: "#52c41a", StrokeWidth: 2)
        };
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var f = (double)i / (count - 1); var p = new VisionPoint2D(a.Start.X + f * (a.End.X - a.Start.X), a.Start.Y + f * (a.End.Y - a.Start.Y));
            var qx = b.Start.X - p.X; var qy = b.Start.Y - p.Y;
            var distance = (qx * by - qy * bx) / determinant; var u = (qx * dy - qy * dx) / determinant;
            if (!double.IsFinite(distance) || !double.IsFinite(u))
            {
                samples.Add(new(i, p, null, null, null, null, false, "non-finite"));
                continue;
            }
            var end = new VisionPoint2D(p.X + distance * dx, p.Y + distance * dy);
            if (!double.IsFinite(end.X) || !double.IsFinite(end.Y))
            {
                samples.Add(new(i, p, null, u, distance, Math.Abs(distance), false, "overflow"));
                continue;
            }
            if (u < -1e-9 || u > 1 + 1e-9)
            {
                // 射线落在 B 的延长线上：距离可算但没有物理意义，只作为覆盖率证据保留。
                samples.Add(new(i, p, end, u, distance, Math.Abs(distance), false, "outside-b-segment"));
                // 叠加层用灰色区分无效射线，现场一眼能看出采样空洞来自哪一段。
                if (overlays.Count < 402)
                    overlays.Add(new VisionOverlay($"spacing-skip-{i}", VisionOverlayType.Line,
                        X: p.X, Y: p.Y, X2: end.X, Y2: end.Y, Stroke: "#bfbfbf", StrokeWidth: 1, Label: "skipped"));
                continue;
            }
            distances.Add(Math.Abs(distance));
            signedDistances.Add(distance);
            uValues.Add(u);
            samples.Add(new(i, p, end, u, distance, Math.Abs(distance), true, null));
            if (overlays.Count < 202) overlays.Add(new VisionOverlay($"spacing-{i}", VisionOverlayType.Line, X: p.X, Y: p.Y, X2: end.X, Y2: end.Y, Stroke: "#faad14", StrokeWidth: 1));
        }
        var validCount = distances.Count;
        var coverageRatio = (double)validCount / count;
        // 端点聚集会欺骗计数覆盖率：有效样本在 B 上的 u 跨度必须覆盖足够比例。
        var sortedU = uValues.OrderBy(value => value).ToArray();
        var minU = sortedU.Length > 0 ? sortedU[0] : 0;
        var maxU = sortedU.Length > 0 ? sortedU[^1] : 0;
        var spanCoverageRatio = sortedU.Length > 1 ? Math.Clamp(maxU - minU, 0, 1) : 0;
        var maxGapU = 0d;
        for (var index = 1; index < sortedU.Length; index++) maxGapU = Math.Max(maxGapU, sortedU[index] - sortedU[index - 1]);
        var overlapSpanPx = spanCoverageRatio * b.Length;
        var maxGapPx = maxGapU * b.Length;
        // 有符号距离对 u 的斜率：可看出交叉/翻转趋势。
        var signedSlope = 0d;
        if (sortedU.Length > 1)
        {
            var meanU = sortedU.Average();
            var meanSigned = signedDistances.Average();
            var sumUU = 0d; var sumUS = 0d;
            for (var index = 0; index < sortedU.Length; index++)
            {
                var du = sortedU[index] - meanU;
                sumUU += du * du;
                sumUS += du * (signedDistances[index] - meanSigned);
            }
            signedSlope = sumUU > 1e-12 ? sumUS / sumUU : 0;
        }
        var signFlipCount = 0;
        for (var index = 1; index < signedDistances.Count; index++)
            if (Math.Sign(signedDistances[index]) != Math.Sign(signedDistances[index - 1])) signFlipCount++;
        var coveragePassed = minCoverageRatio <= 0
            || coverageRatio >= minCoverageRatio - 1e-12 && spanCoverageRatio >= minCoverageRatio - 1e-12;
        var enoughSamples = validCount >= Math.Max(1, minValidSamples);
        var found = validCount > 0 && coveragePassed && enoughSamples;
        double mean = 0, min = 0, max = 0, stdDev = 0, deviation = 0, maxAbsDeviation = 0;
        if (validCount > 0)
        {
            mean = distances.Average(); min = distances.Min(); max = distances.Max();
            stdDev = Math.Sqrt(distances.Average(v => Math.Pow(v - mean, 2)));
            deviation = nominal > 0 ? mean - nominal : 0;
            maxAbsDeviation = nominal > 0 ? distances.Max(v => Math.Abs(v - nominal)) : distances.Max(v => Math.Abs(v - mean));
        }
        var gateEnabled = nominal > 0;
        var withinTolerance = found && gateEnabled && (toleranceMode == "allsamples" ? maxAbsDeviation <= tolerance + 1e-9 : Math.Abs(deviation) <= tolerance + 1e-9);
        var evaluationState = !gateEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";
        var reason = !found
            ? validCount == 0 ? "no-intersection" : !coveragePassed ? "insufficient-coverage" : "insufficient-valid-samples"
            : !gateEnabled ? "not-evaluated"
            : withinTolerance ? "ok"
            : toleranceMode == "allsamples" ? "sample-out-of-tolerance" : "tolerance-exceeded";
        var diag = CoordinateValidation.Diagnostics(Type,
            ("found", found), ("reason", reason), ("sampleCount", validCount), ("requestedSamples", count),
            ("validSampleCount", validCount), ("skippedCount", count - validCount), ("coverageRatio", coverageRatio),
            ("spanCoverageRatio", spanCoverageRatio), ("overlapSpanPx", overlapSpanPx), ("maxGapPx", maxGapPx),
            ("signedSlope", signedSlope), ("signFlipCount", signFlipCount),
            ("minCoverageRatio", minCoverageRatio), ("minValidSamples", minValidSamples), ("coveragePassed", coveragePassed),
            ("direction", direction), ("angleDeg", angle), ("distance", mean), ("min", min), ("max", max), ("stdDev", stdDev),
            ("nominalDistance", nominal), ("tolerance", tolerance), ("toleranceMode", toleranceMode),
            ("deviation", deviation), ("maxAbsDeviation", maxAbsDeviation), ("withinTolerance", withinTolerance),
            ("evaluationState", evaluationState));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(found),
            ["reason"] = VisionValue.String(reason),
            ["sampleCount"] = VisionValue.Integer(validCount),
            ["requestedSampleCount"] = VisionValue.Integer(count),
            ["validSampleCount"] = VisionValue.Integer(validCount),
            ["skippedCount"] = VisionValue.Integer(count - validCount),
            ["coverageRatio"] = VisionValue.Double(coverageRatio),
            ["spanCoverageRatio"] = VisionValue.Double(spanCoverageRatio),
            ["overlapSpanPx"] = VisionValue.Double(overlapSpanPx),
            ["maxGapPx"] = VisionValue.Double(maxGapPx),
            ["signedSlope"] = VisionValue.Double(signedSlope),
            ["signFlipCount"] = VisionValue.Integer(signFlipCount),
            ["signedDistancesJson"] = VisionValue.String(JsonSerializer.Serialize(signedDistances)),
            ["coveragePassed"] = VisionValue.Boolean(coveragePassed),
            ["toleranceMode"] = VisionValue.String(toleranceMode),
            ["samplesJson"] = VisionValue.String(JsonSerializer.Serialize(samples)),
            ["withinTolerance"] = VisionValue.Boolean(withinTolerance),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (validCount > 0)
        {
            outputs["distance"] = VisionValue.Double(mean); outputs["min"] = VisionValue.Double(min);
            outputs["max"] = VisionValue.Double(max); outputs["stdDev"] = VisionValue.Double(stdDev);
            outputs["deviation"] = VisionValue.Double(deviation);
            outputs["maxAbsDeviation"] = VisionValue.Double(maxAbsDeviation);
        }
        var summary = new Dictionary<string, object?>
        {
            ["found"] = found, ["reason"] = reason, ["sampleCount"] = validCount, ["requestedSampleCount"] = count,
            ["validSampleCount"] = validCount, ["coverageRatio"] = coverageRatio, ["coveragePassed"] = coveragePassed,
            ["spanCoverageRatio"] = spanCoverageRatio, ["overlapSpanPx"] = overlapSpanPx, ["maxGapPx"] = maxGapPx,
            ["signedSlope"] = signedSlope, ["signFlipCount"] = signFlipCount,
            ["minCoverageRatio"] = minCoverageRatio, ["minValidSamples"] = minValidSamples,
            ["unit"] = "px", ["direction"] = direction, ["toleranceMode"] = toleranceMode,
            ["withinTolerance"] = withinTolerance, ["evaluationState"] = evaluationState, ["diagnostics"] = diag
        };
        if (validCount > 0)
        {
            summary["distance"] = mean; summary["min"] = min; summary["max"] = max; summary["stdDev"] = stdDev;
            summary["nominalDistance"] = nominal; summary["tolerance"] = tolerance; summary["deviation"] = deviation;
            summary["maxAbsDeviation"] = maxAbsDeviation;
        }
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
    }

    private sealed record SpacingSample(int Index, VisionPoint2D Start, VisionPoint2D? End, double? UOnB,
        double? SignedDistance, double? Distance, bool Valid, string? SkipReason);
    }
