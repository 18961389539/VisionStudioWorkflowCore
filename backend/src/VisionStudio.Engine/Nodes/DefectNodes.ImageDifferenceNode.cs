using OpenCvSharp;
using VisionStudio.Algorithms;
using System.Text.Json;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class ImageDifferenceNode : IVisionNodeExecutor
{
    public string Type => "image.difference";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = context.Require<VisionImage>("image");
        var reference = context.Require<VisionImage>("reference");
        DefectNodeHelpers.SameSize(source, reference);
        var scale = node.GetDouble("scale", 1);
        if (!double.IsFinite(scale) || scale <= 0 || scale > 1000)
            throw new InvalidOperationException("Difference scale must be finite, greater than zero, and at most 1000.");
        var threshold = node.GetDouble("threshold", 0);
        if (!double.IsFinite(threshold) || threshold < 0)
            throw new InvalidOperationException("Difference threshold must be finite and non-negative.");
        var offset = node.GetDouble("offset", 0);
        if (!double.IsFinite(offset) || offset < -255 || offset > 255)
            throw new InvalidOperationException("Difference offset must be finite and in -255..255.");
        var outputType = (node.GetString("outputType", "real") ?? "real").Trim().ToLowerInvariant();
        if (outputType is not ("real" or "byte"))
            throw new InvalidOperationException("outputType must be real or byte.");
        var mode = (node.GetString("mode", node.GetString("diffMode", "absolute")) ?? "absolute").Trim().ToLowerInvariant();
        if (mode is not ("absolute" or "signed" or "normalized"))
            throw new InvalidOperationException("Difference mode must be absolute, signed, or normalized.");
        var valueDomain = node.GetString("valueDomain", "output") ?? "output";
        if (valueDomain is not ("raw" or "output"))
            throw new InvalidOperationException("valueDomain must be raw or output.");
        var brightnessAlign = node.GetBool("brightnessAlign", false);
        var morphOpen = node.GetInt("morphologyOpen", 0);
        var morphClose = node.GetInt("morphologyClose", 0);
        if (morphOpen is < 0 or > 15 || morphClose is < 0 or > 15)
            throw new InvalidOperationException("morphologyOpen/morphologyClose must be within 0..15.");
        var registrationTolerance = node.GetInt("registrationTolerance", 0);
        if (registrationTolerance is < 0 or > 25)
            throw new InvalidOperationException("registrationTolerance must be between 0 and 25 pixels.");
        var maxRegistrationError = node.GetDouble("maxRegistrationError", 0);
        if (!double.IsFinite(maxRegistrationError) || maxRegistrationError < 0 || maxRegistrationError > 65535)
            throw new InvalidOperationException("maxRegistrationError must be finite and between 0 and 65535.");
        var displacementTolerance = node.GetDouble("displacementTolerancePx", 0);
        if (!double.IsFinite(displacementTolerance) || displacementTolerance < 0 || displacementTolerance > 10)
            throw new InvalidOperationException("displacementTolerancePx must be within 0..10.");
        var subpixelRegistration = node.GetBool("subpixelRegistration", false);
        var maxRotationDeg = node.GetDouble("maxRotationDeg", 5);
        if (!double.IsFinite(maxRotationDeg) || maxRotationDeg is < 0 or > 45)
            throw new InvalidOperationException("image.difference maxRotationDeg must be finite in 0..45.");
        var minRegistrationQuality = node.GetDouble("minRegistrationQuality", 0);
        if (!double.IsFinite(minRegistrationQuality) || minRegistrationQuality is < 0 or > 1)
            throw new InvalidOperationException("image.difference minRegistrationQuality must be finite in 0..1.");
        var minRegistrationOverlap = node.GetDouble("minRegistrationOverlap", 0);
        if (!double.IsFinite(minRegistrationOverlap) || minRegistrationOverlap is < 0 or > 1)
            throw new InvalidOperationException("image.difference minRegistrationOverlap must be finite in 0..1.");
        var registrationModeRaw = (node.GetString("registrationMode", "auto") ?? "auto").Trim().ToLowerInvariant();
        var registrationMode = registrationModeRaw switch
        {
            "auto" => "auto",
            "none" or "off" or "disabled" => "none",
            "translation" => "translation",
            "subpixeltranslation" or "subpixel" => "subpixelTranslation",
            "phasecorrelation" or "phase" => "phaseCorrelation",
            "ecc" => "ecc",
            "rotation" or "euclidean" or "smallrotation" => "rotation",
            "affine" => "affine",
            _ => throw new InvalidOperationException($"image.difference registrationMode must be auto, none, translation, subpixelTranslation, phaseCorrelation, ecc, rotation or affine; got '{registrationModeRaw}'.")
        };
        string effectiveRegistrationMode;
        bool registrationEnabled;
        if (registrationMode == "auto")
        {
            registrationEnabled = registrationTolerance > 0;
            effectiveRegistrationMode = registrationEnabled ? (subpixelRegistration ? "subpixelTranslation" : "translation") : "none";
        }
        else if (registrationMode == "none")
        {
            registrationEnabled = false;
            effectiveRegistrationMode = "none";
        }
        else
        {
            registrationEnabled = true;
            effectiveRegistrationMode = registrationMode;
        }
        if (maxRegistrationError > 0 && !registrationEnabled)
            throw new InvalidOperationException("maxRegistrationError requires registrationTolerance greater than zero or an explicit registrationMode other than none.");

        var multiReferenceModeRaw = (node.GetString("multiReferenceMode", "mean") ?? "mean").Trim().ToLowerInvariant();
        var multiReferenceMode = multiReferenceModeRaw switch
        {
            "mean" or "average" => "mean",
            "median" => "median",
            "trimmedmean" or "trimmed" => "trimmedMean",
            _ => throw new InvalidOperationException("image.difference multiReferenceMode must be mean, median or trimmedMean.")
        };
        var rejectOutlierReferences = node.GetBool("rejectOutlierReferences", true);
        var referenceTrimRatio = node.GetDouble("referenceTrimRatio", 0.2);
        if (!double.IsFinite(referenceTrimRatio) || referenceTrimRatio is < 0 or > 0.49)
            throw new InvalidOperationException("image.difference referenceTrimRatio must be finite in 0..0.49.");
        var minValidReferences = ResultFileWriter.Integer(node, "minValidReferences", 1, 1, 5);
        var referenceAlignmentModeRaw = (node.GetString("referenceAlignmentMode", "subpixelTranslation") ?? "subpixelTranslation").Trim().ToLowerInvariant();
        var referenceAlignmentMode = referenceAlignmentModeRaw switch
        {
            "none" or "off" => "none",
            "translation" => "translation",
            "subpixeltranslation" or "subpixel" => "subpixelTranslation",
            "phasecorrelation" or "phase" => "phaseCorrelation",
            _ => throw new InvalidOperationException("image.difference referenceAlignmentMode must be none, translation, subpixelTranslation or phaseCorrelation.")
        };
        var referenceAlignmentTolerance = ResultFileWriter.Integer(node, "referenceAlignmentTolerance", 5, 0, 25);
        if (referenceAlignmentMode == "translation" && referenceAlignmentTolerance <= 0)
            throw new InvalidOperationException("image.difference referenceAlignmentMode=translation requires referenceAlignmentTolerance greater than zero.");
        var referenceOutlierThreshold = node.GetDouble("referenceOutlierThreshold", 0);
        if (!double.IsFinite(referenceOutlierThreshold) || referenceOutlierThreshold < 0 || referenceOutlierThreshold > 65535)
            throw new InvalidOperationException("image.difference referenceOutlierThreshold must be finite in 0..65535.");
        var referenceQualityMinStd = node.GetDouble("referenceQualityMinStd", 0);
        if (!double.IsFinite(referenceQualityMinStd) || referenceQualityMinStd < 0 || referenceQualityMinStd > 65535)
            throw new InvalidOperationException("image.difference referenceQualityMinStd must be finite in 0..65535.");
        var referenceQualityMaxSaturation = node.GetDouble("referenceQualityMaxSaturation", 0.98);
        if (!double.IsFinite(referenceQualityMaxSaturation) || referenceQualityMaxSaturation is < 0 or > 1)
            throw new InvalidOperationException("image.difference referenceQualityMaxSaturation must be finite in 0..1.");
        var referenceMats = new List<Mat>();
        Mat? imageMat = null;
        Mat? domainMask = null;
        Mat? valueFloatOwned = null;
        try
        {
            imageMat = ConvertGrayMat(source);
            referenceMats.Add(ConvertGrayMat(reference));
            foreach (var port in new[] { "reference2", "reference3", "reference4" })
            {
                if (!context.TryGetValue(port, out var val)) continue;
                var extra = val.Require<VisionImage>(port);
                DefectNodeHelpers.SameSize(source, extra);
                referenceMats.Add(ConvertGrayMat(extra));
            }
            if (minValidReferences > referenceMats.Count)
                throw new InvalidOperationException($"image.difference minValidReferences {minValidReferences} exceeds connected reference count {referenceMats.Count}.");

            VisionImage? maskInput = context.TryGetValue("mask", out var maskVal) && maskVal.Value is VisionImage mi ? mi : null;
            if (maskInput is not null)
            {
                if (maskInput.Width != source.Width || maskInput.Height != source.Height)
                    throw new InvalidOperationException("image.difference mask dimensions must match the input image size.");
                using var maskGray = RecognitionImageHelpers.ToGray8(maskInput.Mat);
                domainMask = ImageDifferenceAlgorithms.NormalizeMask(maskGray, source.Width, source.Height);
            }

            var saturationThreshold = source.Mat.Depth() == MatType.CV_16U ? 0.98 * 65535d : 250d;
            var referenceOptions = new ReferenceModelOptions(
                multiReferenceMode, rejectOutlierReferences, referenceTrimRatio, minValidReferences,
                referenceAlignmentMode, referenceAlignmentTolerance, referenceOutlierThreshold,
                referenceQualityMinStd, referenceQualityMaxSaturation, saturationThreshold);
            using var referenceModel = ImageDifferenceReferenceModel.Build(referenceMats, domainMask, referenceOptions, cancellationToken);
            var referenceQualityJson = BuildReferenceQualityJson(referenceModel, multiReferenceMode, rejectOutlierReferences,
                referenceTrimRatio, referenceAlignmentMode, referenceAlignmentTolerance, referenceOutlierThreshold,
                referenceQualityMinStd, referenceQualityMaxSaturation);

            using var brightnessAligned = brightnessAlign ? DefectNodeAlgorithms.AlignBrightness(imageMat, referenceModel.Background) : null;
            var modelBaseline = brightnessAligned ?? referenceModel.Background;
            Mat comparisonBackground = modelBaseline;
            double shiftX = 0, shiftY = 0, rotationDeg = 0, registrationScale = 1;
            double? registrationError = null;
            double registrationQuality = 0, registrationOverlapRatio = 0;
            long registrationValidPixels = 0;
            string registrationStatus = "not-requested";
            double[] registrationTransform = [1, 0, 0, 0, 1, 0];
            bool registrationApplied = false;
            using var registration = registrationEnabled
                ? ImageDifferenceRegistration.Register(imageMat, modelBaseline, domainMask,
                    effectiveRegistrationMode, registrationTolerance, subpixelRegistration, maxRotationDeg, cancellationToken)
                : null;
            if (registration is not null)
            {
                shiftX = registration.ShiftX; shiftY = registration.ShiftY;
                rotationDeg = registration.RotationDeg; registrationScale = registration.Scale;
                registrationError = registration.Error;
                registrationQuality = registration.Quality;
                registrationOverlapRatio = registration.OverlapRatio;
                registrationValidPixels = registration.ValidPixelCount;
                registrationStatus = registration.Status;
                registrationTransform = registration.Transform;
                if (maxRegistrationError > 0 && registrationError > maxRegistrationError)
                    throw new InvalidOperationException($"Image difference alignment error {registrationError:F3} exceeds maxRegistrationError {maxRegistrationError:F3}.");
                if (minRegistrationQuality > 0 && registrationQuality < minRegistrationQuality)
                    throw new InvalidOperationException($"Image difference registration quality {registrationQuality:F3} is below minRegistrationQuality {minRegistrationQuality:F3}.");
                if (minRegistrationOverlap > 0 && registrationOverlapRatio < minRegistrationOverlap)
                    throw new InvalidOperationException($"Image difference registration overlap ratio {registrationOverlapRatio:F3} is below minRegistrationOverlap {minRegistrationOverlap:F3}.");
                var treatAsIdentity = displacementTolerance > 0
                    && Math.Abs(shiftX) <= displacementTolerance && Math.Abs(shiftY) <= displacementTolerance
                    && Math.Abs(rotationDeg) < 1e-6 && Math.Abs(registrationScale - 1) < 1e-6;
                if (treatAsIdentity)
                {
                    shiftX = 0; shiftY = 0;
                    registrationApplied = false;
                    comparisonBackground = modelBaseline;
                }
                else
                {
                    registrationApplied = true;
                    comparisonBackground = registration.WarpedReference;
                }
            }

            using var beforeDifference = registrationEnabled
                ? ImageDifferenceAlgorithms.AbsDiff(imageMat, modelBaseline)
                : null;
            using var afterDifference = registrationEnabled
                ? ImageDifferenceAlgorithms.AbsDiff(imageMat, comparisonBackground)
                : null;
            double? meanAbsBefore = null, meanAbsAfter = null, differenceReduction = null;
            if (registrationEnabled)
            {
                meanAbsBefore = ImageDifferenceAlgorithms.MeanAbsoluteDifference(imageMat, modelBaseline, domainMask, cancellationToken).MeanAbsoluteDifference;
                meanAbsAfter = ImageDifferenceAlgorithms.MeanAbsoluteDifference(imageMat, comparisonBackground, domainMask, cancellationToken).MeanAbsoluteDifference;
                differenceReduction = meanAbsBefore.Value > 1e-9 ? 1 - meanAbsAfter.Value / meanAbsBefore.Value : 0;
            }
            using var rawDifference = ImageDifferenceAlgorithms.ComputeRawDifference(imageMat, comparisonBackground, mode);
            using var scaledDifference = ImageDifferenceAlgorithms.ScaleAndOffset(rawDifference, scale, offset);
            var rawStats = ImageDifferenceAlgorithms.Statistics(scaledDifference, cancellationToken);
            using var difference = ImageDifferenceAlgorithms.ConvertOutputType(scaledDifference, outputType);
            var stats = valueDomain == "raw" ? rawStats : ImageDifferenceAlgorithms.Statistics(difference, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            Mat valueFloat;
            if (valueDomain == "raw") valueFloat = scaledDifference;
            else if (outputType == "byte")
            {
                valueFloatOwned = ImageDifferenceAlgorithms.ToFloat32(difference);
                valueFloat = valueFloatOwned;
            }
            else valueFloat = difference;
            var maskStats = ImageDifferenceAlgorithms.ComputeMaskStatistics(
                valueFloat, domainMask, threshold, morphOpen, morphClose, cancellationToken);
            double? aboveFraction = threshold > 0 ? maskStats.RawChangedRatio : null;
            VisionRegion? changedRegion = threshold > 0
                ? ImageDifferenceMetrics.RegionFromMask(maskStats.ProcessedMask, source.Width, source.Height)
                : null;
            long changedPixels = maskStats.FilteredChangedPixelCount;

            var alignedReferenceMat = registrationEnabled && registrationApplied ? comparisonBackground : null;
            double unalignedSimilarity;
            double similarity;
            using (var currentGray = RecognitionImageHelpers.ToGray8(source.Mat))
            using (var referenceGray = RecognitionImageHelpers.ToGray8(reference.Mat))
            {
                currentGray.GetArray(out byte[] currentBytes);
                referenceGray.GetArray(out byte[] referenceBytes);
                unalignedSimilarity = ImageDifferenceMetrics.GlobalSsim(currentBytes, referenceBytes);
                if (alignedReferenceMat is not null)
                {
                    using var alignedGray = RecognitionImageHelpers.ToGray8(alignedReferenceMat);
                    alignedGray.GetArray(out byte[] alignedBytes);
                    similarity = ImageDifferenceMetrics.GlobalSsim(currentBytes, alignedBytes);
                }
                else similarity = unalignedSimilarity;
            }
            var similaritySource = alignedReferenceMat is null ? "input-reference" : "aligned-reference";

            var summary = new Dictionary<string, object?>
            {
                ["mode"] = mode, ["scale"] = scale, ["meanDifference"] = stats.Mean, ["stdDevDifference"] = stats.Deviation,
                ["minDifference"] = stats.Min, ["maxDifference"] = stats.Max, ["outputType"] = outputType, ["offset"] = offset,
                ["valueDomain"] = valueDomain, ["rawMean"] = rawStats.Mean, ["rawStdDev"] = rawStats.Deviation,
                ["rawMin"] = rawStats.Min, ["rawMax"] = rawStats.Max,
                ["registrationTolerance"] = registrationTolerance, ["registrationMode"] = effectiveRegistrationMode,
                ["registrationStatus"] = registrationStatus, ["registrationApplied"] = registrationApplied,
                ["rotationDeg"] = rotationDeg, ["registrationScale"] = registrationScale,
                ["registrationQuality"] = registrationQuality, ["registrationOverlapRatio"] = registrationOverlapRatio,
                ["registrationValidPixelCount"] = registrationValidPixels,
                ["shiftX"] = shiftX, ["shiftY"] = shiftY, ["registrationError"] = registrationError,
                ["maxRegistrationError"] = maxRegistrationError,
                ["minRegistrationQuality"] = minRegistrationQuality, ["minRegistrationOverlap"] = minRegistrationOverlap,
                ["brightnessAlign"] = brightnessAlign, ["extraReferenceCount"] = referenceMats.Count - 1,
                ["multiReferenceMode"] = multiReferenceMode, ["referenceTrimRatio"] = referenceTrimRatio,
                ["rejectOutlierReferences"] = rejectOutlierReferences,
                ["referenceCount"] = referenceModel.ReferenceCount,
                ["validReferenceCount"] = referenceModel.ValidReferenceCount,
                ["rejectedReferenceCount"] = referenceModel.RejectedReferenceCount,
                ["referenceQualityJson"] = referenceQualityJson,
                ["fluctuationMean"] = referenceModel.FluctuationMean, ["fluctuationMax"] = referenceModel.FluctuationMax,
                ["displacementTolerancePx"] = displacementTolerance,
                ["fullImagePixelCount"] = maskStats.FullImagePixelCount, ["validPixelCount"] = maskStats.ValidPixelCount,
                ["rawChangedPixelCount"] = maskStats.RawChangedPixelCount,
                ["filteredChangedPixelCount"] = maskStats.FilteredChangedPixelCount,
                ["rawChangedRatio"] = maskStats.RawChangedRatio,
                ["filteredChangedRatio"] = maskStats.FilteredChangedRatio,
                ["maskCoverageRatio"] = maskStats.MaskCoverageRatio
            };
            if (threshold > 0)
            {
                summary["threshold"] = threshold;
                summary["aboveThresholdFraction"] = aboveFraction;
                summary["changedPixelCount"] = changedPixels;
                summary["changedComponents"] = changedRegion!.Components.Count;
                summary["differenceArea"] = changedPixels;
                summary["differenceIntensity"] = Math.Round(rawStats.Max, 4);
            }
            summary["similarity"] = similarity;
            summary["unalignedSimilarity"] = unalignedSimilarity;
            summary["similaritySource"] = similaritySource;
            if (meanAbsBefore is not null)
            {
                summary["meanAbsDifferenceBeforeRegistration"] = meanAbsBefore;
                summary["meanAbsDifferenceAfterRegistration"] = meanAbsAfter;
                summary["differenceReductionRatio"] = differenceReduction;
            }
            var differenceImage = VisionImage.Own(difference.Clone());
            differenceImage.InheritMetadataFrom(source);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(differenceImage),
                ["mean"] = VisionValue.Double(stats.Mean), ["stdDev"] = VisionValue.Double(stats.Deviation),
                ["min"] = VisionValue.Double(stats.Min), ["max"] = VisionValue.Double(stats.Max),
                ["rawMean"] = VisionValue.Double(rawStats.Mean), ["rawStdDev"] = VisionValue.Double(rawStats.Deviation),
                ["rawMin"] = VisionValue.Double(rawStats.Min), ["rawMax"] = VisionValue.Double(rawStats.Max),
                ["differenceIntensity"] = VisionValue.Double(Math.Round(rawStats.Max, 4)),
                ["similarity"] = VisionValue.Double(similarity),
                ["unalignedSimilarity"] = VisionValue.Double(unalignedSimilarity),
                ["registrationError"] = VisionValue.Double(registrationError ?? 0),
                ["shiftX"] = VisionValue.Double(shiftX), ["shiftY"] = VisionValue.Double(shiftY),
                ["registrationMode"] = VisionValue.String(effectiveRegistrationMode),
                ["registrationStatus"] = VisionValue.String(registrationStatus),
                ["rotationDeg"] = VisionValue.Double(rotationDeg),
                ["registrationQuality"] = VisionValue.Double(registrationQuality),
                ["registrationOverlapRatio"] = VisionValue.Double(registrationOverlapRatio),
                ["registrationTransformJson"] = VisionValue.String(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["mode"] = effectiveRegistrationMode, ["status"] = registrationStatus,
                    ["applied"] = registrationApplied, ["matrix"] = registrationTransform,
                    ["shiftX"] = Math.Round(shiftX, 6), ["shiftY"] = Math.Round(shiftY, 6),
                    ["rotationDeg"] = Math.Round(rotationDeg, 6), ["scale"] = Math.Round(registrationScale, 6),
                    ["error"] = registrationError is { } registrationErrorValue && double.IsFinite(registrationErrorValue)
                        ? Math.Round(registrationErrorValue, 6) : null,
                    ["quality"] = Math.Round(registrationQuality, 6),
                    ["overlapRatio"] = Math.Round(registrationOverlapRatio, 6),
                    ["validPixelCount"] = registrationValidPixels
                })),
                ["fullImagePixelCount"] = VisionValue.Integer(maskStats.FullImagePixelCount),
                ["validPixelCount"] = VisionValue.Integer(maskStats.ValidPixelCount),
                ["rawChangedPixelCount"] = VisionValue.Integer(maskStats.RawChangedPixelCount),
                ["filteredChangedPixelCount"] = VisionValue.Integer(maskStats.FilteredChangedPixelCount),
                ["rawChangedRatio"] = VisionValue.Double(maskStats.RawChangedRatio),
                ["filteredChangedRatio"] = VisionValue.Double(maskStats.FilteredChangedRatio),
                ["maskCoverageRatio"] = VisionValue.Double(maskStats.MaskCoverageRatio),
                ["referenceCount"] = VisionValue.Integer(referenceModel.ReferenceCount),
                ["validReferenceCount"] = VisionValue.Integer(referenceModel.ValidReferenceCount),
                ["rejectedReferenceCount"] = VisionValue.Integer(referenceModel.RejectedReferenceCount),
                ["referenceQualityJson"] = VisionValue.String(referenceQualityJson),
                ["referenceBackground"] = ImageOutput(referenceModel.Background, source),
                ["fluctuationMap"] = ImageOutput(referenceModel.Fluctuation, source)
            };
            if (aboveFraction is not null) outputs["aboveThresholdFraction"] = VisionValue.Double(aboveFraction.Value);
            if (changedRegion is not null)
            {
                outputs["region"] = VisionValue.Region(changedRegion);
                outputs["changedPixelCount"] = VisionValue.Integer(changedPixels);
                outputs["differenceArea"] = VisionValue.Integer(changedPixels);
            }
            if (registrationEnabled)
            {
                if (alignedReferenceMat is not null)
                    outputs["alignedReference"] = ImageOutput(alignedReferenceMat, source);
                outputs["registrationValidMask"] = ImageOutput(registration!.ValidMask, source);
                if (beforeDifference is not null) outputs["differenceBeforeRegistration"] = ImageOutput(beforeDifference, source);
                if (afterDifference is not null) outputs["differenceAfterRegistration"] = ImageOutput(afterDifference, source);
                if (meanAbsBefore is not null)
                {
                    outputs["meanAbsDifferenceBeforeRegistration"] = VisionValue.Double(meanAbsBefore.Value);
                    outputs["meanAbsDifferenceAfterRegistration"] = VisionValue.Double(meanAbsAfter!.Value);
                    outputs["differenceReductionRatio"] = VisionValue.Double(differenceReduction!.Value);
                }
            }
            var diag = NodeCompletionGuards.BuildDiagnostics(Type, NodeCompletionGuards.DiagnosticsLevel(node),
                referenceModel.RejectedReferenceCount, 1,
                ("outputType", outputType), ("offset", offset), ("legacyClipIgnored", node.Parameters?.ContainsKey("clip") == true),
                ("mode", mode), ("scale", scale), ("threshold", threshold), ("valueDomain", valueDomain),
                ("rawMean", rawStats.Mean), ("rawStdDev", rawStats.Deviation), ("rawMin", rawStats.Min), ("rawMax", rawStats.Max),
                ("registrationTolerance", registrationTolerance), ("registrationMode", effectiveRegistrationMode),
                ("registrationStatus", registrationStatus), ("registrationApplied", registrationApplied),
                ("shiftX", shiftX), ("shiftY", shiftY), ("rotationDeg", rotationDeg), ("registrationScale", registrationScale),
                ("registrationError", registrationError), ("registrationQuality", registrationQuality),
                ("registrationOverlapRatio", registrationOverlapRatio),
                ("maxRegistrationError", maxRegistrationError), ("minRegistrationQuality", minRegistrationQuality),
                ("minRegistrationOverlap", minRegistrationOverlap), ("subpixelRegistration", subpixelRegistration),
                ("maxRotationDeg", maxRotationDeg),
                ("brightnessAlign", brightnessAlign), ("extraReferenceCount", referenceMats.Count - 1),
                ("multiReferenceMode", multiReferenceMode), ("referenceTrimRatio", referenceTrimRatio),
                ("rejectOutlierReferences", rejectOutlierReferences), ("minValidReferences", minValidReferences),
                ("referenceAlignmentMode", referenceAlignmentMode), ("referenceAlignmentTolerance", referenceAlignmentTolerance),
                ("referenceOutlierThreshold", referenceOutlierThreshold), ("referenceQualityMinStd", referenceQualityMinStd),
                ("referenceQualityMaxSaturation", referenceQualityMaxSaturation),
                ("referenceCount", referenceModel.ReferenceCount), ("validReferenceCount", referenceModel.ValidReferenceCount),
                ("rejectedReferenceCount", referenceModel.RejectedReferenceCount),
                ("fluctuationMean", referenceModel.FluctuationMean), ("fluctuationMax", referenceModel.FluctuationMax),
                ("displacementTolerancePx", displacementTolerance),
                ("morphologyOpen", morphOpen), ("morphologyClose", morphClose), ("maskApplied", domainMask is not null),
                ("fullImagePixelCount", maskStats.FullImagePixelCount), ("validPixelCount", maskStats.ValidPixelCount),
                ("rawChangedPixelCount", maskStats.RawChangedPixelCount),
                ("filteredChangedPixelCount", maskStats.FilteredChangedPixelCount),
                ("rawChangedRatio", maskStats.RawChangedRatio), ("filteredChangedRatio", maskStats.FilteredChangedRatio),
                ("maskCoverageRatio", maskStats.MaskCoverageRatio),
                ("differenceArea", changedPixels), ("differenceIntensity", rawStats.Max),
                ("mean", stats.Mean), ("stdDev", stats.Deviation), ("min", stats.Min), ("max", stats.Max),
                ("similarity", similarity), ("unalignedSimilarity", unalignedSimilarity), ("similaritySource", similaritySource),
                ("aboveThresholdFraction", aboveFraction), ("changedPixelCount", changedPixels),
                ("meanAbsDifferenceBeforeRegistration", meanAbsBefore), ("meanAbsDifferenceAfterRegistration", meanAbsAfter),
                ("differenceReductionRatio", differenceReduction),
                ("width", source.Width), ("height", source.Height));
            outputs["diagnostics"] = VisionValue.String(diag);
            summary["diagnostics"] = diag;
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
        finally
        {
            foreach (var mat in referenceMats) mat.Dispose();
            imageMat?.Dispose();
            domainMask?.Dispose();
            valueFloatOwned?.Dispose();
        }
    }

    private static Mat ConvertGrayMat(VisionImage image) => ImageDifferenceAlgorithms.ToGrayFloat(image.Mat);

    private static VisionValue ImageOutput(Mat mat, VisionImage source)
    {
        var output = VisionImage.Own(mat.Clone());
        output.InheritMetadataFrom(source);
        return VisionValue.Image(output);
    }

    private static string BuildReferenceQualityJson(
        ReferenceModelResult model, string modelMode, bool rejectOutliers, double trimRatio,
        string alignmentMode, int alignmentTolerance, double outlierThreshold,
        double qualityMinStd, double qualityMaxSaturation)
    {
        var samples = new List<Dictionary<string, object?>>(model.Samples.Count);
        foreach (var sample in model.Samples)
        {
            samples.Add(new Dictionary<string, object?>
            {
                ["index"] = sample.Index,
                ["port"] = sample.Index == 0 ? "reference" : $"reference{sample.Index + 1}",
                ["accepted"] = sample.Accepted,
                ["reasons"] = sample.Reasons,
                ["mean"] = Round(sample.Mean), ["stdDev"] = Round(sample.StdDev),
                ["min"] = Round(sample.Min), ["max"] = Round(sample.Max),
                ["saturationRatio"] = Round(sample.SaturationRatio),
                ["shiftX"] = Round(sample.ShiftX), ["shiftY"] = Round(sample.ShiftY),
                ["residualScore"] = sample.ResidualScore is { } residual && double.IsFinite(residual)
                    ? Math.Round(residual, 6) : null
            });
        }
        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["modelMode"] = modelMode,
            ["rejectOutlierReferences"] = rejectOutliers,
            ["trimRatio"] = Round(trimRatio),
            ["alignmentMode"] = alignmentMode,
            ["alignmentTolerance"] = alignmentTolerance,
            ["outlierThreshold"] = Round(outlierThreshold),
            ["qualityMinStd"] = Round(qualityMinStd),
            ["qualityMaxSaturation"] = Round(qualityMaxSaturation),
            ["referenceCount"] = model.ReferenceCount,
            ["validReferenceCount"] = model.ValidReferenceCount,
            ["rejectedReferenceCount"] = model.RejectedReferenceCount,
            ["keepIndices"] = model.KeepIndices,
            ["fluctuationMean"] = Round(model.FluctuationMean),
            ["fluctuationMax"] = Round(model.FluctuationMax),
            ["samples"] = samples
        };
        return JsonSerializer.Serialize(payload);
    }

    private static double? Round(double value) => double.IsFinite(value) ? Math.Round(value, 6) : null;
}