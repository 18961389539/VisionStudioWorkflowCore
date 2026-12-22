using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed partial class ImageRegisterNode : IVisionNodeExecutor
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
}
