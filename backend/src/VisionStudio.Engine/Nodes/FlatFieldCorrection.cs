using System.Globalization;
using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal static class FlatFieldCorrection
{
    internal static ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, token);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken token)
    {
        var source = context.Require<VisionImage>("image");
        if (source.Mat.Empty()) throw new InvalidOperationException("Flat-field correction requires a non-empty image.");
        PreprocessContract.ValidateImageGeometry(node.Type, source.Mat);
        var pixelBudget = PreprocessContract.ResolvePixelBudget(node, node.Type);
        PreprocessContract.CheckPixelBudget(node.Type, source.Width, source.Height, pixelBudget);

        var mode = ResultFileWriter.Choice(node, "referenceMode", "gainOffset", "gainOffset", "gain", "offset");
        var darkPolicy = ResultFileWriter.Choice(node, "darkPolicy", "skip", "skip", "fail");
        var outputType = ResultFileWriter.Choice(node, "outputType", "byte", "byte", "real");
        var exposurePolicy = ResultFileWriter.Choice(node, "exposureMismatchPolicy", "report", "report", "scale", "fail");
        var low = Number(node, "clipLow", 0, 0, 20); var high = Number(node, "clipHigh", 0, 0, 20);
        var target = Number(node, "targetMean", 0, 0, 65535);
        var minimum = Number(node, "minGain", 1, 0.000001, 65535);
        var maximum = Number(node, "maxGain", 0, 0, 1e6);
        var maxStd = Number(node, "maxCorrectedStd", 0, 0, 65535);
        var maxSaturatedRatio = Number(node, "maxSaturatedRatio", 0, 0, 1);
        var sensorWhiteLevelParam = Number(node, "sensorWhiteLevel", 0, 0, 1e9);
        var positive = node.GetBool("requirePositiveGain", true);
        var maxClipPixels = node.GetInt("maxClipPixels", 16_000_000);
        if (maxClipPixels is < 10000 or > 500_000_000)
            throw new InvalidOperationException("maxClipPixels must be within 10000..500000000.");

        var calExposure = Number(node, "calibrationExposureUs", 0, 0, 100_000_000);
        var curExposure = Number(node, "currentExposureUs", 0, 0, 100_000_000);
        var calTemp = Number(node, "calibrationTemperatureC", 25, -50, 150);
        var curTemp = Number(node, "currentTemperatureC", 25, -50, 150);
        var maxTempDelta = Number(node, "maxTempDeltaC", 10, 0.1, 100);

        VisionImage? dark = null, bright = null;
        VisionImage? ownedDark = null, ownedBright = null;
        try
        {
            if (mode != "gain")
            {
                if (context.TryGetValue("dark", out var darkValue))
                {
                    dark = darkValue.Require<VisionImage>("dark");
                }
                else
                {
                    var fixedDarkPath = node.GetString("fixedDarkPath", "").Trim();
                    if (fixedDarkPath.Length > 0)
                    {
                        ownedDark = LoadReferenceImage(fixedDarkPath, "dark");
                        dark = ownedDark;
                    }
                    else if (darkPolicy == "fail")
                    {
                        throw new InvalidOperationException("This correction mode requires a dark reference or darkPolicy=skip.");
                    }
                }
            }

            if (mode != "offset")
            {
                if (context.TryGetValue("bright", out var brightValue))
                {
                    bright = brightValue.Require<VisionImage>("bright");
                }
                else
                {
                    var fixedBrightPath = node.GetString("fixedBrightPath", "").Trim();
                    if (fixedBrightPath.Length > 0)
                    {
                        ownedBright = LoadReferenceImage(fixedBrightPath, "bright");
                        bright = ownedBright;
                    }
                    else
                    {
                        throw new InvalidOperationException("Gain correction requires a bright reference.");
                    }
                }
            }

            foreach (var reference in new[] { dark, bright })
                if (reference is not null) { DefectNodeHelpers.SameSize(source, reference); DefectNodeHelpers.SameGrayDepth(source, reference); }

            // Metadata fallback for exposure, temperature, version, and calibration time
            if (calExposure <= 0 && bright is not null && TryReadMetaDouble(bright, "exposureUs", out var bExp)) calExposure = bExp;
            if (curExposure <= 0 && TryReadMetaDouble(source, "exposureUs", out var sExp)) curExposure = sExp;
            if (bright is not null && TryReadMetaDouble(bright, "temperatureC", out var bTemp) && node.Parameters?.ContainsKey("calibrationTemperatureC") != true) calTemp = bTemp;
            if (TryReadMetaDouble(source, "temperatureC", out var sTemp) && node.Parameters?.ContainsKey("currentTemperatureC") != true) curTemp = sTemp;

            var flatFieldVersion = node.GetString("flatFieldVersion", "").Trim();
            if (flatFieldVersion.Length == 0 && bright is not null)
            {
                if (bright.Metadata.TryGetValue("flatFieldVersion", out var v1) && !string.IsNullOrWhiteSpace(v1)) flatFieldVersion = v1;
                else if (bright.Metadata.TryGetValue("version", out var v2) && !string.IsNullOrWhiteSpace(v2)) flatFieldVersion = v2;
                else flatFieldVersion = "unversioned";
            }
            var calibrationTimeUtc = node.GetString("calibrationTimeUtc", "").Trim();
            if (calibrationTimeUtc.Length == 0 && bright is not null && bright.Metadata.TryGetValue("calibrationTimeUtc", out var t1) && !string.IsNullOrWhiteSpace(t1))
                calibrationTimeUtc = t1;

            // 版本管理：期望版本不匹配时拒绝运行，防止校正图失效后继续跑。
            var expectedVersion = node.GetString("expectedFlatFieldVersion", "").Trim();
            var requireValidCorrection = node.GetBool("requireValidCorrection", false);
            if (requireValidCorrection && expectedVersion.Length > 0
                && !string.Equals(flatFieldVersion, expectedVersion, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"image.flatFieldCorrect stale flat-field version: expected={expectedVersion}, actual={flatFieldVersion}; refresh the reference or relax requireValidCorrection.");

            // 位深检查：参考图与源图位深不一致时报错或告警。
            var sourceBitDepth = BitDepth(source.Mat);
            var darkBitDepth = dark is null ? (int?)null : BitDepth(dark.Mat);
            var brightBitDepth = bright is null ? (int?)null : BitDepth(bright.Mat);
            var bitDepthMismatch = (darkBitDepth is { } db && db != sourceBitDepth)
                || (brightBitDepth is { } bb && bb != sourceBitDepth);

            // 相机参数关联
            var cameraId = node.GetString("cameraId", "") ?? "";
            var cameraModel = node.GetString("cameraModel", "") ?? "";
            var lensModel = node.GetString("lensModel", "") ?? "";
            if (cameraId.Length == 0 && TryReadMetaString(source, "cameraId", out var metaCam)) cameraId = metaCam;

            var warnings = new List<string>();
            if (bitDepthMismatch)
                warnings.Add($"bit-depth-mismatch:source={sourceBitDepth},dark={darkBitDepth?.ToString() ?? "n/a"},bright={brightBitDepth?.ToString() ?? "n/a"}");
            var exposureRatio = 1.0;
            if (calExposure > 0 && curExposure > 0)
            {
                exposureRatio = curExposure / calExposure;
                if (Math.Abs(exposureRatio - 1.0) > 0.05)
                {
                    if (exposurePolicy == "fail")
                        throw new InvalidOperationException(
                            $"image.flatFieldCorrect exposure mismatch: current={curExposure:0.##}us vs calibration={calExposure:0.##}us (ratio={exposureRatio:0.###}).");
                    warnings.Add($"exposure-mismatch:{exposureRatio:0.###}");
                }
            }
            var tempDelta = curTemp - calTemp;
            if (Math.Abs(tempDelta) > maxTempDelta)
                warnings.Add($"temperature-drift:{tempDelta:+0.##;-0.##;0}C");

            using var image = Prepare(source, low, high, token, maxClipPixels);
            using var darkImage = dark is null ? image.ScaleImage(0d, 0d) : Prepare(dark, low, high, token, maxClipPixels);
            using var brightImage = bright is null ? image.ScaleImage(0d, 1d) : Prepare(bright, low, high, token, maxClipPixels);
            using var gain = mode == "offset" ? image.ScaleImage(0d, 1d) : brightImage.SubImage(darkImage, 1d, 0d);
            using var domain = gain.GetDomain();
            var gainStats = DefectNodeHelpers.Statistics(gain, domain);
            var invalidGainCount = 0;
            var invalidGainX = -1;
            var invalidGainY = -1;
            var invalidGainReason = string.Empty;
            var validMaskMat = new Mat(source.Height, source.Width, MatType.CV_8UC1, Scalar.All(255));
            try
            {
                if (mode != "offset")
                {
                    if (maximum > 0 && maximum <= minimum) throw new InvalidOperationException("maxGain must be 0 or greater than minGain.");
                    using var gainMat = JLVisionImages.ToMat(gain); gainMat.GetArray(out float[] pixels);
                    for (var index = 0; index < pixels.Length; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        var value = pixels[index];
                        var reason = !float.IsFinite(value) ? "non-finite"
                            : positive ? value <= minimum ? "non-positive-or-below-minGain" : string.Empty
                            : Math.Abs(value) <= minimum ? "below-minimum-magnitude" : string.Empty;
                        if (reason.Length == 0 && maximum > 0 && Math.Abs(value) > maximum) reason = "above-maxGain";
                        if (reason.Length == 0) continue;
                        invalidGainCount++;
                        var px = index % source.Width;
                        var py = index / source.Width;
                        validMaskMat.Set(py, px, (byte)0);
                        if (invalidGainX < 0)
                        {
                            invalidGainX = px;
                            invalidGainY = py;
                            invalidGainReason = reason;
                        }
                    }
                    if (invalidGainCount > 0)
                        throw new InvalidOperationException($"Flat-field gain protection rejected {invalidGainCount} pixels; first=({invalidGainX},{invalidGainY}) reason={invalidGainReason}.");
                }

                var autoTarget = target == 0;
                if (autoTarget) target = mode == "offset" ? DefectNodeHelpers.Statistics(darkImage, domain).Mean : gainStats.Mean;
                var effectiveTarget = exposurePolicy == "scale" && exposureRatio > 0 ? target / exposureRatio : target;

                using var signal = image.SubImage(darkImage, 1d, 0d);
                using var corrected = mode == "offset" ? signal.ScaleImage(1, effectiveTarget) : signal.DivImage(gain, effectiveTarget, 0);
                long saturatedPixels = 0;
                double maxClipAmount = 0;
                var pixelCount = (long)source.Width * source.Height;
                var sensorWhiteLevel = ResolveSensorWhiteLevel(node, source, sourceBitDepth, sensorWhiteLevelParam);
                var effectiveBitDepth = BitDepthFromWhiteLevel(sensorWhiteLevel);
                var saturatedMaskBytes = new byte[(int)Math.Min(int.MaxValue, pixelCount)];
                long sourceSaturated = 0;
                long referenceSaturated = 0;
                using (var sourceGray = DefectNodeHelpers.Gray(source, true))
                using (var sourceGrayMat = JLVisionImages.ToMat(sourceGray))
                {
                    sourceGrayMat.GetArray(out float[] sourceRaw);
                    for (var i = 0; i < sourceRaw.Length && i < saturatedMaskBytes.Length; i++)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        if (sourceRaw[i] >= sensorWhiteLevel) { sourceSaturated++; saturatedMaskBytes[i] = 255; }
                    }
                }
                if (bright is not null)
                {
                    using var brightGray = DefectNodeHelpers.Gray(bright, true);
                    using var brightGrayMat = JLVisionImages.ToMat(brightGray);
                    brightGrayMat.GetArray(out float[] brightRaw);
                    for (var i = 0; i < brightRaw.Length && i < saturatedMaskBytes.Length; i++)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        if (brightRaw[i] >= sensorWhiteLevel) { referenceSaturated++; saturatedMaskBytes[i] = 255; }
                    }
                }
                var sourceSaturatedRatio = pixelCount == 0 ? 0 : (double)sourceSaturated / pixelCount;
                var referenceSaturatedRatio = pixelCount == 0 ? 0 : (double)referenceSaturated / pixelCount;
                if (outputType == "byte")
                {
                    using var correctedMat = JLVisionImages.ToMat(corrected);
                    correctedMat.GetArray(out float[] correctedPixels);
                    var channels = Math.Max(1, correctedMat.Channels());
                    for (var index = 0; index < correctedPixels.Length; index += channels)
                    {
                        token.ThrowIfCancellationRequested();
                        var clipped = false;
                        for (var channel = 0; channel < channels && index + channel < correctedPixels.Length; channel++)
                        {
                            var value = correctedPixels[index + channel];
                            var clip = Math.Max(0d, Math.Max(-value, value - 255d));
                            if (clip <= 0) continue;
                            clipped = true;
                            maxClipAmount = Math.Max(maxClipAmount, clip);
                        }
                        if (clipped) { saturatedPixels++; saturatedMaskBytes[index / channels] = 255; }
                    }
                }
                var saturatedRatio = pixelCount == 0 ? 0 : (double)saturatedPixels / pixelCount;
                var outputClippedRatio = outputType == "byte" ? saturatedRatio : 0d;
                // 过曝区域警告：超过 0.5% 或超过 maxSaturatedRatio 时写入 warnings。
                var overexposureWarning = saturatedRatio > 0.005 || (maxSaturatedRatio > 0 && saturatedRatio > maxSaturatedRatio)
                    ? $"overexposure:saturatedRatio={saturatedRatio:P3},maxClip={maxClipAmount:0.####}"
                    : null;
                if (overexposureWarning is not null) warnings.Add(overexposureWarning);
                if (outputType == "byte" && maxSaturatedRatio > 0 && saturatedRatio > maxSaturatedRatio)
                    throw new InvalidOperationException(
                        $"Flat-field byte output saturates {saturatedPixels} pixels (ratio {saturatedRatio:P2}, max clip {maxClipAmount:0.####}), above maxSaturatedRatio={maxSaturatedRatio}.");
                using var output = corrected.ConvertImageType(outputType);
                var stats = DefectNodeHelpers.Statistics(output, domain);
                if (maxStd > 0 && stats.Deviation > maxStd) throw new InvalidOperationException("Corrected output exceeds maxCorrectedStd.");
                token.ThrowIfCancellationRequested();

                var validPixelCount = VisionStudio.Algorithms.OpenCvNodeAlgorithms.CountNonZero(validMaskMat);
                var validRatio = pixelCount == 0 ? 0d : (double)validPixelCount / pixelCount;
                var correctionResidual = stats.Deviation;
                var saturationTolerance = maxSaturatedRatio > 0 ? maxSaturatedRatio : 0.005;
                var correctionValid = validRatio > 0 && !bitDepthMismatch
                    && sourceSaturatedRatio <= saturationTolerance
                    && referenceSaturatedRatio <= saturationTolerance
                    && outputClippedRatio <= saturationTolerance;

                var calibrationRecordJson = JsonSerializer.Serialize(new
                {
                    referenceMode = mode,
                    darkSource = context.TryGetValue("dark", out _) ? "port" : (ownedDark is not null ? "fixedPath" : "none"),
                    brightSource = context.TryGetValue("bright", out _) ? "port" : (ownedBright is not null ? "fixedPath" : "none"),
                    flatFieldVersion,
                    expectedFlatFieldVersion = expectedVersion,
                    requireValidCorrection,
                    calibrationTimeUtc,
                    calibrationExposureUs = calExposure,
                    currentExposureUs = curExposure,
                    exposureRatio = Math.Round(exposureRatio, 6),
                    exposureMismatchPolicy = exposurePolicy,
                    calibrationTemperatureC = calTemp,
                    currentTemperatureC = curTemp,
                    temperatureDeltaC = Math.Round(tempDelta, 3),
                    sourceBitDepth,
                    darkBitDepth,
                    brightBitDepth,
                    effectiveBitDepth,
                    sensorWhiteLevel,
                    sourceSaturatedRatio = Math.Round(sourceSaturatedRatio, 6),
                    referenceSaturatedRatio = Math.Round(referenceSaturatedRatio, 6),
                    outputClippedRatio = Math.Round(outputClippedRatio, 6),
                    correctionValid,
                    cameraId,
                    cameraModel,
                    lensModel,
                    validRatio = Math.Round(validRatio, 6),
                    correctionResidual = Math.Round(correctionResidual, 6),
                    overexposureWarning,
                    warnings
                });

                var outVision = VisionImage.Own(JLVisionImages.ToMat(output));
                outVision.InheritMetadataFrom(source);
                var meta = new Dictionary<string, string>(outVision.Metadata, StringComparer.OrdinalIgnoreCase)
                {
                    ["flatFieldVersion"] = flatFieldVersion,
                    ["calibrationTimeUtc"] = calibrationTimeUtc
                };
                outVision.SetMetadata(meta);
                var validMaskVision = VisionImage.Own(validMaskMat);
                validMaskMat = null!;
                validMaskVision.InheritMetadataFrom(source);
                using var saturatedMaskMat = new Mat(source.Height, source.Width, MatType.CV_8UC1);
                saturatedMaskMat.SetArray(saturatedMaskBytes);
                var saturatedMaskVision = VisionImage.Own(saturatedMaskMat.Clone());
                saturatedMaskVision.InheritMetadataFrom(source);

                var diagnostics = NodeCompletionGuards.BuildDiagnostics(node.Type, NodeCompletionGuards.DiagnosticsLevel(node), warnings.Count, 1,
                    ("referenceMode", mode), ("darkSkipped", dark is null), ("clipLow", low), ("clipHigh", high),
                    ("clipMethod", low == 0 && high == 0 ? "none" : "histogram-percentile"), ("maxClipPixels", maxClipPixels),
                    ("gainMean", gainStats.Mean), ("targetMean", target), ("effectiveTargetMean", effectiveTarget),
                    ("autoTarget", autoTarget), ("outputType", outputType),
                    ("invalidGainCount", invalidGainCount), ("invalidGainX", invalidGainX), ("invalidGainY", invalidGainY),
                    ("validRatio", validRatio), ("correctionResidual", correctionResidual),
                    ("flatFieldVersion", flatFieldVersion), ("calibrationTimeUtc", calibrationTimeUtc),
                    ("exposureRatio", exposureRatio), ("temperatureDeltaC", tempDelta),
                    ("correctedMean", stats.Mean), ("correctedStd", stats.Deviation),
                    ("saturatedPixelCount", saturatedPixels), ("saturatedRatio", saturatedRatio),
                    ("maxClipAmount", maxClipAmount), ("maxSaturatedRatio", maxSaturatedRatio),
                    ("effectiveBitDepth", effectiveBitDepth), ("sensorWhiteLevel", sensorWhiteLevel),
                    ("sourceSaturatedRatio", sourceSaturatedRatio), ("referenceSaturatedRatio", referenceSaturatedRatio),
                    ("outputClippedRatio", outputClippedRatio), ("correctionValid", correctionValid));

                return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(outVision),
                    ["validMask"] = VisionValue.Image(validMaskVision),
                    ["validRatio"] = VisionValue.Double(validRatio),
                    ["validPixelCount"] = VisionValue.Integer(validPixelCount),
                    ["gainMean"] = VisionValue.Double(gainStats.Mean),
                    ["correctionResidual"] = VisionValue.Double(correctionResidual),
                    ["overexposureWarning"] = VisionValue.String(overexposureWarning ?? ""),
                    ["referenceBitDepth"] = VisionValue.Integer(brightBitDepth ?? darkBitDepth ?? sourceBitDepth),
                    ["sourceBitDepth"] = VisionValue.Integer(sourceBitDepth),
                    ["cameraId"] = VisionValue.String(cameraId),
                    ["correctedMean"] = VisionValue.Double(stats.Mean),
                    ["correctedMin"] = VisionValue.Double(stats.Min),
                    ["correctedMax"] = VisionValue.Double(stats.Max),
                    ["correctedStd"] = VisionValue.Double(stats.Deviation),
                    ["correctionResidual"] = VisionValue.Double(correctionResidual),
                    ["invalidGainCount"] = VisionValue.Integer(invalidGainCount),
                    ["invalidGainX"] = VisionValue.Integer(invalidGainX),
                    ["invalidGainY"] = VisionValue.Integer(invalidGainY),
                    ["saturatedPixelCount"] = VisionValue.Integer(saturatedPixels),
                    ["saturatedRatio"] = VisionValue.Double(saturatedRatio),
                    ["maxClipAmount"] = VisionValue.Double(maxClipAmount),
                    ["sourceSaturatedRatio"] = VisionValue.Double(sourceSaturatedRatio),
                    ["referenceSaturatedRatio"] = VisionValue.Double(referenceSaturatedRatio),
                    ["outputClippedRatio"] = VisionValue.Double(outputClippedRatio),
                    ["effectiveBitDepth"] = VisionValue.Integer(effectiveBitDepth),
                    ["sensorWhiteLevel"] = VisionValue.Double(sensorWhiteLevel),
                    ["correctionValid"] = VisionValue.Boolean(correctionValid),
                    ["saturatedMask"] = VisionValue.Image(saturatedMaskVision),
                    ["flatFieldVersion"] = VisionValue.String(flatFieldVersion),
                    ["calibrationTimeUtc"] = VisionValue.String(calibrationTimeUtc),
                    ["calibrationRecordJson"] = VisionValue.String(calibrationRecordJson),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                }, new Dictionary<string, object?>
                {
                    ["referenceMode"] = mode, ["targetMean"] = target, ["outputType"] = outputType,
                    ["gainMean"] = gainStats.Mean, ["correctedMean"] = stats.Mean, ["correctionResidual"] = correctionResidual,
                    ["validRatio"] = validRatio, ["flatFieldVersion"] = flatFieldVersion, ["calibrationTimeUtc"] = calibrationTimeUtc,
                    ["saturatedPixelCount"] = saturatedPixels,
                    ["invalidGainCount"] = invalidGainCount, ["invalidGainX"] = invalidGainX, ["invalidGainY"] = invalidGainY,
                    ["saturatedRatio"] = saturatedRatio, ["maxClipAmount"] = maxClipAmount,
                    ["maxSaturatedRatio"] = maxSaturatedRatio, ["warningCount"] = warnings.Count,
                    ["sourceSaturatedRatio"] = sourceSaturatedRatio, ["referenceSaturatedRatio"] = referenceSaturatedRatio,
                    ["outputClippedRatio"] = outputClippedRatio, ["effectiveBitDepth"] = effectiveBitDepth,
                    ["sensorWhiteLevel"] = sensorWhiteLevel, ["correctionValid"] = correctionValid,
                    ["diagnostics"] = diagnostics
                }));
            }
            finally
            {
                validMaskMat?.Dispose();
            }
        }
        finally
        {
            ownedDark?.Dispose();
            ownedBright?.Dispose();
        }
    }

    private static VisionImage LoadReferenceImage(string path, string role)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"image.flatFieldCorrect fixed {role} reference file not found: '{path}'.");
        var mat = Cv2.ImRead(path, ImreadModes.Unchanged);
        if (mat.Empty())
        {
            mat.Dispose();
            throw new InvalidOperationException($"image.flatFieldCorrect failed to decode fixed {role} reference image: '{path}'.");
        }
        return VisionImage.Own(mat);
    }

    private static bool TryReadMetaDouble(VisionImage image, string key, out double value)
    {
        value = 0;
        return image.Metadata.TryGetValue(key, out var text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);
    }

    private static bool TryReadMetaString(VisionImage image, string key, out string value)
    {
        value = string.Empty;
        return image.Metadata.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text) && (value = text.Trim()) is not null;
    }

    private static int BitDepth(Mat mat)
    {
        return mat.Depth() switch
        {
            MatType.CV_8U or MatType.CV_8S => 8,
            MatType.CV_16U or MatType.CV_16S => 16,
            MatType.CV_32S => 32,
            MatType.CV_32F => 32,
            MatType.CV_64F => 64,
            _ => 0
        };
    }

    /// <summary>
    /// 传感器白电平：显式参数优先，其次图像元数据 sensorWhiteLevel/whiteLevel/bitDepth，最后按 Mat 深度推定。
    /// 12 位相机若存在 16 位容器中，可用 sensorWhiteLevel=4095 / 元数据 bitDepth=12 得到正确的有效位深。
    /// </summary>
    private static double ResolveSensorWhiteLevel(NodeDefinition node, VisionImage source, int bitDepth, double explicitWhiteLevel)
    {
        if (double.IsFinite(explicitWhiteLevel) && explicitWhiteLevel > 0) return explicitWhiteLevel;
        if (TryReadMetaDouble(source, "sensorWhiteLevel", out var metaWhite) && metaWhite > 0) return metaWhite;
        if (TryReadMetaDouble(source, "whiteLevel", out var metaWhite2) && metaWhite2 > 0) return metaWhite2;
        if (TryReadMetaDouble(source, "bitDepth", out var metaBits) && metaBits is > 0 and <= 32)
            return Math.Pow(2, Math.Floor(metaBits)) - 1;
        return bitDepth switch { 8 => 255d, 16 => 65535d, _ => 255d };
    }

    private static int BitDepthFromWhiteLevel(double whiteLevel)
    {
        if (!(whiteLevel > 0)) return 0;
        var bits = 0;
        var value = whiteLevel;
        while (value >= 1 && bits < 64) { value = Math.Floor(value / 2); bits++; }
        return bits;
    }

    private static JlImage Prepare(VisionImage source, double low, double high, CancellationToken token, int maxClipPixels = 0)
    {
        using var gray = DefectNodeHelpers.Gray(source, true);
        using var mat = JLVisionImages.ToMat(gray); mat.GetArray(out float[] pixels);
        if (pixels.Any(value => !float.IsFinite(value))) throw new InvalidOperationException("Correction references require finite pixels.");
        if (low == 0 && high == 0) return gray.CopyImage();
        if (maxClipPixels > 0 && pixels.Length > maxClipPixels)
            throw new InvalidOperationException(
                $"image.flatFieldCorrect stage=clip-pixel-budget: pixelCount={pixels.Length}, maxClipPixels={maxClipPixels}; percentile clipping would allocate a full histogram pass. Disable clipping or raise the budget.");
        // 直方图分位数（O(n) + 固定 256 KiB），不再对整幅图像排序；结果与原排序分位在 1/65536 量程内一致。
        var (lower, upper) = HistogramPercentiles(pixels, low, high, token);
        for (var i = 0; i < pixels.Length; i++) { if ((i & 4095) == 0) token.ThrowIfCancellationRequested(); pixels[i] = (float)Math.Clamp(pixels[i], lower, upper); }
        token.ThrowIfCancellationRequested();
        mat.SetArray(pixels);
        return JLVisionImages.FromMat(mat);
    }

    private static (double Lower, double Upper) HistogramPercentiles(float[] pixels, double low, double high, CancellationToken token)
    {
        var minimum = float.MaxValue; var maximum = float.MinValue;
        for (var i = 0; i < pixels.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var value = pixels[i];
            if (value < minimum) minimum = value;
            if (value > maximum) maximum = value;
        }
        var span = (double)maximum - minimum;
        if (span <= 0) return (minimum, maximum);
        const int binCount = 65536;
        var histogram = new int[binCount];
        var scale = (binCount - 1) / span;
        for (var i = 0; i < pixels.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var bin = (int)((pixels[i] - minimum) * scale);
            histogram[Math.Clamp(bin, 0, binCount - 1)]++;
        }
        token.ThrowIfCancellationRequested();
        double Quantile(double rank)
        {
            long cumulative = 0;
            for (var bin = 0; bin < binCount; bin++)
            {
                var next = cumulative + histogram[bin];
                if (next > rank)
                {
                    var fraction = histogram[bin] == 0 ? 0 : (rank - cumulative) / histogram[bin];
                    return minimum + (bin + fraction) / scale;
                }
                cumulative = next;
            }
            return maximum;
        }
        var lowerRank = (pixels.Length - 1) * low / 100;
        var upperRank = (pixels.Length - 1) * (1 - high / 100);
        return (Quantile(Math.Floor(lowerRank)), Quantile(Math.Ceiling(upperRank)));
    }

    private static double Number(NodeDefinition node, string name, double fallback, double min, double max)
    {
        var value = node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || value < min || value > max) throw new InvalidOperationException($"{name} must be finite and in {min}..{max}.");
        return value;
    }
}
