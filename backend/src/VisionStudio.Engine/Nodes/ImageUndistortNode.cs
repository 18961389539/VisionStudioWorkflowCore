using System.Collections.Concurrent;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Lens distortion correction with explicit calibration-to-source intrinsics mapping, a valid region
/// mask that follows the actual interpolation support, valid-only intensity statistics, corrected
/// output intrinsics and model-based point-set mapping.
/// </summary>
public sealed class ImageUndistortNode : IVisionNodeExecutor
{
    private sealed record CachedCalibrationKeyData(double[][] OutputCameraMatrix);
    private static readonly ConcurrentDictionary<string, CachedCalibrationKeyData> MapCache = new();

    public string Type => "image.undistort";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var intrinsicAssetId = node.GetString("intrinsicsAssetId", "").Trim();
        var intrinsicAssetVersion = node.GetInt("intrinsicsAssetVersion", 0);
        var fisheyeBalance = node.GetDouble("fisheyeBalance", 0);
        if (intrinsicAssetVersion < 0 || (intrinsicAssetId.Length > 0) != (intrinsicAssetVersion > 0))
            throw new InvalidOperationException("intrinsicsAssetId and a positive intrinsicsAssetVersion must be provided together, or both left unset.");
        if (!double.IsFinite(fisheyeBalance) || fisheyeBalance is < 0 or > 1)
            throw new InvalidOperationException("fisheyeBalance must be finite and between 0 and 1.");
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.SourceMat;
        CameraCalibrationModel model;
        var calibrationJson = context.TryGetValue("calibrationJson", out var connectedCalibration)
            ? connectedCalibration.Require<string>("calibrationJson")
            : node.GetString("calibrationJson", "{}");
        try { model = JsonSerializer.Deserialize<CameraCalibrationModel>(calibrationJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new JsonException("empty payload"); }
        catch (JsonException ex) { throw new InvalidOperationException($"Invalid camera calibration JSON: {ex.Message}", ex); }
        if (model.ImageWidth < 1 || model.ImageHeight < 1 || model.CameraMatrix is not { Length: 3 } || model.CameraMatrix.Any(r => r is not { Length: 3 } || r.Any(x => !double.IsFinite(x))) || model.DistCoeffs is null || model.DistCoeffs.Length is not (4 or 5 or 8 or 12 or 14) || model.DistCoeffs.Any(x => !double.IsFinite(x)) || model.CameraMatrix[0][0] <= 0 || model.CameraMatrix[1][1] <= 0 || Math.Abs(model.CameraMatrix[2][0]) > 1e-12 || Math.Abs(model.CameraMatrix[2][1]) > 1e-12 || Math.Abs(model.CameraMatrix[2][2] - 1) > 1e-9 || !HasValidLensModel(model))
            throw new InvalidOperationException("Calibration JSON must contain a finite 3x3 cameraMatrix, positive focal lengths, and 4/5/8/12/14 finite distCoeffs.");
        if (model.WorkingProfile is not null && CameraWorkingProfileRules.Validate(model.WorkingProfile, model.ImageWidth, model.ImageHeight, CameraWorkingProfileRules.ExpectedLensType(model)) is { } profileError)
            throw new InvalidOperationException($"Calibration JSON working profile is invalid: {profileError}");
        if (fisheyeBalance != 0 && model.LensModel != "opencv_fisheye")
            throw new InvalidOperationException("fisheyeBalance is only available for OpenCV fisheye calibration models.");
        IReadOnlyList<VisionPoint2D>? inputPoints = null;
        if (context.TryGetValue("points", out var connectedPoints))
        {
            if (connectedPoints.Type != VisionDataType.PointList || connectedPoints.Value is not IReadOnlyList<VisionPoint2D> points)
                throw new InvalidOperationException("image.undistort points input must be a PointList.");
            inputPoints = points;
        }
        var fovMode = node.GetString("fovMode", "keepOriginal").Trim().ToLowerInvariant();
        if (fovMode is not ("keeporiginal" or "cropvalid"))
            throw new InvalidOperationException("image.undistort fovMode must be keepOriginal or cropValid.");
        var executionMode = node.GetString("executionMode", "imageAndPoints").Trim().ToLowerInvariant();
        if (executionMode is not ("imageandpoints" or "pointsonly"))
            throw new InvalidOperationException("image.undistort executionMode must be imageAndPoints or pointsOnly.");
        var useMapCache = node.GetBool("useMapCache", true);

        var mapping = ResolveMapping(node, model, source.Size(), out var sizeMapping);
        var mappedInput = mapping.MapCameraMatrix(model);
        var scaledFx = mappedInput[0][0]; var scaledFy = mappedInput[1][1];
        var scaledCx = mappedInput[0][2]; var scaledCy = mappedInput[1][2];

        var cacheKey = $"{calibrationJson}|{source.Width}x{source.Height}|{sizeMapping}|{mapping.OffsetX}|{mapping.OffsetY}|{mapping.ScaleX}|{mapping.ScaleY}|{fisheyeBalance}";
        var mapCacheHit = useMapCache && MapCache.ContainsKey(cacheKey);

        Mat output;
        Mat validMask;
        double[][] outputCamera;
        if (executionMode == "pointsonly")
        {
            if (inputPoints is null)
                throw new InvalidOperationException("image.undistort executionMode=pointsOnly requires a connected points input.");
            output = source.Clone();
            validMask = new Mat(source.Rows, source.Cols, MatType.CV_8UC1, Scalar.All(255));
            outputCamera = MapCache.TryGetValue(cacheKey, out var cached) ? cached.OutputCameraMatrix : mappedInput;
        }
        else
        {
            UndistortionOutput undistorted;
            try { undistorted = JLVisionCalibration.UndistortWithIntrinsics(source, model, mapping, cancellationToken, fisheyeBalance); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { throw new InvalidOperationException($"{(model.LensModel == "opencv_fisheye" ? "OpenCV fisheye" : "JLVision")} undistortion failed: {ex.Message}", ex); }
            output = undistorted.Image;
            validMask = undistorted.Mask;
            outputCamera = undistorted.OutputCameraMatrix;
            if (useMapCache && MapCache.Count < 32)
                MapCache.TryAdd(cacheKey, new CachedCalibrationKeyData(outputCamera));
        }

        try
        {
            var cropOffsetX = 0;
            var cropOffsetY = 0;
            if (executionMode != "pointsonly" && fovMode == "cropvalid")
            {
                var validBounds = VisionRoiOpenCvExtensions.BoundsOf(validMask);
                if (validBounds.Width > 0 && validBounds.Height > 0 && (validBounds.Width < output.Width || validBounds.Height < output.Height))
                {
                    using var outView = new Mat(output, validBounds);
                    using var maskView = new Mat(validMask, validBounds);
                    var croppedOut = outView.Clone();
                    var croppedMask = maskView.Clone();
                    output.Dispose();
                    validMask.Dispose();
                    output = croppedOut;
                    validMask = croppedMask;
                    cropOffsetX = validBounds.X;
                    cropOffsetY = validBounds.Y;
                    outputCamera =
                    [
                        [outputCamera[0][0], outputCamera[0][1], outputCamera[0][2] - cropOffsetX],
                        [outputCamera[1][0], outputCamera[1][1], outputCamera[1][2] - cropOffsetY],
                        [outputCamera[2][0], outputCamera[2][1], outputCamera[2][2]]
                    ];
                }
            }

            var outFx = outputCamera[0][0]; var outFy = outputCamera[1][1];
            var outCx = outputCamera[0][2]; var outCy = outputCamera[1][2];
            JLVisionOperators.MinMax(output, out double undistMin, out double undistMax);
            var undistMean = JLVisionOperators.Mean(output);
            var totalPixels = (long)output.Width * output.Height;
            var validPixelCount = (long)JLVisionOperators.CountNonZero(validMask);
            var invalidPixelCount = totalPixels - validPixelCount;
            var validRatio = totalPixels == 0 ? 0d : validPixelCount / (double)totalPixels;
            var validStats = JLVisionCalibration.ValidRegionStats(output, validMask);
            var validMean = validStats.Mean;
            var validMin = validStats.Min;
            var validMax = validStats.Max;
            var reprojectionRms = double.IsFinite(model.Rms) ? model.Rms : 0d;
            var outputIntrinsicsJson = JsonSerializer.Serialize(new CameraCalibrationModel(
                output.Width, output.Height, outputCamera, new double[8], reprojectionRms, LensModel: "brown_conrady"));
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(VisionImage.Own(output)),
                ["validMask"] = VisionValue.Image(VisionImage.Own(validMask)),
                ["meanIntensity"] = VisionValue.Double(undistMean),
                ["minIntensity"] = VisionValue.Double(undistMin),
                ["maxIntensity"] = VisionValue.Double(undistMax),
                ["validPixelCount"] = VisionValue.Integer(validPixelCount),
                ["validRatio"] = VisionValue.Double(validRatio),
                ["validMeanIntensity"] = VisionValue.Double(validMean),
                ["validMinIntensity"] = VisionValue.Double(validMin),
                ["validMaxIntensity"] = VisionValue.Double(validMax),
                ["reprojectionRms"] = VisionValue.Double(reprojectionRms),
                ["outputIntrinsics"] = VisionValue.String(outputIntrinsicsJson)
            };
            long mappedPointCount = 0;
            long mappedPointsInvalidCount = 0;
            string? pointComparisonJson = null;
            if (inputPoints is not null)
            {
                IReadOnlyList<VisionPoint2D> mappedPoints;
                try { mappedPoints = JLVisionCalibration.MapPoints(inputPoints, model, mapping, source.Size(), outputCamera, fisheyeBalance); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { throw new InvalidOperationException($"image.undistort.pointMappingFailed: {ex.Message}", ex); }
                mappedPointCount = mappedPoints.Count;
                var comparisons = new List<object>(mappedPoints.Count);
                for (var idx = 0; idx < mappedPoints.Count; idx++)
                {
                    var rawPt = inputPoints[idx];
                    var point = mappedPoints[idx];
                    var col = (int)Math.Floor(point.X); var row = (int)Math.Floor(point.Y);
                    var inValid = double.IsFinite(point.X) && double.IsFinite(point.Y)
                        && col >= 0 && row >= 0 && col < validMask.Cols && row < validMask.Rows
                        && validMask.At<byte>(row, col) != 0;
                    if (!inValid) mappedPointsInvalidCount++;
                    var dx = point.X - rawPt.X;
                    var dy = point.Y - rawPt.Y;
                    comparisons.Add(new
                    {
                        index = idx,
                        rawX = Math.Round(rawPt.X, 4),
                        rawY = Math.Round(rawPt.Y, 4),
                        undistortedX = Math.Round(point.X, 4),
                        undistortedY = Math.Round(point.Y, 4),
                        deltaX = Math.Round(dx, 4),
                        deltaY = Math.Round(dy, 4),
                        shiftPx = Math.Round(Math.Sqrt(dx * dx + dy * dy), 4),
                        inValidRegion = inValid
                    });
                }
                pointComparisonJson = JsonSerializer.Serialize(comparisons);
                outputs["mappedPoints"] = VisionValue.PointList(mappedPoints);
                outputs["pointComparisonJson"] = VisionValue.String(pointComparisonJson);
            }
            var lensModel = model.LensModel ?? model.NativeCameraType ?? "brown_conrady";
            var undistDiag = CoordinateValidation.Diagnostics(Type, ("lensModel", lensModel), ("fisheyeBalance", fisheyeBalance),
                ("modelFamily", lensModel), ("distCoeffCount", model.DistCoeffs.Length),
                ("fovMode", fovMode), ("executionMode", executionMode), ("useMapCache", useMapCache), ("mapCacheHit", mapCacheHit),
                ("cropOffsetX", cropOffsetX), ("cropOffsetY", cropOffsetY), ("reprojectionRms", reprojectionRms),
                ("sizeMapping", sizeMapping), ("mappingOffsetX", mapping.OffsetX), ("mappingOffsetY", mapping.OffsetY),
                ("mappingScaleX", mapping.ScaleX), ("mappingScaleY", mapping.ScaleY),
                ("sourceWidth", source.Width), ("sourceHeight", source.Height), ("calibrationWidth", model.ImageWidth), ("calibrationHeight", model.ImageHeight),
                ("scaledIntrinsics", new { fx = scaledFx, fy = scaledFy, cx = scaledCx, cy = scaledCy }),
                ("scaledIntrinsicsRole", "input-frame intrinsics after size mapping; not the corrected output camera (use outputIntrinsics)"),
                ("outputIntrinsics", new { fx = outFx, fy = outFy, cx = outCx, cy = outCy, imageWidth = output.Width, imageHeight = output.Height }),
                ("intrinsicsAssetId", intrinsicAssetId.Length == 0 ? null : intrinsicAssetId), ("intrinsicsAssetVersion", intrinsicAssetVersion == 0 ? null : intrinsicAssetVersion),
                ("workingMode", model.WorkingProfile?.WorkingMode), ("roiMode", model.WorkingProfile?.RoiMode),
                ("lensType", model.WorkingProfile?.LensType), ("lensSetting", model.WorkingProfile?.LensSetting),
                ("workingProfileRecorded", model.WorkingProfile is not null),
                ("validPixelCount", validPixelCount), ("invalidPixelCount", invalidPixelCount), ("validRatio", validRatio),
                ("validMeanIntensity", validMean), ("validMinIntensity", validMin), ("validMaxIntensity", validMax),
                ("validMaskRule", "255 = every sample used by the resampling kernel lies inside the source image; 0 = out of bounds or blended with border fill"),
                ("mappedPointCount", mappedPointCount), ("mappedPointsInvalidCount", mappedPointsInvalidCount),
                ("mapReuse", "image and validMask share one undistortion map"),
                ("width", output.Width), ("height", output.Height), ("channels", output.Channels()), ("meanIntensity", undistMean), ("minIntensity", undistMin), ("maxIntensity", undistMax));
            outputs["diagnostics"] = VisionValue.String(undistDiag);
            var summary = new Dictionary<string, object?>
            {
                ["lensModel"] = lensModel, ["fisheyeBalance"] = fisheyeBalance,
                ["fovMode"] = fovMode, ["executionMode"] = executionMode,
                ["useMapCache"] = useMapCache, ["mapCacheHit"] = mapCacheHit,
                ["reprojectionRms"] = reprojectionRms,
                ["sizeMapping"] = sizeMapping,
                ["mappingOffsetX"] = mapping.OffsetX, ["mappingOffsetY"] = mapping.OffsetY,
                ["mappingScaleX"] = mapping.ScaleX, ["mappingScaleY"] = mapping.ScaleY,
                ["sourceSize"] = $"{source.Width}x{source.Height}", ["calibrationSize"] = $"{model.ImageWidth}x{model.ImageHeight}",
                ["scaledIntrinsics"] = new { fx = scaledFx, fy = scaledFy, cx = scaledCx, cy = scaledCy },
                ["outputIntrinsics"] = new { fx = outFx, fy = outFy, cx = outCx, cy = outCy, imageWidth = output.Width, imageHeight = output.Height },
                ["validPixelCount"] = validPixelCount, ["invalidPixelCount"] = invalidPixelCount, ["validRatio"] = validRatio,
                ["validMeanIntensity"] = validMean, ["validMinIntensity"] = validMin, ["validMaxIntensity"] = validMax,
                ["intrinsicsAssetId"] = intrinsicAssetId.Length == 0 ? null : intrinsicAssetId, ["intrinsicsAssetVersion"] = intrinsicAssetVersion == 0 ? null : intrinsicAssetVersion,
                ["workingMode"] = model.WorkingProfile?.WorkingMode, ["roiMode"] = model.WorkingProfile?.RoiMode,
                ["lensType"] = model.WorkingProfile?.LensType, ["workingProfileRecorded"] = model.WorkingProfile is not null,
                ["calibrationBackend"] = model.LensModel == "opencv_fisheye" ? "opencv" : "jlvision",
                ["algorithmBackend"] = model.LensModel == "opencv_fisheye" ? "opencv" : "jlvision"
            };
            if (inputPoints is not null)
            {
                summary["mappedPointCount"] = mappedPointCount;
                summary["mappedPointsInvalidCount"] = mappedPointsInvalidCount;
                summary["pointComparisonJson"] = pointComparisonJson;
            }
            var outImg = outputs["image"].Require<VisionImage>("image");
            var maskImg = outputs["validMask"].Require<VisionImage>("validMask");
            var backend = model.LensModel == "opencv_fisheye" ? "opencv" : "jlvision";
            return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(outputs, summary),
                outputImage: outImg, validMaskImage: maskImg, algorithmBackend: backend));
        }
        catch
        {
            output.Dispose();
            validMask.Dispose();
            throw;
        }
    }

    private static CameraIntrinsicsMapping ResolveMapping(NodeDefinition node, CameraCalibrationModel model, Size source, out string sizeMapping)
    {
        var raw = node.GetString("sizeMapping", "scale").Trim();
        var normalized = raw.ToLowerInvariant();
        if (normalized is not ("strict" or "scale" or "crop" or "cameraroi"))
            throw new InvalidOperationException($"image.undistort.invalidSizeMapping: sizeMapping must be strict, scale, crop, or cameraRoi, got '{raw}'.");
        sizeMapping = normalized == "cameraroi" ? "cameraRoi" : normalized;
        if (normalized == "strict")
        {
            if (source.Width != model.ImageWidth || source.Height != model.ImageHeight)
                throw new InvalidOperationException(
                    $"image.undistort.sizeMismatch: source image {source.Width}x{source.Height} differs from calibration image {model.ImageWidth}x{model.ImageHeight}; use sizeMapping=scale only for a full-frame resize, or sizeMapping=crop/cameraRoi with explicit roiOffsetX/roiOffsetY and roiScaleX/roiScaleY.");
            return new CameraIntrinsicsMapping(0, 0, 1, 1);
        }
        if (normalized == "scale")
            return new CameraIntrinsicsMapping(0, 0, source.Width / (double)model.ImageWidth, source.Height / (double)model.ImageHeight);
        var offsetX = node.GetDouble("roiOffsetX", 0);
        var offsetY = node.GetDouble("roiOffsetY", 0);
        var scaleX = node.GetDouble("roiScaleX", 1);
        var scaleY = node.GetDouble("roiScaleY", 1);
        if (!double.IsFinite(offsetX) || !double.IsFinite(offsetY) || !double.IsFinite(scaleX) || !double.IsFinite(scaleY))
            throw new InvalidOperationException("image.undistort.invalidMapping: roiOffsetX, roiOffsetY, roiScaleX and roiScaleY must be finite numbers.");
        if (offsetX < 0 || offsetY < 0 || offsetX >= model.ImageWidth || offsetY >= model.ImageHeight)
            throw new InvalidOperationException($"image.undistort.invalidMapping: roiOffsetX/roiOffsetY ({offsetX:0.###}, {offsetY:0.###}) must lie inside the calibration image {model.ImageWidth}x{model.ImageHeight}.");
        if (scaleX <= 0 || scaleY <= 0 || scaleX > 1000 || scaleY > 1000)
            throw new InvalidOperationException("image.undistort.invalidMapping: roiScaleX and roiScaleY are source pixels per calibration pixel and must be greater than 0 and at most 1000.");
        var mappedRight = offsetX + source.Width / scaleX;
        var mappedBottom = offsetY + source.Height / scaleY;
        if (mappedRight > model.ImageWidth + 0.5 || mappedBottom > model.ImageHeight + 0.5)
            throw new InvalidOperationException(
                $"image.undistort.mappingOutOfBounds: source {source.Width}x{source.Height} at offset ({offsetX:0.###}, {offsetY:0.###}) with scale ({scaleX:0.###}, {scaleY:0.###}) reaches calibration extent {mappedRight:0.###}x{mappedBottom:0.###}, beyond the calibration image {model.ImageWidth}x{model.ImageHeight}.");
        return new CameraIntrinsicsMapping(offsetX, offsetY, scaleX, scaleY);
    }

    private static bool HasValidLensModel(CameraCalibrationModel model)
    {
        if (model.NativeCameraType is not null && (model.NativeCameraType is not ("area_scan_polynomial" or "area_scan_telecentric_polynomial") || model.NativeCameraParameters is not { Length: 12 })) return false;
        if (model.NativeCameraType is null && model.NativeCameraParameters is not null) return false;
        return model.LensModel switch
        {
            "opencv_fisheye" => model.DistCoeffs.Length == 4 && model.NativeCameraType is null && model.NativeCameraParameters is null,
            "area_scan_polynomial" => model.NativeCameraType == "area_scan_polynomial" && model.NativeCameraParameters is { Length: 12 },
            "area_scan_telecentric_polynomial" => model.NativeCameraType == "area_scan_telecentric_polynomial" && model.NativeCameraParameters is { Length: 12 },
            "brown_conrady" => model.NativeCameraType is null,
            null => true,
            _ => false
        };
    }
}
