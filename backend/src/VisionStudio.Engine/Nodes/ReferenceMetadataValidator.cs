using System.Globalization;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.ExternalTrain;

namespace VisionStudio.Engine.Nodes;

internal sealed record ReferenceCompareSettings(
    double Threshold, double MinArea, double MaxArea, int RegistrationTolerance, bool SubpixelRegistration,
    double MaxRegistrationError, string Compensation, bool RobustCompensation, double MaxReferenceDisplacement,
    string Polarity, int OpenSize, int CloseSize, double VariationK, int VariationWindow,
    double MajorArea, double CriticalArea, string RegistrationMode, double MinRegistrationQuality,
    double MinOverlapRatio, bool TwoStageRegistration, string Normalization, double Gamma, int NormalizationWindow,
    double SaturationThreshold, string CompareMode, double WeakThreshold, double StrongThreshold,
    bool FillHoles, int MergeDistancePx, double MinDefectLength, int EdgeMarginPx, double CriticalThreshold,
    double CriticalRegionWeight, double GuardBandRatio, string ReferenceAggregation, string ReferenceVersion,
    double MaxReferenceSaturatedRatio, int PartitionGrid = 1, double MaxDeformationPx = 2,
    bool RejectOutlierSamples = false, double OutlierSampleZThreshold = 3.0,
    bool TextureModelEnabled = false, double TextureWeight = 0.3,
    double ZEpsilon = 1.0, double ZScoreThreshold = 3.0);

internal sealed record ReferenceMetadataValidation(List<string> InvalidIssues, List<string> Warnings);

internal sealed record LoadedReferences(
    List<VisionImage> ReferenceSamples,
    List<VisionImage> OwnedSamples,
    int MaxReferenceImages,
    double MaxReferencePixels);

internal sealed record ParsedReferenceCompareConfig(
    ReferenceCompareSettings Settings,
    string ProductModel,
    string RecipeId,
    string RecipeVersion,
    bool RequireValidReference,
    string ReferenceValidationMode,
    ReferenceMetadataValidation ReferenceMetadata,
    string ValidationPackagePath,
    double ValidationMaxFpr);

internal static class ReferenceMetadataValidator
{
    public static LoadedReferences LoadReferenceSamples(NodeExecutionContext context, NodeDefinition node, VisionImage source)
    {
        var packagePath = node.GetString("packagePath", string.Empty).Trim();
        var maxReferenceImages = node.GetInt("maxReferenceImages", 16);
        if (maxReferenceImages is < 1 or > 256)
            throw new InvalidOperationException("maxReferenceImages must be within 1..256.");
        var maxReferencePixels = node.GetDouble("maxReferencePixels", 200_000_000);
        if (!double.IsFinite(maxReferencePixels) || maxReferencePixels is < 1_000_000 or > 2_000_000_000)
            throw new InvalidOperationException("maxReferencePixels must be within 1000000..2000000000.");

        var referenceSamples = new List<VisionImage>();
        var ownedSamples = new List<VisionImage>();

        if (context.TryGetValue("reference", out _))
        {
            var reference = context.Require<VisionImage>("reference");
            DefectNodeHelpers.SameSize(source, reference);
            DefectNodeHelpers.SameGrayDepth(source, reference);
            SameChannels(source, reference);
            referenceSamples.Add(reference);
        }
        else if (packagePath.Length > 0)
        {
            var paths = ExternalTrainPackage.ResolveRuntimePaths(packagePath).ReferencePaths;
            if (paths.Count == 0)
                throw new InvalidOperationException("defect.referenceCompare packagePath has no reference images.");
            if (paths.Count > maxReferenceImages)
                throw new InvalidOperationException($"defect.referenceCompare stage=reference-count-budget: package contains {paths.Count} references, maxReferenceImages={maxReferenceImages}.");
            long loadedPixels = 0;
            try
            {
                foreach (var path in paths)
                {
                    using var mat = Cv2.ImRead(path, ImreadModes.Unchanged);
                    if (mat.Empty())
                        throw new InvalidOperationException($"defect.referenceCompare could not load package reference '{path}'.");
                    var img = VisionImage.Own(mat.Clone());
                    ownedSamples.Add(img);
                    DefectNodeHelpers.SameSize(source, img);
                    DefectNodeHelpers.SameGrayDepth(source, img);
                    SameChannels(source, img);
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
        }
        else
        {
            var reference = context.Require<VisionImage>("reference");
            DefectNodeHelpers.SameSize(source, reference);
            DefectNodeHelpers.SameGrayDepth(source, reference);
            SameChannels(source, reference);
            referenceSamples.Add(reference);
        }

        for (var sampleIndex = 2; sampleIndex <= 5; sampleIndex++)
        {
            if (!context.TryGetValue($"reference{sampleIndex}", out var referenceValue)) continue;
            var sample = referenceValue.Require<VisionImage>($"reference{sampleIndex}");
            DefectNodeHelpers.SameSize(source, sample);
            DefectNodeHelpers.SameGrayDepth(source, sample);
            SameChannels(source, sample);
            referenceSamples.Add(sample);
        }

        if (referenceSamples.Count > maxReferenceImages)
            throw new InvalidOperationException($"defect.referenceCompare stage=reference-count-budget: referenceCount={referenceSamples.Count}, maxReferenceImages={maxReferenceImages}.");
        var totalReferencePixels = (long)source.Width * source.Height * referenceSamples.Count;
        if (totalReferencePixels > maxReferencePixels)
            throw new InvalidOperationException($"defect.referenceCompare stage=reference-pixel-budget: references={referenceSamples.Count}, pixelsPerReference={source.Width}x{source.Height}, totalReferencePixels={totalReferencePixels}, maxReferencePixels={(long)maxReferencePixels}.");

        return new LoadedReferences(referenceSamples, ownedSamples, maxReferenceImages, maxReferencePixels);
    }

    public static ParsedReferenceCompareConfig ParseAndValidate(
        NodeDefinition node,
        VisionImage source,
        List<VisionImage> referenceSamples)
    {
        var threshold = DefectNodeHelpers.Positive(node, "threshold", 15);
        var minArea = node.GetDouble("minArea", 5);
        if (!double.IsFinite(minArea) || minArea < 0)
            throw new InvalidOperationException("minArea must be finite and non-negative.");
        var maxArea = node.GetDouble("maxArea", 0);
        if (!double.IsFinite(maxArea) || maxArea < 0 || maxArea > 0 && maxArea < minArea)
            throw new InvalidOperationException("maxArea must be 0 (unbounded) or at least minArea.");
        var registrationTolerance = node.GetInt("registrationTolerance", 0);
        if (registrationTolerance is < 0 or > 25)
            throw new InvalidOperationException("registrationTolerance must be between 0 and 25 pixels.");
        var subpixelRegistration = node.GetBool("subpixelRegistration", false);
        if (subpixelRegistration && registrationTolerance == 0)
            throw new InvalidOperationException("subpixelRegistration requires registrationTolerance greater than zero.");
        var maxRegistrationError = node.GetDouble("maxRegistrationError", 0);
        if (!double.IsFinite(maxRegistrationError) || maxRegistrationError < 0 || maxRegistrationError > 65535)
            throw new InvalidOperationException("maxRegistrationError must be finite and between 0 and 65535.");
        if (maxRegistrationError > 0 && registrationTolerance == 0)
            throw new InvalidOperationException("maxRegistrationError requires registrationTolerance greater than zero.");
        var compensation = (node.GetString("compensation", "none") ?? "none").Trim().ToLowerInvariant();
        if (compensation is not ("none" or "offset" or "gainoffset"))
            throw new InvalidOperationException("compensation must be none, offset, or gainOffset.");
        var robustCompensation = node.GetBool("robustCompensation", true);
        var maxReferenceDisplacement = node.GetDouble("maxReferenceDisplacementPx", 0);
        if (!double.IsFinite(maxReferenceDisplacement) || maxReferenceDisplacement < 0 || maxReferenceDisplacement > registrationTolerance)
            throw new InvalidOperationException("maxReferenceDisplacementPx must be within 0..registrationTolerance (0 uses registrationTolerance).");
        var polarity = node.GetString("polarity", "both").Trim().ToLowerInvariant();
        if (polarity is not ("both" or "bright" or "dark"))
            throw new InvalidOperationException("polarity must be both, bright, or dark.");
        var openSize = node.GetInt("morphologyOpen", 0);
        var closeSize = node.GetInt("morphologyClose", 0);
        if (openSize is not (0 or 3 or 5 or 7 or 9 or 11 or 13 or 15))
            throw new InvalidOperationException("morphologyOpen must be 0, 3, 5, 7, 9, 11, 13, or 15.");
        if (closeSize is not (0 or 3 or 5 or 7 or 9 or 11 or 13 or 15))
            throw new InvalidOperationException("morphologyClose must be 0, 3, 5, 7, 9, 11, 13, or 15.");
        var variationK = node.GetDouble("variationK", 0);
        if (!double.IsFinite(variationK) || variationK < 0 || variationK > 20)
            throw new InvalidOperationException("variationK must be between 0 (off) and 20.");
        var variationWindow = node.GetInt("variationWindow", 15);
        if (variationWindow is < 3 or > 101 || variationWindow % 2 == 0)
            throw new InvalidOperationException("variationWindow must be odd and between 3 and 101.");
        var majorArea = node.GetDouble("majorArea", 500);
        var criticalArea = node.GetDouble("criticalArea", 5000);
        if (!double.IsFinite(majorArea) || !double.IsFinite(criticalArea) || majorArea < 0 || criticalArea < majorArea)
            throw new InvalidOperationException("Defect grading requires 0 <= majorArea <= criticalArea.");

        var registrationMode = (node.GetString("registrationMode", "translation") ?? "translation").Trim().ToLowerInvariant();
        if (registrationMode is not ("translation" or "euclidean" or "affine" or "homography" or "features" or "edges"))
            throw new InvalidOperationException("registrationMode must be translation, euclidean, affine, homography, features or edges.");
        var minRegistrationQuality = node.GetDouble("minRegistrationQuality", 0);
        if (!double.IsFinite(minRegistrationQuality) || minRegistrationQuality is < 0 or > 1)
            throw new InvalidOperationException("minRegistrationQuality must be within 0..1.");
        var minOverlapRatio = node.GetDouble("minOverlapRatio", 0);
        if (!double.IsFinite(minOverlapRatio) || minOverlapRatio is < 0 or > 1)
            throw new InvalidOperationException("minOverlapRatio must be within 0..1.");
        var twoStageRegistration = node.GetBool("twoStageRegistration", false);
        var normalization = (node.GetString("normalization", "none") ?? "none").Trim().ToLowerInvariant();
        if (normalization is not ("none" or "meanstd" or "histogrammatch" or "gamma" or "flatfield"))
            throw new InvalidOperationException("normalization must be none, meanStd, histogramMatch, gamma or flatField.");
        var gamma = node.GetDouble("gamma", 1);
        if (!double.IsFinite(gamma) || gamma is < 0.1 or > 10)
            throw new InvalidOperationException("gamma must be within 0.1..10.");
        var normalizationWindow = node.GetInt("normalizationWindow", 61);
        if (normalizationWindow is < 3 or > 201 || normalizationWindow % 2 == 0)
            throw new InvalidOperationException("normalizationWindow must be odd and between 3 and 201.");
        var saturationThreshold = node.GetDouble("saturationThreshold", 0);
        if (!double.IsFinite(saturationThreshold) || saturationThreshold is < 0 or > 65535)
            throw new InvalidOperationException("saturationThreshold must be within 0..65535 (0 uses the image full-scale).");
        var compareMode = (node.GetString("compareMode", "absoluteDifference") ?? "absoluteDifference").Trim().ToLowerInvariant();
        if (compareMode is not ("absolutedifference" or "squareddifference" or "normalizeddifference" or "gradientdifference" or "structuraldifference" or "edgedifference" or "texturedifference" or "zscore"))
            throw new InvalidOperationException("compareMode must be absoluteDifference, squaredDifference, normalizedDifference, gradientDifference, structuralDifference, edgeDifference, textureDifference, or zScore.");
        var weakThreshold = node.GetDouble("weakThreshold", 0);
        var strongThreshold = node.GetDouble("strongThreshold", 0);
        if (!double.IsFinite(weakThreshold) || weakThreshold < 0 || weakThreshold > 65535 || !double.IsFinite(strongThreshold) || strongThreshold < 0 || strongThreshold > 65535)
            throw new InvalidOperationException("weakThreshold and strongThreshold must be within 0..65535 (0 uses threshold).");
        if (weakThreshold > 0 && strongThreshold > 0 && weakThreshold > strongThreshold)
            throw new InvalidOperationException("weakThreshold must not exceed strongThreshold.");
        var fillHoles = node.GetBool("fillHoles", false);
        var mergeDistancePx = node.GetInt("mergeDistancePx", 0);
        if (mergeDistancePx is < 0 or > 100)
            throw new InvalidOperationException("mergeDistancePx must be within 0..100.");
        var minDefectLength = node.GetDouble("minLength", 0);
        if (!double.IsFinite(minDefectLength) || minDefectLength is < 0 or > 100000)
            throw new InvalidOperationException("minLength must be within 0..100000 (0 disables).");
        var edgeMarginPx = node.GetInt("edgeMarginPx", 0);
        if (edgeMarginPx is < 0 or > 1000)
            throw new InvalidOperationException("edgeMarginPx must be within 0..1000.");
        var criticalThreshold = node.GetDouble("criticalThreshold", 0);
        if (!double.IsFinite(criticalThreshold) || criticalThreshold is < 0 or > 65535)
            throw new InvalidOperationException("criticalThreshold must be within 0..65535 (0 uses threshold).");
        var criticalRegionWeight = node.GetDouble("criticalRegionWeight", 1.5);
        if (!double.IsFinite(criticalRegionWeight) || criticalRegionWeight is < 0 or > 10)
            throw new InvalidOperationException("criticalRegionWeight must be within 0..10.");
        var guardBandRatio = node.GetDouble("guardBandRatio", 0.05);
        if (!double.IsFinite(guardBandRatio) || guardBandRatio is < 0 or > 0.5)
            throw new InvalidOperationException("guardBandRatio must be within 0..0.5.");
        var referenceAggregation = (node.GetString("referenceAggregation", "mean") ?? "mean").Trim().ToLowerInvariant();
        if (referenceAggregation is not ("mean" or "median" or "mad" or "mindiff"))
            throw new InvalidOperationException("defect.referenceCompare referenceAggregation must be mean, median, mad or minDiff.");
        if (referenceAggregation == "mindiff") referenceAggregation = "minDiff";

        var referenceVersion = node.GetString("referenceVersion", string.Empty).Trim();
        var productModel = node.GetString("productModel", "") ?? "";
        var recipeId = node.GetString("recipeId", "") ?? "";
        var recipeVersion = node.GetString("recipeVersion", "") ?? "";
        var requireValidReference = node.GetBool("requireValidReference", false);
        if (requireValidReference && referenceSamples.Count == 0)
            throw new InvalidOperationException("defect.referenceCompare requireValidReference: no valid reference image is available.");
        var maxReferenceSaturatedRatio = node.GetDouble("maxReferenceSaturatedRatio", 1);
        if (!double.IsFinite(maxReferenceSaturatedRatio) || maxReferenceSaturatedRatio is < 0 or > 1)
            throw new InvalidOperationException("maxReferenceSaturatedRatio must be within 0..1.");

        var referenceValidationMode = (node.GetString("referenceValidationMode", "strict") ?? "strict").Trim().ToLowerInvariant();
        if (referenceValidationMode is not ("strict" or "warn" or "off"))
            throw new InvalidOperationException("defect.referenceCompare referenceValidationMode must be strict, warn or off.");
        var cameraSerial = node.GetString("cameraSerial", "").Trim();
        var calibrationVersion = node.GetString("calibrationVersion", "").Trim();
        var exposureUs = node.GetDouble("exposureUs", 0);
        if (!double.IsFinite(exposureUs) || exposureUs < 0)
            throw new InvalidOperationException("defect.referenceCompare exposureUs must be finite and non-negative (0 = unchecked).");
        var exposureToleranceUs = node.GetDouble("exposureToleranceUs", 0);
        if (!double.IsFinite(exposureToleranceUs) || exposureToleranceUs < 0)
            throw new InvalidOperationException("defect.referenceCompare exposureToleranceUs must be finite and non-negative.");

        var referenceMetadata = ValidateReferenceMetadata(
            source, referenceSamples, referenceValidationMode,
            productModel, recipeId, recipeVersion, referenceVersion,
            cameraSerial, calibrationVersion, exposureUs, exposureToleranceUs);

        var partitionGrid = node.GetInt("partitionGrid", 1);
        if (partitionGrid is < 1 or > 4)
            throw new InvalidOperationException("partitionGrid must be within 1..4.");
        var maxDeformationPx = node.GetDouble("maxDeformationPx", 2);
        if (!double.IsFinite(maxDeformationPx) || maxDeformationPx is < 0 or > 8)
            throw new InvalidOperationException("maxDeformationPx must be within 0..8.");
        var totalReferencePixels = (long)source.Width * source.Height * referenceSamples.Count;
        if ((referenceAggregation is "median" or "mad" or "minDiff") && totalReferencePixels > 50_000_000)
            throw new InvalidOperationException($"defect.referenceCompare stage={referenceAggregation}-memory-budget: references={referenceSamples.Count}, totalReferencePixels={totalReferencePixels}, limit=50000000; reduce reference count or resolution, or use referenceAggregation=mean.");

        var rejectOutlierSamples = node.GetBool("rejectOutlierSamples", false);
        var outlierSampleZThreshold = node.GetDouble("outlierSampleZThreshold", 3.0);
        if (!double.IsFinite(outlierSampleZThreshold) || outlierSampleZThreshold < 0.5 || outlierSampleZThreshold > 20)
            throw new InvalidOperationException("outlierSampleZThreshold must be within 0.5..20.");
        var textureModelEnabled = node.GetBool("textureModelEnabled", false);
        var textureWeight = node.GetDouble("textureWeight", 0.3);
        if (!double.IsFinite(textureWeight) || textureWeight < 0 || textureWeight > 1)
            throw new InvalidOperationException("textureWeight must be within 0..1.");
        var zEpsilon = node.GetDouble("zEpsilon", 1.0);
        if (!double.IsFinite(zEpsilon) || zEpsilon < 1e-3 || zEpsilon > 1000)
            throw new InvalidOperationException("zEpsilon must be within 0.001..1000.");
        var zScoreThreshold = node.GetDouble("zScoreThreshold", 3.0);
        if (!double.IsFinite(zScoreThreshold) || zScoreThreshold <= 0 || zScoreThreshold > 100)
            throw new InvalidOperationException("zScoreThreshold must be within (0, 100].");
        var validationPackagePath = node.GetString("validationPackagePath", string.Empty).Trim();
        var validationMaxFpr = node.GetDouble("validationMaxFalsePositiveRate", 0.05);
        if (!double.IsFinite(validationMaxFpr) || validationMaxFpr < 0 || validationMaxFpr > 1)
            throw new InvalidOperationException("validationMaxFalsePositiveRate must be within 0..1.");

        var settings = new ReferenceCompareSettings(
            threshold, minArea, maxArea, registrationTolerance, subpixelRegistration,
            maxRegistrationError, compensation, robustCompensation, maxReferenceDisplacement, polarity,
            openSize, closeSize, variationK, variationWindow, majorArea, criticalArea,
            registrationMode, minRegistrationQuality, minOverlapRatio, twoStageRegistration,
            normalization, gamma, normalizationWindow, saturationThreshold, compareMode,
            weakThreshold, strongThreshold, fillHoles, mergeDistancePx, minDefectLength,
            edgeMarginPx, criticalThreshold, criticalRegionWeight, guardBandRatio,
            referenceAggregation, referenceVersion, maxReferenceSaturatedRatio,
            partitionGrid, maxDeformationPx,
            rejectOutlierSamples, outlierSampleZThreshold, textureModelEnabled, textureWeight, zEpsilon, zScoreThreshold);

        return new ParsedReferenceCompareConfig(
            settings, productModel, recipeId, recipeVersion, requireValidReference,
            referenceValidationMode, referenceMetadata, validationPackagePath, validationMaxFpr);
    }

    public static ReferenceMetadataValidation ValidateReferenceMetadata(
        VisionImage source, List<VisionImage> references, string mode,
        string productModel, string recipeId, string recipeVersion, string referenceVersion,
        string cameraSerial, string calibrationVersion, double exposureUs, double exposureToleranceUs)
    {
        var invalid = new List<string>();
        var warnings = new List<string>();
        if (mode == "off" || references.Count == 0)
            return new(invalid, warnings);

        var expectedProduct = string.IsNullOrWhiteSpace(productModel) ? null : productModel.Trim();
        var expectedRecipeId = string.IsNullOrWhiteSpace(recipeId) ? null : recipeId.Trim();
        var expectedRecipeVersion = string.IsNullOrWhiteSpace(recipeVersion) ? null : recipeVersion.Trim();
        var expectedReferenceVersion = string.IsNullOrWhiteSpace(referenceVersion) ? null : referenceVersion.Trim();
        var expectedCamera = !string.IsNullOrWhiteSpace(cameraSerial)
            ? cameraSerial.Trim()
            : MetaLookup(source.Metadata, "cameraSerial", "cameraSerialNumber", "cameraId");
        var expectedCalibration = !string.IsNullOrWhiteSpace(calibrationVersion)
            ? calibrationVersion.Trim()
            : MetaLookup(source.Metadata, "calibrationVersion");
        double? expectedExposure = exposureUs > 0 ? exposureUs : null;
        if (expectedExposure is null && MetaLookup(source.Metadata, "exposureUs") is { } sourceExposure &&
            double.TryParse(sourceExposure, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSourceExposure))
            expectedExposure = parsedSourceExposure;

        for (var index = 0; index < references.Count; index++)
        {
            var meta = references[index].Metadata;
            if (meta.Count == 0) continue;
            var label = $"reference{index + 1}";

            void Report(bool block, string message)
            {
                if (mode == "warn") { warnings.Add(message); return; }
                if (block)
                    throw new InvalidOperationException($"defect.referenceCompare stage=reference-metadata-mismatch: {message}");
                invalid.Add(message);
            }

            void CompareText(string? expected, string key, bool block, params string[] aliases)
            {
                var actual = MetaLookup(meta, aliases);
                if (expected is null || actual is null || string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                    return;
                Report(block, $"{label}.{key}: expected '{expected}' but reference metadata has '{actual}'");
            }

            CompareText(expectedProduct, "productModel", block: true, "productModel");
            CompareText(expectedRecipeId, "recipeId", block: true, "recipeId");
            CompareText(expectedRecipeVersion, "recipeVersion", block: true, "recipeVersion");
            CompareText(expectedReferenceVersion, "referenceVersion", block: false, "referenceVersion");
            CompareText(expectedCamera, "cameraSerial", block: false, "cameraSerial", "cameraSerialNumber", "cameraId");
            CompareText(expectedCalibration, "calibrationVersion", block: false, "calibrationVersion");

            if (expectedExposure is not null && MetaLookup(meta, "exposureUs") is { } exposureText &&
                double.TryParse(exposureText, NumberStyles.Float, CultureInfo.InvariantCulture, out var actualExposure))
            {
                var tolerance = exposureToleranceUs > 0 ? exposureToleranceUs : Math.Max(1.0, expectedExposure.Value * 0.05);
                if (Math.Abs(actualExposure - expectedExposure.Value) > tolerance)
                    Report(false, $"{label}.exposureUs: expected {expectedExposure.Value:0.###}±{tolerance:0.###} but reference metadata has {actualExposure:0.###}");
            }

            var metaWidth = MetaLookup(meta, "width");
            var metaHeight = MetaLookup(meta, "height");
            if (int.TryParse(metaWidth, out var mw) && int.TryParse(metaHeight, out var mh) &&
                (mw != source.Width || mh != source.Height))
            {
                var message = $"{label}.resolution: reference metadata {mw}x{mh} differs from live {source.Width}x{source.Height}";
                if (mode == "warn") warnings.Add(message);
                else throw new InvalidOperationException($"defect.referenceCompare stage=reference-resolution-mismatch: {message}");
            }
        }
        return new(invalid, warnings);
    }

    private static string? MetaLookup(IReadOnlyDictionary<string, string> meta, params string[] keys)
    {
        foreach (var key in keys)
            if (meta.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value.Trim();
        return null;
    }

    private static void SameChannels(VisionImage a, VisionImage b)
    {
        if (a.Mat.Channels() != b.Mat.Channels())
            throw new InvalidOperationException("Image and reference channel counts must match.");
    }
}
