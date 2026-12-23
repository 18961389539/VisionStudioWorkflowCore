using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using System.Globalization;
using System.Text.Json;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed partial class ReferenceCompareNode : IVisionNodeExecutor
{
    public string Type => "defect.referenceCompare";
    internal sealed record Settings(
        double Threshold, double MinArea, double MaxArea, int RegistrationTolerance, bool SubpixelRegistration,
        double MaxRegistrationError, string Compensation, bool RobustCompensation, double MaxReferenceDisplacement,
        string Polarity, int OpenSize, int CloseSize, double VariationK, int VariationWindow,
        double MajorArea, double CriticalArea, string RegistrationMode, double MinRegistrationQuality,
        double MinOverlapRatio, bool TwoStageRegistration, string Normalization, double Gamma, int NormalizationWindow,
        double SaturationThreshold, string CompareMode, double WeakThreshold, double StrongThreshold,
        bool FillHoles, int MergeDistancePx, double MinDefectLength, int EdgeMarginPx, double CriticalThreshold,
        double CriticalRegionWeight, double GuardBandRatio, string ReferenceAggregation, string ReferenceVersion,
        double MaxReferenceSaturatedRatio, int PartitionGrid = 0, double MaxDeformationPx = 0,
        bool RejectOutlierSamples = false, double OutlierSampleZThreshold = 3.0,
        bool TextureModelEnabled = false, double TextureWeight = 0.3,
        double ZEpsilon = 1.0, double ZScoreThreshold = 3.0);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var (source, scoped) = RegionNodeHelpers.Source(context);

        // ---- reference sources (ports or external package) ----
        var packagePath = node.GetString("packagePath", string.Empty).Trim();
        var maxReferenceImages = node.GetInt("maxReferenceImages", 16);
        if (maxReferenceImages is < 1 or > 256) throw new InvalidOperationException("maxReferenceImages must be within 1..256.");
        var maxReferencePixels = node.GetDouble("maxReferencePixels", 200_000_000);
        if (!double.IsFinite(maxReferencePixels) || maxReferencePixels is < 1_000_000 or > 2_000_000_000)
            throw new InvalidOperationException("maxReferencePixels must be within 1000000..2000000000.");
        VisionImage reference;
        var referenceSamples = new List<VisionImage>();
        var ownedSamples = new List<VisionImage>();
        if (context.TryGetValue("reference", out _))
        {
            reference = context.Require<VisionImage>("reference");
            DefectNodeHelpers.SameSize(source, reference); DefectNodeHelpers.SameGrayDepth(source, reference); SameChannels(source, reference);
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
                    DefectNodeHelpers.SameSize(source, img); DefectNodeHelpers.SameGrayDepth(source, img); SameChannels(source, img);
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
            DefectNodeHelpers.SameSize(source, reference); DefectNodeHelpers.SameGrayDepth(source, reference); SameChannels(source, reference);
            referenceSamples.Add(reference);
        }
        for (var sampleIndex = 2; sampleIndex <= 5; sampleIndex++)
        {
            if (!context.TryGetValue($"reference{sampleIndex}", out var referenceValue)) continue;
            var sample = referenceValue.Require<VisionImage>($"reference{sampleIndex}");
            DefectNodeHelpers.SameSize(source, sample); DefectNodeHelpers.SameGrayDepth(source, sample); SameChannels(source, sample);
            referenceSamples.Add(sample);
        }
        if (referenceSamples.Count > maxReferenceImages)
            throw new InvalidOperationException($"defect.referenceCompare stage=reference-count-budget: referenceCount={referenceSamples.Count}, maxReferenceImages={maxReferenceImages}.");
        var totalReferencePixels = (long)source.Width * source.Height * referenceSamples.Count;
        if (totalReferencePixels > maxReferencePixels)
            throw new InvalidOperationException($"defect.referenceCompare stage=reference-pixel-budget: references={referenceSamples.Count}, pixelsPerReference={source.Width}x{source.Height}, totalReferencePixels={totalReferencePixels}, maxReferencePixels={(long)maxReferencePixels}.");

        // ---- settings (existing defaults preserved) ----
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
        if (mergeDistancePx is < 0 or > 100) throw new InvalidOperationException("mergeDistancePx must be within 0..100.");
        var minDefectLength = node.GetDouble("minLength", 0);
        if (!double.IsFinite(minDefectLength) || minDefectLength is < 0 or > 100000)
            throw new InvalidOperationException("minLength must be within 0..100000 (0 disables).");
        var edgeMarginPx = node.GetInt("edgeMarginPx", 0);
        if (edgeMarginPx is < 0 or > 1000) throw new InvalidOperationException("edgeMarginPx must be within 0..1000.");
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
        var singleReferenceWarning = referenceSamples.Count < 2
            ? "single-reference: normal part-to-part variation may be misread as defects; prefer 2+ good references (mean/median/minDiff)."
            : null;
        if (requireValidReference && referenceSamples.Count == 0)
            throw new InvalidOperationException("defect.referenceCompare requireValidReference: no valid reference image is available.");
        var maxReferenceSaturatedRatio = node.GetDouble("maxReferenceSaturatedRatio", 1);
        if (!double.IsFinite(maxReferenceSaturatedRatio) || maxReferenceSaturatedRatio is < 0 or > 1)
            throw new InvalidOperationException("maxReferenceSaturatedRatio must be within 0..1.");

        // 参考图生命周期校验：元数据（型号/配方/相机/标定/曝光/分辨率）与声明或当前检测图比对。
        // strict：阻断项抛异常、复核项令参考图失效（最终 verdict 不会 pass）；warn：仅记录；off：跳过。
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
        var referenceMetadata = ValidateReferenceMetadata(source, referenceSamples, referenceValidationMode,
            productModel, recipeId, recipeVersion, referenceVersion, cameraSerial, calibrationVersion, exposureUs, exposureToleranceUs);

        var partitionGrid = node.GetInt("partitionGrid", 1);
        if (partitionGrid is < 1 or > 4) throw new InvalidOperationException("partitionGrid must be within 1..4.");
        var maxDeformationPx = node.GetDouble("maxDeformationPx", 2);
        if (!double.IsFinite(maxDeformationPx) || maxDeformationPx is < 0 or > 8)
            throw new InvalidOperationException("maxDeformationPx must be within 0..8.");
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

        var settings = new Settings(threshold, minArea, maxArea, registrationTolerance, subpixelRegistration,
            maxRegistrationError, compensation, robustCompensation, maxReferenceDisplacement, polarity, openSize, closeSize,
            variationK, variationWindow, majorArea, criticalArea, registrationMode, minRegistrationQuality, minOverlapRatio,
            twoStageRegistration, normalization, gamma, normalizationWindow, saturationThreshold, compareMode,
            weakThreshold, strongThreshold, fillHoles, mergeDistancePx, minDefectLength, edgeMarginPx, criticalThreshold,
            criticalRegionWeight, guardBandRatio, referenceAggregation, referenceVersion, maxReferenceSaturatedRatio,
            partitionGrid, maxDeformationPx, rejectOutlierSamples, outlierSampleZThreshold, textureModelEnabled, textureWeight,
            zEpsilon, zScoreThreshold);

        try
        {
            using var image = DefectNodeHelpers.Gray(source, true);
            using var domain = DefectNodeHelpers.Domain(image, source.Width, source.Height, scoped, context);
            using var domainMaskImage = domain.RegionToBin(255, 0, source.Width, source.Height);
            using var domainMaskMat = JLVisionImages.ToMat(domainMaskImage);
            domainMaskMat.GetArray(out byte[] domainMask);
            var width = source.Width; var height = source.Height;
            var criticalMask = ReadMask(context, "criticalRegion", width, height, cancellationToken);
            var excludeMask = ReadMask(context, "excludeRegion", width, height, cancellationToken);
            var effectiveDomainMask = new byte[width * height];
            long effectiveDomainCount = 0;
            for (var i = 0; i < effectiveDomainMask.Length; i++)
            {
                var inside = domainMask[i] != 0 && (excludeMask is null || excludeMask[i] == 0);
                effectiveDomainMask[i] = inside ? (byte)255 : (byte)0;
                if (inside) effectiveDomainCount++;
            }
            var sourceValues = GrayValues(image);
            var maxValue = ResolveMaxValue(source, sourceValues, referenceSamples);
            var model = BuildReferenceModel(sourceValues, width, height, referenceSamples, domainMask, effectiveDomainMask, settings, maxValue, cancellationToken);

            // ---- reference validity and saturation masking ----
            var saturationLevel = ResolveSaturationLevel(settings.SaturationThreshold, source.Mat);
            long referenceSaturated = 0;
            var saturatedMask = new byte[width * height];
            long sourceSaturated = 0;
            for (var i = 0; i < saturatedMask.Length; i++)
            {
                if (effectiveDomainMask[i] == 0) continue;
                var refSat = model.Values[i] >= saturationLevel;
                var srcSat = sourceValues[i] >= saturationLevel;
                if (refSat) referenceSaturated++;
                if (srcSat) sourceSaturated++;
                if (srcSat || refSat) saturatedMask[i] = 255;
            }
            var referenceSaturatedRatio = effectiveDomainCount > 0 ? (double)referenceSaturated / effectiveDomainCount : 0;
            var sourceSaturatedRatio = effectiveDomainCount > 0 ? (double)sourceSaturated / effectiveDomainCount : 0;
            var referenceIssues = new List<string>();
            var referenceWarnings = new List<string>(referenceMetadata.Warnings);
            if (referenceSaturatedRatio > settings.MaxReferenceSaturatedRatio)
            {
                referenceIssues.Add("reference-overexposed");
                throw new InvalidOperationException($"defect.referenceCompare reference saturation ratio {referenceSaturatedRatio:F4} exceeds maxReferenceSaturatedRatio {settings.MaxReferenceSaturatedRatio:F4}.");
            }
            if (referenceSaturatedRatio >= 0.5) referenceIssues.Add("reference-overexposed-warning");
            if (sourceSaturatedRatio >= 0.5) referenceIssues.Add("source-overexposed-warning");
            if (effectiveDomainCount == 0) referenceIssues.Add("empty-inspection-domain");
            referenceIssues.AddRange(referenceMetadata.InvalidIssues);
            var referenceValid = referenceIssues.Count == 0;
            if (requireValidReference && !referenceValid)
                throw new InvalidOperationException($"defect.referenceCompare requireValidReference: reference is invalid ({string.Join(',', referenceIssues)}); refusing to emit a potentially-passing result.");

            // ---- normalization + difference map + thresholds ----
            var normalizedSource = sourceValues;
            var normalizedReference = model.Values;
            ReferenceCompareOperations.Normalize(ref normalizedSource, ref normalizedReference, width, height,
                effectiveDomainMask, settings.Normalization, settings.Gamma, settings.NormalizationWindow, maxValue, cancellationToken);
            var differenceMap = settings.CompareMode == "zscore"
                ? ReferenceCompareOperations.DifferenceMap(normalizedSource, normalizedReference, width, height,
                    "absoluteDifference", settings.Polarity, effectiveDomainMask, settings.VariationWindow, maxValue, cancellationToken)
                : ReferenceCompareOperations.DifferenceMap(normalizedSource, normalizedReference, width, height,
                    settings.CompareMode, settings.Polarity, effectiveDomainMask, settings.VariationWindow, maxValue, cancellationToken);
            var variation = settings.VariationK > 0 || settings.CompareMode == "zscore"
                ? model.StdDev ?? ReferenceAlignment.LocalStdDev(normalizedReference, width, height, settings.VariationWindow, cancellationToken)
                : null;
            var (zMap, maxZScore, meanZScore) = ComputeZScoreMap(
                normalizedSource, normalizedReference, variation, effectiveDomainMask, width, height,
                settings.ZEpsilon, model.TextureMean, model.TextureStd, settings.TextureModelEnabled ? settings.TextureWeight : 0d);
            var strong = settings.StrongThreshold > 0 ? settings.StrongThreshold : settings.Threshold;
            var weak = settings.WeakThreshold > 0 ? settings.WeakThreshold : settings.Threshold;
            if (weak > strong) weak = strong;
            var maskBytes = settings.CompareMode == "zscore"
                ? ReferenceCompareOperations.BuildMask(width, height, zMap, null,
                    effectiveDomainMask, null, saturatedMask, criticalMask, settings.ZScoreThreshold * 0.7, settings.ZScoreThreshold,
                    0d, settings.ZScoreThreshold, cancellationToken)
                : ReferenceCompareOperations.BuildMask(width, height, differenceMap, variation,
                    effectiveDomainMask, null, saturatedMask, criticalMask, weak, strong, settings.VariationK,
                    settings.CriticalThreshold, cancellationToken);
            var registrationUncertain = model.Status == "failed"
                || (settings.MinRegistrationQuality > 0 && model.Quality < settings.MinRegistrationQuality)
                || (settings.MinOverlapRatio > 0 && model.OverlapRatio < settings.MinOverlapRatio);
            if (registrationUncertain) Array.Clear(maskBytes);

            using var maskMat = new Mat(height, width, MatType.CV_8UC1);
            maskMat.SetArray(maskBytes);
            ApplyMaskPostOperations(maskMat, settings, cancellationToken);
            using var maskImage = JLVisionImages.FromMat(maskMat);
            using var detected = maskImage.Threshold(1d, 255d);
            using var cleaned = Clean(detected, settings.OpenSize, settings.CloseSize);
            using var connected = cleaned.Connection();
            var upperArea = settings.MaxArea > 0 ? settings.MaxArea : Math.Max(settings.MinArea, (double)width * height);
            using var filtered = connected.SelectShape("area", "and", settings.MinArea, upperArea);
            var visionRegion = JLVisionRegions.FromNative(filtered, width, height, cancellationToken);
            if (settings.MergeDistancePx > 0)
                visionRegion = MergeRegionComponents(visionRegion, width, height, settings.MergeDistancePx);
            if (settings.MinDefectLength > 0)
            {
                var kept = new List<VisionRegionComponent>();
                foreach (var component in visionRegion.Components)
                {
                    var componentWidth = component.Runs.Max(run => run.EndColumn) - component.Runs.Min(run => run.StartColumn) + 1;
                    var componentHeight = component.Runs[^1].Row - component.Runs[0].Row + 1;
                    if (Math.Max(componentWidth, componentHeight) >= settings.MinDefectLength) kept.Add(component);
                }
                visionRegion = new VisionRegion(width, height, kept);
            }
            var result = RegionNodeHelpers.Result(visionRegion, cancellationToken);
            var report = BuildDefectReport(visionRegion, differenceMap, normalizedSource, normalizedReference,
                settings, criticalMask, maxValue, cancellationToken);
            var globalScore = ComputeGlobalScore(normalizedSource, normalizedReference, effectiveDomainMask, maxValue, cancellationToken);

            var registrationStatus = model.Status == "failed" ? "failed" : registrationUncertain ? "uncertain" : model.Status;
            var confirmed = report.Defects.Count(item => item.Status == "fail");
            var uncertainDefects = report.Defects.Count(item => item.Status == "uncertain");
            // 参考图无效（过曝/空域/元数据不一致）时绝不能判为 pass，统一降级为 uncertain。
            var verdict = registrationUncertain ? "uncertain"
                : !referenceValid ? "uncertain"
                : confirmed > 0 ? "fail"
                : uncertainDefects > 0 ? "uncertain" : "pass";
            var reason = registrationUncertain ? (model.Status == "failed" ? "registration-failed" : "registration-quality-below-threshold")
                : !referenceValid ? $"reference-invalid:{string.Join(',', referenceIssues)}"
                : confirmed > 0 ? $"confirmed-defects:{confirmed}"
                : uncertainDefects > 0 ? $"uncertain-defects:{uncertainDefects}" : "no-defect";
            var referenceRegistrationsJson = JsonSerializer.Serialize(model.Registrations);
            var defectsJson = JsonSerializer.Serialize(report.Defects.Select(ToDefectJson));
            var transformJson = JsonSerializer.Serialize(new
            {
                mode = settings.RegistrationMode,
                matrix = model.Transform,
                shiftX = Math.Round(model.ShiftX, 4),
                shiftY = Math.Round(model.ShiftY, 4),
                rotationDeg = Math.Round(model.RotationDeg, 4),
                scale = Math.Round(model.Scale, 6),
                quality = Math.Round(model.Quality, 6),
                overlapRatio = Math.Round(model.OverlapRatio, 6),
                inlierCount = model.InlierCount,
                status = registrationStatus
            });
            var evidenceJson = JsonSerializer.Serialize(new
            {
                algorithmVersion = "reference-compare-v2",
                referenceVersion = settings.ReferenceVersion,
                referenceSampleCount = referenceSamples.Count,
                referenceAggregation = settings.ReferenceAggregation,
                referenceContribution = model.ReferenceContribution,
                minDiffConsistency = model.MinDiffConsistency is null ? (double?)null : Math.Round(model.MinDiffConsistency.Value, 6),
                registration = new
                {
                    mode = settings.RegistrationMode,
                    tolerance = settings.RegistrationTolerance,
                    quality = Math.Round(model.Quality, 6),
                    overlapRatio = Math.Round(model.OverlapRatio, 6),
                    inlierCount = model.InlierCount,
                    status = registrationStatus,
                    transform = model.Transform,
                    twoStageApplied = model.TwoStageApplied,
                    maskedPixels = model.MaskedPixels, partitionGrid = settings.PartitionGrid, deformationMagnitude = Math.Round(model.DeformationMagnitude, 4)
                },
                normalization = CanonicalNormalization(settings.Normalization),
                gamma = settings.Gamma,
                compareMode = CanonicalCompareMode(settings.CompareMode),
                polarity = settings.Polarity,
                threshold = settings.Threshold,
                weakThreshold = weak,
                strongThreshold = strong,
                criticalThreshold = settings.CriticalThreshold,
                criticalRegionWeight = settings.CriticalRegionWeight,
                variationK = settings.VariationK,
                variationWindow = settings.VariationWindow,
                morphologyOpen = settings.OpenSize,
                morphologyClose = settings.CloseSize,
                fillHoles = settings.FillHoles,
                mergeDistancePx = settings.MergeDistancePx,
                minDefectLength = settings.MinDefectLength,
                edgeMarginPx = settings.EdgeMarginPx,
                guardBandRatio = settings.GuardBandRatio,
                referenceValid,
                referenceIssues,
                referenceWarnings,
                referenceValidationMode,
                referenceSaturatedRatio = Math.Round(referenceSaturatedRatio, 6),
                sourceSaturatedRatio = Math.Round(sourceSaturatedRatio, 6),
                globalScore = Math.Round(globalScore, 6),
                defectCount = report.Defects.Count,
                verdict,
                reason,
                parameters = settings
            });

            using var overlayMat = BuildReferenceOverlay(source.Mat, visionRegion, report.Defects, model, settings, criticalMask, width, height);
            using var diffImageMat = BuildDifferenceImage(differenceMap, width, height, maxValue, settings.Threshold);
            using var heatmapMat = BuildAnomalyHeatmap(zMap, width, height, Math.Max(settings.ZScoreThreshold * 2.0, maxZScore));
            var (modelVersion, modelHash, modelManifestJson) = BuildModelManifest(
                settings.ReferenceVersion, settings.ReferenceAggregation, width, height,
                referenceSamples.Count, model.AcceptedTrainingSamples, model.RejectedTrainingSamples,
                model.Values, model.StdDev);
            var validation = EvaluateValidationSet(
                validationPackagePath, width, height, model.Values, model.StdDev,
                effectiveDomainMask, settings.ZEpsilon, settings.ZScoreThreshold,
                model.TextureMean, model.TextureStd, settings.TextureModelEnabled ? settings.TextureWeight : 0d,
                validationMaxFpr, cancellationToken);
            using var alignedReferenceMat = new Mat(height, width, MatType.CV_32FC1);
            alignedReferenceMat.SetArray(model.Values);
            var outputs = new Dictionary<string, VisionValue>(result.Outputs)
            {
                ["defects"] = VisionValue.String(defectsJson),
                ["referenceRegistrationsJson"] = VisionValue.String(referenceRegistrationsJson),
                ["maxDefectArea"] = VisionValue.Double(report.MaxDefectArea),
                ["referenceSampleCount"] = VisionValue.Integer(referenceSamples.Count),
                ["acceptedTrainingSamples"] = VisionValue.Integer(model.AcceptedTrainingSamples),
                ["rejectedTrainingSamples"] = VisionValue.Integer(model.RejectedTrainingSamples),
                ["rejectedSampleIndicesJson"] = VisionValue.String(JsonSerializer.Serialize(model.RejectedSampleIndices)),
                ["maxZScore"] = VisionValue.Double(maxZScore),
                ["meanZScore"] = VisionValue.Double(meanZScore),
                ["anomalyHeatmap"] = VisionValue.Image(VisionImage.Own(heatmapMat.Clone())),
                ["modelVersion"] = VisionValue.String(modelVersion),
                ["modelHash"] = VisionValue.String(modelHash),
                ["modelManifestJson"] = VisionValue.String(modelManifestJson),
                ["validationSampleCount"] = VisionValue.Integer(validation.Count),
                ["validationFalsePositiveRate"] = VisionValue.Double(validation.Fpr),
                ["validationMaxZScore"] = VisionValue.Double(validation.MaxZ),
                ["validationMeanZScore"] = VisionValue.Double(validation.MeanZ),
                ["validationPass"] = VisionValue.Boolean(validation.Pass),
                ["validationReportJson"] = VisionValue.String(validation.ReportJson),
                ["minValidReferenceCount"] = VisionValue.Integer(model.MinValidReferenceCount),
                ["maxValidReferenceCount"] = VisionValue.Integer(model.MaxValidReferenceCount),
                ["pixelsWithFewerReferences"] = VisionValue.Integer(model.PixelsWithFewerReferences),
                ["grade"] = VisionValue.String(report.Grade),
                ["registrationQuality"] = VisionValue.Double(model.Quality),
                ["registrationStatus"] = VisionValue.String(registrationStatus),
                ["overlapRatio"] = VisionValue.Double(model.OverlapRatio),
                ["inlierCount"] = VisionValue.Integer(model.InlierCount),
                ["rotationDeg"] = VisionValue.Double(model.RotationDeg),
                ["scale"] = VisionValue.Double(model.Scale),
                ["transformJson"] = VisionValue.String(transformJson),
                ["registrationError"] = VisionValue.Double(model.SourceRegistrationError ?? 0),
                ["deformationMagnitude"] = VisionValue.Double(model.DeformationMagnitude),
                ["globalScore"] = VisionValue.Double(globalScore),
                ["similarity"] = VisionValue.Double(globalScore),
                ["referenceCount"] = VisionValue.Integer(referenceSamples.Count),
                ["totalDefectArea"] = VisionValue.Double(report.TotalDefectArea),
                ["maxDefectScore"] = VisionValue.Double(report.MaxDefectScore),
                ["worstDefectId"] = VisionValue.Integer(report.WorstDefectId),
                ["verdict"] = VisionValue.String(verdict),
                ["qualityPassed"] = VisionValue.Boolean(verdict == "pass"),
                ["pass"] = VisionValue.Boolean(verdict == "pass"),
                ["reason"] = VisionValue.String(reason),
                ["saturatedRatio"] = VisionValue.Double(Math.Max(sourceSaturatedRatio, referenceSaturatedRatio)),
                ["referenceValid"] = VisionValue.Boolean(referenceValid),
                ["referenceIssues"] = VisionValue.String(JsonSerializer.Serialize(referenceIssues)),
                ["referenceWarnings"] = VisionValue.String(JsonSerializer.Serialize(referenceWarnings)),
                ["referenceValidationMode"] = VisionValue.String(referenceValidationMode),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlayMat.Clone())),
                ["differenceImage"] = VisionValue.Image(VisionImage.Own(diffImageMat.Clone())),
                ["alignedReference"] = VisionValue.Image(VisionImage.Own(alignedReferenceMat.Clone())),
                ["evidence"] = VisionValue.String(evidenceJson)
            };
            if (settings.ReferenceAggregation == "minDiff" && model.MinDiffIndex is not null)
            {
                var indexValues = new float[width * height];
                for (var i = 0; i < indexValues.Length; i++) indexValues[i] = model.MinDiffIndex[i];
                using var indexMat = new Mat(height, width, MatType.CV_32FC1);
                indexMat.SetArray(indexValues);
                outputs["minDiffReferenceIndex"] = VisionValue.Image(VisionImage.Own(indexMat.Clone()));
            }
            if (settings.ReferenceAggregation == "minDiff" && model.ReferenceContribution is not null)
            {
                outputs["referenceContribution"] = VisionValue.String(JsonSerializer.Serialize(new
                {
                    shares = model.ReferenceContribution.Select(share => Math.Round(share, 6)).ToArray(),
                    consistency = Math.Round(model.MinDiffConsistency ?? 0, 6)
                }));
            }
            var summary = new Dictionary<string, object?>(result.Summary)
            {
                ["threshold"] = threshold, ["minArea"] = minArea, ["maxArea"] = maxArea, ["polarity"] = polarity,
                ["registrationTolerance"] = registrationTolerance, ["subpixelRegistration"] = subpixelRegistration,
                ["shiftX"] = Math.Round(model.ShiftX, 4), ["shiftY"] = Math.Round(model.ShiftY, 4),
                ["registrationMeanAbsoluteDifference"] = model.SourceRegistrationError,
                ["registrationMode"] = settings.RegistrationMode,
                ["registrationQuality"] = Math.Round(model.Quality, 6),
                ["registrationStatus"] = registrationStatus,
                ["overlapRatio"] = Math.Round(model.OverlapRatio, 6),
                ["inlierCount"] = model.InlierCount,
                ["rotationDeg"] = Math.Round(model.RotationDeg, 4),
                ["scale"] = Math.Round(model.Scale, 6),
                ["transformJson"] = transformJson,
                ["twoStageRegistration"] = settings.TwoStageRegistration,
                ["twoStageRegistrationApplied"] = model.TwoStageApplied,
                ["twoStageMaskedPixels"] = model.MaskedPixels,
                ["normalization"] = CanonicalNormalization(settings.Normalization), ["gamma"] = settings.Gamma,
                ["normalizationWindow"] = settings.NormalizationWindow,
                ["compareMode"] = CanonicalCompareMode(settings.CompareMode),
                ["weakThreshold"] = weak, ["strongThreshold"] = strong,
                ["criticalThreshold"] = settings.CriticalThreshold, ["criticalRegionWeight"] = settings.CriticalRegionWeight,
                ["guardBandRatio"] = settings.GuardBandRatio,
                ["fillHoles"] = settings.FillHoles, ["mergeDistancePx"] = settings.MergeDistancePx,
                ["minDefectLength"] = settings.MinDefectLength, ["edgeMarginPx"] = settings.EdgeMarginPx,
                ["referenceAggregation"] = settings.ReferenceAggregation,
                ["referenceVersion"] = settings.ReferenceVersion,
                ["productModel"] = productModel,
                ["recipeId"] = recipeId,
                ["recipeVersion"] = recipeVersion,
                ["singleReferenceWarning"] = singleReferenceWarning,
                ["referenceValid"] = referenceValid, ["referenceIssues"] = referenceIssues,
                ["referenceWarnings"] = referenceWarnings, ["referenceValidationMode"] = referenceValidationMode,
                ["referenceSaturatedRatio"] = Math.Round(referenceSaturatedRatio, 6),
                ["sourceSaturatedRatio"] = Math.Round(sourceSaturatedRatio, 6),
                ["saturatedRatio"] = Math.Round(Math.Max(sourceSaturatedRatio, referenceSaturatedRatio), 6),
                ["globalScore"] = Math.Round(globalScore, 6),
                ["verdict"] = verdict, ["reason"] = reason,
                ["qualityPassed"] = verdict == "pass", ["pass"] = verdict == "pass",
                ["registrationError"] = model.SourceRegistrationError,
                ["deformationMagnitude"] = Math.Round(model.DeformationMagnitude, 4),
                ["partitionGrid"] = settings.PartitionGrid,
                ["referenceSampleCount"] = referenceSamples.Count,
                ["minValidReferenceCount"] = model.MinValidReferenceCount,
                ["maxValidReferenceCount"] = model.MaxValidReferenceCount,
                ["pixelsWithFewerReferences"] = model.PixelsWithFewerReferences,
                ["maxReferenceImages"] = maxReferenceImages,
                ["maxReferencePixels"] = (long)maxReferencePixels,
                ["referenceSampleAlignmentErrors"] = model.AlignmentErrors,
                ["referenceRegistrationsJson"] = referenceRegistrationsJson,
                ["maxReferenceDisplacementPx"] = maxReferenceDisplacement,
                ["compensation"] = compensation, ["robustCompensation"] = robustCompensation,
                ["illuminationFitContract"] = robustCompensation ? "iterative-residual-trimming; defect outliers excluded" : "least-squares-all-valid-domain-pixels",
                ["gain"] = Math.Round(model.Gain, 6), ["offset"] = Math.Round(model.Offset, 4),
                ["morphologyOpen"] = openSize, ["morphologyClose"] = closeSize,
                ["variationK"] = variationK, ["variationWindow"] = variationWindow,
                ["grade"] = report.Grade, ["maxDefectArea"] = report.MaxDefectArea,
                ["maxDefectScore"] = report.MaxDefectScore, ["worstDefectId"] = report.WorstDefectId,
                ["totalDefectArea"] = report.TotalDefectArea, ["defectCount"] = report.Defects.Count,
                ["defectClassCounts"] = report.ClassCounts,
                ["algorithmBackend"] = "hybrid",
                ["registrationSearchBackend"] = settings.RegistrationMode switch
                {
                    "translation" => "managed-mad",
                    "features" => "opencv-orb",
                    "edges" => "opencv-edge",
                    _ => "opencv-ecc"
                },
                ["registrationWarpBackend"] = settings.RegistrationMode == "translation" ? "jlvision-affine" : "opencv-warp",
                ["illuminationFitBackend"] = "managed-least-squares",
                ["illuminationApplyBackend"] = "jlvision-scaleimage",
                ["differenceBackend"] = settings.CompareMode == "absoluteDifference" ? "managed-domain-mask" : "managed-" + settings.CompareMode,
                ["variationModelBackend"] = variationK > 0
                    ? (referenceSamples.Count > 1 ? "managed-sample-stddev" : "managed-local-stddev")
                    : "off",
                ["honestGaps"] = "No JLVision domain-masked MAD shift search, soft-weighted NCC registration, or learned variation-model API; multi-sample std-dev and local-texture variation remain managed.",
                ["evidence"] = evidenceJson
            };
            if (settings.ReferenceAggregation == "minDiff" && model.ReferenceContribution is not null)
            {
                summary["referenceContribution"] = model.ReferenceContribution.Select(share => Math.Round(share, 6)).ToArray();
                summary["minDiffConsistency"] = model.MinDiffConsistency is null ? (double?)null : Math.Round(model.MinDiffConsistency.Value, 6);
            }
            return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
        }
        finally
        {
            foreach (var sample in ownedSamples) sample.Dispose();
        }
    }

    private static string CanonicalNormalization(string value) => value switch
    {
        "meanstd" => "meanStd",
        "histogrammatch" => "histogramMatch",
        "flatfield" => "flatField",
        _ => value
    };

    private static string CanonicalCompareMode(string value) => value switch
    {
        "absolutedifference" => "absoluteDifference",
        "squareddifference" => "squaredDifference",
        "normalizeddifference" => "normalizedDifference",
        "gradientdifference" => "gradientDifference",
        "structuraldifference" => "structuralDifference",
        "edgedifference" => "edgeDifference",
        "texturedifference" => "textureDifference",
        "zscore" => "zScore",
        _ => value
    };

    private static void SameChannels(VisionImage a, VisionImage b)
    {
        if (a.Mat.Channels() != b.Mat.Channels())
            throw new InvalidOperationException("Image and reference channel counts must match.");
    }

    private sealed record ReferenceMetadataValidation(List<string> InvalidIssues, List<string> Warnings);

    /// <summary>
    /// 参考图生命周期一致性校验：产品型号/配方版本不一致、分辨率变化 → 阻断生产；
    /// 参考图版本/相机序列号/标定版本/曝光变化 → 参考图失效（要求重新验证）。
    /// 仅比对“双方都提供了元数据”的项，未携带元数据的历史参考图不会被误判。
    /// </summary>
    private static ReferenceMetadataValidation ValidateReferenceMetadata(
        VisionImage source, List<VisionImage> references, string mode,
        string productModel, string recipeId, string recipeVersion, string referenceVersion,
        string cameraSerial, string calibrationVersion, double exposureUs, double exposureToleranceUs)
    {
        var invalid = new List<string>();
        var warnings = new List<string>();
        if (mode == "off" || references.Count == 0)
            return new(invalid, warnings);

        // 期望值：产品/配方/参考版本由节点声明；相机/标定/曝光优先取节点声明，其次取当前检测图元数据。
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

            // 曝光：数值比较，超出容差按 warn（warn 模式）或失效（strict 模式）处理。
            if (expectedExposure is not null && MetaLookup(meta, "exposureUs") is { } exposureText &&
                double.TryParse(exposureText, NumberStyles.Float, CultureInfo.InvariantCulture, out var actualExposure))
            {
                var tolerance = exposureToleranceUs > 0 ? exposureToleranceUs : Math.Max(1.0, expectedExposure.Value * 0.05);
                if (Math.Abs(actualExposure - expectedExposure.Value) > tolerance)
                    Report(false, $"{label}.exposureUs: expected {expectedExposure.Value:0.###}±{tolerance:0.###} but reference metadata has {actualExposure:0.###}");
            }

            // 分辨率：元数据记录了采集分辨率时，必须与当前检测图一致，否则阻断运行。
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

    private static byte[]? ReadMask(NodeExecutionContext context, string port, int width, int height, CancellationToken token)
    {
        if (!context.TryGetValue(port, out var value)) return null;
        var region = value.Require<VisionRegion>(port);
        if (region.Width != width || region.Height != height)
            throw new InvalidOperationException($"{port} region dimensions must match the image ({width}x{height}).");
        var mask = new byte[width * height];
        foreach (var component in region.Components)
        foreach (var run in component.Runs)
        {
            token.ThrowIfCancellationRequested();
            if ((uint)run.Row >= (uint)height) continue;
            for (var x = run.StartColumn; x <= run.EndColumn && x < width; x++)
                if (x >= 0) mask[run.Row * width + x] = 255;
        }
        return mask;
    }

    private static double ResolveMaxValue(VisionImage source, float[] sourceValues, List<VisionImage> referenceSamples)
    {
        if (source.Mat.Depth() == MatType.CV_8U) return 255;
        if (source.Mat.Depth() == MatType.CV_16U) return 65535;
        var max = 1.0;
        foreach (var value in sourceValues) if (double.IsFinite(value) && value > max) max = value;
        foreach (var sample in referenceSamples)
        {
            using var gray = DefectNodeHelpers.Gray(sample, true);
            foreach (var value in GrayValues(gray)) if (double.IsFinite(value) && value > max) max = value;
        }
        return max;
    }

    private static double ResolveSaturationLevel(double configured, Mat source)
    {
        if (configured > 0) return configured;
        if (source.Depth() == MatType.CV_8U) return 255;
        if (source.Depth() == MatType.CV_16U) return 65535;
        return double.MaxValue;
    }

    private static void ApplyMaskPostOperations(Mat mask, Settings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (settings.FillHoles)
        {
            ReferenceCompareOperations.FillHoles(mask);
        }
        if (settings.EdgeMarginPx > 0)
        {
            var marginX = Math.Min(settings.EdgeMarginPx, mask.Cols / 2);
            var marginY = Math.Min(settings.EdgeMarginPx, mask.Rows / 2);
            if (marginX > 0 || marginY > 0)
            {
                using var cleared = new Mat(mask.Size(), MatType.CV_8UC1, Scalar.All(0));
                var content = new Rect(marginX, marginY, mask.Cols - 2 * marginX, mask.Rows - 2 * marginY);
                using var source = new Mat(mask, content);
                using var target = new Mat(cleared, content);
                source.CopyTo(target);
                cleared.CopyTo(mask);
            }
        }
    }

    private static VisionRegion MergeRegionComponents(VisionRegion region, int width, int height, int distance)
    {
        var components = region.Components.ToList();
        if (components.Count <= 1) return region;
        var count = components.Count;
        var parent = Enumerable.Range(0, count).ToArray();
        int Find(int index) => parent[index] == index ? index : parent[index] = Find(parent[index]);
        var bounds = components.Select(component =>
        {
            var minX = component.Runs.Min(run => run.StartColumn);
            var maxX = component.Runs.Max(run => run.EndColumn);
            var minY = component.Runs[0].Row;
            var maxY = component.Runs[^1].Row;
            return (minX, maxX, minY, maxY);
        }).ToArray();
        for (var i = 0; i < count; i++)
        for (var j = i + 1; j < count; j++)
        {
            var dx = Math.Max(0, Math.Max(bounds[i].minX - bounds[j].maxX - 1, bounds[j].minX - bounds[i].maxX - 1));
            var dy = Math.Max(0, Math.Max(bounds[i].minY - bounds[j].maxY - 1, bounds[j].minY - bounds[i].maxY - 1));
            if (Math.Max(dx, dy) > distance) continue;
            var a = Find(i); var b = Find(j);
            if (a != b) parent[b] = a;
        }
        var groups = new Dictionary<int, List<VisionRegionRun>>();
        for (var i = 0; i < count; i++)
        {
            var root = Find(i);
            if (!groups.TryGetValue(root, out var runs)) { runs = []; groups[root] = runs; }
            runs.AddRange(components[i].Runs);
        }
        var merged = new List<VisionRegionComponent>();
        foreach (var runs in groups.Values)
        {
            var ordered = runs.OrderBy(run => run.Row).ThenBy(run => run.StartColumn).ToArray();
            merged.Add(new VisionRegionComponent(ordered));
        }
        return new VisionRegion(width, height, merged, region.CoordinateSystem, region.SchemaVersion, region.SourceRegionId);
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
