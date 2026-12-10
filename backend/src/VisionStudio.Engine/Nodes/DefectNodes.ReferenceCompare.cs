using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using System.Text.Json;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class ReferenceCompareNode : IVisionNodeExecutor
{
    public string Type => "defect.referenceCompare";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var (source, scoped) = RegionNodeHelpers.Source(context);
        var packagePath = node.GetString("packagePath", string.Empty).Trim();
        var maxReferenceImages = node.GetInt("maxReferenceImages", 16);
        if (maxReferenceImages is < 1 or > 64)
            throw new InvalidOperationException("maxReferenceImages must be within 1..64.");
        var maxReferencePixels = node.GetDouble("maxReferencePixels", 200_000_000);
        if (!double.IsFinite(maxReferencePixels) || maxReferencePixels is < 1_000_000 or > 2_000_000_000)
            throw new InvalidOperationException("maxReferencePixels must be within 1000000..2000000000.");
        VisionImage reference;
        var referenceSamples = new List<VisionImage>();
        // Package references are loaded and owned here; input-port references stay owned by the caller.
        // The list must be released on every path, including a size/depth rejection mid-load.
        var ownedSamples = new List<VisionImage>();
        if (context.TryGetValue("reference", out _))
        {
            reference = context.Require<VisionImage>("reference");
            DefectNodeHelpers.SameSize(source, reference); DefectNodeHelpers.SameGrayDepth(source, reference);
            referenceSamples.Add(reference);
        }
        else if (packagePath.Length > 0)
        {
            var paths = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ResolveRuntimePaths(packagePath).ReferencePaths;
            if (paths.Count == 0) throw new InvalidOperationException("defect.referenceCompare packagePath has no reference images.");
            if (paths.Count > maxReferenceImages)
                throw new InvalidOperationException($"defect.referenceCompare stage=reference-count-budget: package contains {paths.Count} references, maxReferenceImages={maxReferenceImages}.");
            long loadedPixels = 0;
            try
            {
                foreach (var path in paths)
                {
                    using var mat = OpenCvSharp.Cv2.ImRead(path, OpenCvSharp.ImreadModes.Unchanged);
                    if (mat.Empty()) throw new InvalidOperationException($"defect.referenceCompare could not load package reference '{path}'.");
                    var img = VisionImage.Own(mat.Clone());
                    ownedSamples.Add(img);
                    DefectNodeHelpers.SameSize(source, img); DefectNodeHelpers.SameGrayDepth(source, img);
                    loadedPixels += (long)img.Width * img.Height;
                    if (loadedPixels > maxReferencePixels)
                        throw new InvalidOperationException($"defect.referenceCompare stage=reference-pixel-budget: loadedPixels={loadedPixels}, maxReferencePixels={(long)maxReferencePixels}; the package was rejected while loading.");
                    referenceSamples.Add(img);
                }
            }
            catch
            {
                foreach (var sample in ownedSamples) sample.Dispose();
                throw;
            }
            reference = referenceSamples[0];
        }
        else
        {
            reference = context.Require<VisionImage>("reference");
            DefectNodeHelpers.SameSize(source, reference); DefectNodeHelpers.SameGrayDepth(source, reference);
            referenceSamples.Add(reference);
        }
        for (var sampleIndex = 2; sampleIndex <= 5; sampleIndex++)
        {
            if (!context.TryGetValue($"reference{sampleIndex}", out var referenceValue)) continue;
            var sample = referenceValue.Require<VisionImage>($"reference{sampleIndex}");
            DefectNodeHelpers.SameSize(source, sample); DefectNodeHelpers.SameGrayDepth(source, sample);
            referenceSamples.Add(sample);
        }
        if (referenceSamples.Count > maxReferenceImages)
            throw new InvalidOperationException($"defect.referenceCompare stage=reference-count-budget: referenceCount={referenceSamples.Count}, maxReferenceImages={maxReferenceImages}.");
        var totalReferencePixels = (long)source.Width * source.Height * referenceSamples.Count;
        if (totalReferencePixels > maxReferencePixels)
            throw new InvalidOperationException($"defect.referenceCompare stage=reference-pixel-budget: references={referenceSamples.Count}, pixelsPerReference={source.Width}x{source.Height}, totalReferencePixels={totalReferencePixels}, maxReferencePixels={(long)maxReferencePixels}.");
        var threshold = DefectNodeHelpers.Positive(node, "threshold", 15);
        var minArea = node.GetDouble("minArea", 5);
        if (!double.IsFinite(minArea) || minArea < 0) throw new InvalidOperationException("minArea must be finite and non-negative.");
        var maxArea = node.GetDouble("maxArea", 0);
        if (!double.IsFinite(maxArea) || maxArea < 0 || maxArea > 0 && maxArea < minArea) throw new InvalidOperationException("maxArea must be 0 (unbounded) or at least minArea.");
        var registrationTolerance = node.GetInt("registrationTolerance", 0);
        if (registrationTolerance is < 0 or > 25) throw new InvalidOperationException("registrationTolerance must be between 0 and 25 pixels.");
        var subpixelRegistration = node.GetBool("subpixelRegistration", false);
        if (subpixelRegistration && registrationTolerance == 0)
            throw new InvalidOperationException("subpixelRegistration requires registrationTolerance greater than zero.");
        var maxRegistrationError = node.GetDouble("maxRegistrationError", 0);
        if (!double.IsFinite(maxRegistrationError) || maxRegistrationError < 0 || maxRegistrationError > 65535)
            throw new InvalidOperationException("maxRegistrationError must be finite and between 0 and 65535.");
        if (maxRegistrationError > 0 && registrationTolerance == 0)
            throw new InvalidOperationException("maxRegistrationError requires registrationTolerance greater than zero.");
        var compensation = (node.GetString("compensation", "none") ?? "none").Trim().ToLowerInvariant();
        if (compensation is not ("none" or "offset" or "gainoffset")) throw new InvalidOperationException("compensation must be none, offset, or gainOffset.");
        var robustCompensation = node.GetBool("robustCompensation", true);
        var maxReferenceDisplacement = node.GetDouble("maxReferenceDisplacementPx", 0);
        if (!double.IsFinite(maxReferenceDisplacement) || maxReferenceDisplacement < 0 || maxReferenceDisplacement > registrationTolerance)
            throw new InvalidOperationException("maxReferenceDisplacementPx must be within 0..registrationTolerance (0 uses registrationTolerance).");
        var polarity = node.GetString("polarity", "both").Trim().ToLowerInvariant();
        if (polarity is not ("both" or "bright" or "dark")) throw new InvalidOperationException("polarity must be both, bright, or dark.");
        var openSize = node.GetInt("morphologyOpen", 0);
        var closeSize = node.GetInt("morphologyClose", 0);
        if (openSize is not (0 or 3 or 5 or 7 or 9 or 11 or 13 or 15)) throw new InvalidOperationException("morphologyOpen must be 0, 3, 5, 7, 9, 11, 13, or 15.");
        if (closeSize is not (0 or 3 or 5 or 7 or 9 or 11 or 13 or 15)) throw new InvalidOperationException("morphologyClose must be 0, 3, 5, 7, 9, 11, 13, or 15.");
        var variationK = node.GetDouble("variationK", 0);
        if (!double.IsFinite(variationK) || variationK < 0 || variationK > 20) throw new InvalidOperationException("variationK must be between 0 (off) and 20.");
        var variationWindow = node.GetInt("variationWindow", 15);
        if (variationWindow is < 3 or > 101 || variationWindow % 2 == 0) throw new InvalidOperationException("variationWindow must be odd and between 3 and 101.");
        var majorArea = node.GetDouble("majorArea", 500);
        var criticalArea = node.GetDouble("criticalArea", 5000);
        if (!double.IsFinite(majorArea) || !double.IsFinite(criticalArea) || majorArea < 0 || criticalArea < majorArea)
            throw new InvalidOperationException("Defect grading requires 0 <= majorArea <= criticalArea.");

        // One reference preserves historical comparison behavior. Extra good
        // references build a per-pixel mean and sample-deviation model after optional
        // registration; ordinary image inputs keep the model portable with the graph.
        VisionImage? preparedReference = null;
        float[]? effectiveReferenceValues = null; float[]? sourceValuesCache = null; float[]? modelStdDev = null;
        var shiftX = 0d; var shiftY = 0d; var gain = 1d; var offset = 0d; double? registrationError = null;
        var referenceAlignmentErrors = new List<double>();
        var referenceRegistrations = new List<object>();
        // 每像素有效参考数：配准后越界的样本不参与该像素的模型，边缘因此有明确证据。
        var minValidReferenceCount = referenceSamples.Count;
        var maxValidReferenceCount = referenceSamples.Count;
        long pixelsWithFewerReferences = 0;
        try
        {
            using var image = DefectNodeHelpers.Gray(source, true);
            using var domain = DefectNodeHelpers.Domain(image, source.Width, source.Height, scoped, context);
            using var domainMaskImage = domain.RegionToBin(255, 0, source.Width, source.Height);
            using var domainMaskMat = JLVisionImages.ToMat(domainMaskImage);
            domainMaskMat.GetArray(out byte[] domainMask);
            var needsPreparedModel = referenceSamples.Count > 1 || registrationTolerance > 0 || compensation != "none" || variationK > 0;
            if (needsPreparedModel)
            {
                var width = source.Width; var height = source.Height; var pixelCount = checked(width * height);
                var sourceValues = GrayValues(image);
                using var firstReferenceGray = DefectNodeHelpers.Gray(referenceSamples[0], true);
                var referenceAnchor = GrayValues(firstReferenceGray);
                var mean = (float[])referenceAnchor.Clone();
                float[]? m2 = referenceSamples.Count > 1 ? new float[pixelCount] : null;
                int[]? sampleCounts = referenceSamples.Count > 1 ? Enumerable.Repeat(1, pixelCount).ToArray() : null;
                for (var sampleIndex = 1; sampleIndex < referenceSamples.Count; sampleIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var sampleGray = DefectNodeHelpers.Gray(referenceSamples[sampleIndex], true);
                    var sampleValues = GrayValues(sampleGray);
                    if (compensation != "none")
                    {
                        var (sampleGain, sampleOffset) = robustCompensation
                            ? ReferenceAlignment.FitGainOffsetRobust(referenceAnchor, sampleValues, domainMask, cancellationToken)
                            : ReferenceAlignment.FitGainOffset(referenceAnchor, sampleValues, domainMask, cancellationToken);
                        if (compensation != "gainoffset") sampleGain = 1d;
                        sampleValues = ReferenceAlignment.ApplyGainOffset(sampleValues, width, height, sampleGain, sampleOffset, cancellationToken);
                    }
                    var sampleShiftX = 0d; var sampleShiftY = 0d;
                    if (registrationTolerance > 0)
                    {
                        var sampleShift = ReferenceAlignment.SearchShift(referenceAnchor, sampleValues, width, height,
                            registrationTolerance, domainMask, cancellationToken, subpixelRegistration);
                        sampleShiftX = sampleShift.ShiftX; sampleShiftY = sampleShift.ShiftY;
                        referenceAlignmentErrors.Add(sampleShift.MeanAbsoluteDifference);
                        var displacementLimit = maxReferenceDisplacement > 0 ? maxReferenceDisplacement : registrationTolerance;
                        if (Math.Abs(sampleShiftX) > displacementLimit || Math.Abs(sampleShiftY) > displacementLimit)
                            throw new InvalidOperationException($"reference{sampleIndex + 1} relative displacement ({sampleShiftX:F3},{sampleShiftY:F3}) exceeds {displacementLimit:F3} px.");
                        referenceRegistrations.Add(new { referenceIndex = sampleIndex + 1, shiftX = sampleShiftX, shiftY = sampleShiftY, subpixel = subpixelRegistration, error = sampleShift.MeanAbsoluteDifference });
                        if (maxRegistrationError > 0 && sampleShift.MeanAbsoluteDifference > maxRegistrationError)
                            throw new InvalidOperationException($"reference{sampleIndex + 1} alignment error {sampleShift.MeanAbsoluteDifference:F3} exceeds maxRegistrationError {maxRegistrationError:F3}.");
                    }
                    // Keep shift-aware accumulation so out-of-frame model pixels stay excluded
                    // (WarpTranslate fill semantics differ from Welford skip-on-border).
                    ReferenceAlignment.AccumulateAlignedSample(mean, m2!, sampleCounts!, sampleValues, width, height,
                        sampleShiftX, sampleShiftY, cancellationToken);
                }
                if (m2 is not null) modelStdDev = ReferenceAlignment.SampleStdDev(m2, sampleCounts!, cancellationToken);
                if (sampleCounts is not null)
                {
                    minValidReferenceCount = sampleCounts.Min();
                    maxValidReferenceCount = sampleCounts.Max();
                    pixelsWithFewerReferences = sampleCounts.LongCount(count => count < referenceSamples.Count);
                }
                if (registrationTolerance > 0)
                {
                    var registrationValues = sourceValues; var registrationScale = 1d;
                    if (compensation != "none")
                    {
                        var (fittedGain, fittedOffset) = robustCompensation
                            ? ReferenceAlignment.FitGainOffsetRobust(sourceValues, mean, domainMask, cancellationToken)
                            : ReferenceAlignment.FitGainOffset(sourceValues, mean, domainMask, cancellationToken);
                        registrationScale = compensation == "gainoffset" ? fittedGain : 1d;
                        if (Math.Abs(registrationScale) < 1e-9) registrationScale = 1d;
                        // Inverse illumination: (v - offset) / gain via JLVision ScaleImage.
                        registrationValues = ReferenceAlignment.ApplyGainOffset(
                            sourceValues, width, height, 1d / registrationScale, -fittedOffset / registrationScale, cancellationToken);
                    }
                    var shift = ReferenceAlignment.SearchShift(registrationValues, mean, width, height,
                        registrationTolerance, domainMask, cancellationToken, subpixelRegistration);
                    shiftX = shift.ShiftX; shiftY = shift.ShiftY;
                    registrationError = shift.MeanAbsoluteDifference * registrationScale;
                    referenceRegistrations.Add(new { referenceIndex = 0, shiftX = shift.ShiftX, shiftY = shift.ShiftY, subpixel = subpixelRegistration, error = registrationError });
                    if (maxRegistrationError > 0 && registrationError > maxRegistrationError)
                        throw new InvalidOperationException($"Source alignment error {registrationError:F3} exceeds maxRegistrationError {maxRegistrationError:F3}.");
                    // JLVision affine_trans_image_size for the model mean/std; out-of-frame
                    // pixels keep the live source (or zero std) so edges do not invent defects.
                    mean = ReferenceAlignment.WarpTranslate(mean, sourceValues, width, height, shiftX, shiftY, cancellationToken);
                    if (modelStdDev is not null)
                    {
                        var zeroFill = new float[pixelCount];
                        modelStdDev = ReferenceAlignment.WarpTranslate(modelStdDev, zeroFill, width, height, shiftX, shiftY, cancellationToken);
                    }
                }
                if (compensation != "none")
                {
                    var (fittedGain, fittedOffset) = robustCompensation
                        ? ReferenceAlignment.FitGainOffsetRobust(sourceValues, mean, domainMask, cancellationToken)
                        : ReferenceAlignment.FitGainOffset(sourceValues, mean, domainMask, cancellationToken);
                    gain = compensation == "gainoffset" ? fittedGain : 1d;
                    offset = fittedOffset;
                    mean = ReferenceAlignment.ApplyGainOffset(mean, width, height, gain, offset, cancellationToken);
                    if (modelStdDev is not null)
                        modelStdDev = ReferenceAlignment.ApplyGainOffset(modelStdDev, width, height, gain, 0d, cancellationToken);
                }
                using var alignedMat = new Mat(height, width, MatType.CV_32FC1);
                alignedMat.SetArray(mean);
                preparedReference = VisionImage.Own(alignedMat.Clone());
                effectiveReferenceValues = mean; sourceValuesCache = sourceValues;
            }
            var effectiveReference = preparedReference ?? reference;
            using var effectiveBaseline = DefectNodeHelpers.Gray(effectiveReference, true);
            using var difference = polarity switch
            {
                "both" => image.AbsDiffImage(effectiveBaseline, 1d), "bright" => image.SubImage(effectiveBaseline, 1d, 0d), "dark" => effectiveBaseline.SubImage(image, 1d, 0d),
                _ => throw new InvalidOperationException($"Unsupported defect polarity '{polarity}'.")
            };
            if (domain.AreaCenter(out double _, out double _) > 0) _ = DefectNodeHelpers.Statistics(difference, domain);
            using var limited = difference.ReduceDomain(domain);
            using var detected = variationK > 0
                ? VariationThreshold(effectiveReferenceValues!, sourceValuesCache!, modelStdDev, source.Width, source.Height, domain,
                    threshold, variationK, variationWindow, polarity, cancellationToken)
                : limited.Threshold(threshold, (double)float.MaxValue);
            using var cleaned = Clean(detected, openSize, closeSize);
            using var connected = cleaned.Connection();
            var upperArea = maxArea > 0 ? maxArea : Math.Max(minArea, (double)source.Width * source.Height);
            using var filtered = connected.SelectShape("area", "and", minArea, upperArea);
            var regionResult = JLVisionRegions.FromNative(filtered, source.Width, source.Height, cancellationToken);
            var result = RegionNodeHelpers.Result(regionResult, cancellationToken);

            // Per-defect grading from the actual region objects (area + bounding box).
            var defects = regionResult.Components.Select((component, index) =>
            {
                var area = component.Runs.Sum(r => (long)r.EndColumn - r.StartColumn + 1);
                var x = component.Runs.Min(r => r.StartColumn); var y = component.Runs.Min(r => r.Row);
                return new
                {
                    index, area,
                    x, y,
                    width = component.Runs.Max(r => r.EndColumn) - x + 1,
                    height = component.Runs.Max(r => r.Row) - y + 1,
                    grade = area >= criticalArea ? "critical" : area >= majorArea ? "major" : "minor"
                };
            }).ToArray();
            var maxDefectArea = defects.Length == 0 ? 0d : defects.Max(d => (double)d.area);
            var grade = defects.Length == 0 ? "none" : defects.Any(d => d.grade == "critical") ? "critical" : defects.Any(d => d.grade == "major") ? "major" : "minor";
            if (referenceRegistrations.Count == 0)
                for (var sampleIndex = 0; sampleIndex < referenceSamples.Count; sampleIndex++)
                    referenceRegistrations.Add(new { referenceIndex = sampleIndex, shiftX = 0d, shiftY = 0d, subpixel = false, error = (double?)null });
            var referenceRegistrationsJson = JsonSerializer.Serialize(referenceRegistrations);
            var outputs = new Dictionary<string, VisionValue>(result.Outputs)
            {
                ["defects"] = VisionValue.String(JsonSerializer.Serialize(defects)),
                ["referenceRegistrationsJson"] = VisionValue.String(referenceRegistrationsJson),
                ["maxDefectArea"] = VisionValue.Double(maxDefectArea),
                ["referenceSampleCount"] = VisionValue.Integer(referenceSamples.Count),
                ["minValidReferenceCount"] = VisionValue.Integer(minValidReferenceCount),
                ["maxValidReferenceCount"] = VisionValue.Integer(maxValidReferenceCount),
                ["pixelsWithFewerReferences"] = VisionValue.Integer(pixelsWithFewerReferences),
                ["grade"] = VisionValue.String(grade)
            };
            return ValueTask.FromResult(result with
            {
                Outputs = outputs,
                Summary = new Dictionary<string, object?>(result.Summary)
                {
                    ["threshold"] = threshold, ["minArea"] = minArea, ["maxArea"] = maxArea,
                    ["polarity"] = polarity,
                    ["registrationTolerance"] = registrationTolerance, ["subpixelRegistration"] = subpixelRegistration,
                    ["shiftX"] = Math.Round(shiftX, 4), ["shiftY"] = Math.Round(shiftY, 4),
                    ["registrationMeanAbsoluteDifference"] = registrationError,
                    ["referenceSampleCount"] = referenceSamples.Count,
                    ["minValidReferenceCount"] = minValidReferenceCount,
                    ["maxValidReferenceCount"] = maxValidReferenceCount,
                    ["pixelsWithFewerReferences"] = pixelsWithFewerReferences,
                    ["maxReferenceImages"] = maxReferenceImages,
                    ["maxReferencePixels"] = (long)maxReferencePixels,
                    ["referenceSampleAlignmentErrors"] = referenceAlignmentErrors,
                    ["referenceRegistrationsJson"] = referenceRegistrationsJson,
                    ["maxReferenceDisplacementPx"] = maxReferenceDisplacement,
                    ["compensation"] = compensation, ["robustCompensation"] = robustCompensation,
                    ["illuminationFitContract"] = robustCompensation ? "iterative-residual-trimming; defect outliers excluded" : "least-squares-all-valid-domain-pixels",
                    ["gain"] = Math.Round(gain, 6), ["offset"] = Math.Round(offset, 4),
                    ["morphologyOpen"] = openSize, ["morphologyClose"] = closeSize,
                    ["variationK"] = variationK, ["variationWindow"] = variationWindow,
                    ["grade"] = grade, ["maxDefectArea"] = maxDefectArea,
                    ["algorithmBackend"] = "hybrid",
                    ["registrationSearchBackend"] = "managed-mad",
                    ["registrationWarpBackend"] = "jlvision-affine",
                    ["illuminationFitBackend"] = "managed-least-squares",
                    ["illuminationApplyBackend"] = "jlvision-scaleimage",
                    ["differenceBackend"] = "jlvision",
                    ["variationModelBackend"] = variationK > 0
                        ? (referenceSamples.Count > 1 ? "managed-sample-stddev" : "managed-local-stddev")
                        : "off",
                    ["honestGaps"] = "No JLVision domain-masked MAD shift search, soft-weighted NCC registration, or learned variation-model API; multi-sample std-dev and local-texture variation remain managed."
                }
            });
        }
        finally
        {
            preparedReference?.Dispose();
            foreach (var sample in ownedSamples) sample.Dispose();
        }
    }

    /// <summary>
    /// A multi-sample model supplies learned per-pixel deviation. One reference keeps
    /// the local-texture estimate as a compatibility fallback.
    /// </summary>
    private static JlRegion VariationThreshold(float[] referenceValues, float[] sourceValues, float[]? modelStdDev,
        int width, int height, JlRegion domain, double threshold, double variationK, int variationWindow, string polarity, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var variation = modelStdDev ?? ReferenceAlignment.LocalStdDev(referenceValues, width, height, variationWindow, token);
        var mask = new byte[width * height];
        for (var i = 0; i < mask.Length; i++)
        {
            if ((i & 0x3FFF) == 0) token.ThrowIfCancellationRequested();
            var diff = polarity switch
            {
                "bright" => (double)sourceValues[i] - referenceValues[i],
                "dark" => (double)referenceValues[i] - sourceValues[i],
                "both" => Math.Abs((double)sourceValues[i] - referenceValues[i]),
                _ => throw new InvalidOperationException("Invalid defect polarity.")
            };
            mask[i] = diff >= threshold + variationK * variation[i] ? (byte)255 : (byte)0;
        }
        using var maskMat = new Mat(height, width, MatType.CV_8UC1);
        maskMat.SetArray(mask);
        using var maskImage = JLVisionImages.FromMat(maskMat);
        using var maskRegion = maskImage.Threshold(1d, 255d);
        return maskRegion.Intersection(domain);
    }

    internal static float[] GrayValues(JlImage image)
    {
        using var mat = JLVisionImages.ToMat(image);
        mat.GetArray(out float[] values);
        return values;
    }

    private static JlRegion Clean(JlRegion detected, int openSize, int closeSize)
    {
        JlRegion current = detected.CopyObj(1, -1);
        try
        {
            if (openSize > 0) { var next = current.OpeningRectangle1(openSize, openSize); current.Dispose(); current = next; }
            if (closeSize > 0) { var next = current.ClosingRectangle1(closeSize, closeSize); current.Dispose(); current = next; }
            return current;
        }
        catch { current.Dispose(); throw; }
    }
}
