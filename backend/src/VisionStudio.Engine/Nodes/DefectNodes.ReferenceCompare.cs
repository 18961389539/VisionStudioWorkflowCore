using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed partial class ReferenceCompareNode : IVisionNodeExecutor
{
    public string Type => "defect.referenceCompare";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var (source, scoped) = RegionNodeHelpers.Source(context);

        var loaded = ReferenceMetadataValidator.LoadReferenceSamples(context, node, source);
        var referenceSamples = loaded.ReferenceSamples;
        var ownedSamples = loaded.OwnedSamples;
        var config = ReferenceMetadataValidator.ParseAndValidate(node, source, referenceSamples);
        var settings = config.Settings;
        var singleReferenceWarning = referenceSamples.Count < 2
            ? "single-reference: normal part-to-part variation may be misread as defects; prefer 2+ good references (mean/median/minDiff)."
            : null;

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
            var sourceValues = ReferenceAlignmentService.GrayValues(image);
            var maxValue = ResolveMaxValue(source, sourceValues, referenceSamples);
            var model = ReferenceAlignmentService.BuildReferenceModel(
                sourceValues, width, height, referenceSamples, domainMask, effectiveDomainMask, settings, maxValue, cancellationToken);

            var saturationLevel = ResolveSaturationLevel(settings.SaturationThreshold, source.Mat);
            long referenceSaturated = 0, sourceSaturated = 0;
            var saturatedMask = new byte[width * height];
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
            var referenceWarnings = new List<string>(config.ReferenceMetadata.Warnings);
            if (referenceSaturatedRatio > settings.MaxReferenceSaturatedRatio)
            {
                referenceIssues.Add("reference-overexposed");
                throw new InvalidOperationException($"defect.referenceCompare reference saturation ratio {referenceSaturatedRatio:F4} exceeds maxReferenceSaturatedRatio {settings.MaxReferenceSaturatedRatio:F4}.");
            }
            if (referenceSaturatedRatio >= 0.5) referenceIssues.Add("reference-overexposed-warning");
            if (sourceSaturatedRatio >= 0.5) referenceIssues.Add("source-overexposed-warning");
            if (effectiveDomainCount == 0) referenceIssues.Add("empty-inspection-domain");
            referenceIssues.AddRange(config.ReferenceMetadata.InvalidIssues);
            var referenceValid = referenceIssues.Count == 0;
            if (config.RequireValidReference && !referenceValid)
                throw new InvalidOperationException($"defect.referenceCompare requireValidReference: reference is invalid ({string.Join(',', referenceIssues)}); refusing to emit a potentially-passing result.");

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
            ReferenceDiffAnalyzer.ApplyMaskPostOperations(maskMat, settings, cancellationToken);
            using var maskImage = JLVisionImages.FromMat(maskMat);
            using var detected = maskImage.Threshold(1d, 255d);
            using var cleaned = ReferenceDiffAnalyzer.Clean(detected, settings.OpenSize, settings.CloseSize);
            using var connected = cleaned.Connection();
            var upperArea = settings.MaxArea > 0 ? settings.MaxArea : Math.Max(settings.MinArea, (double)width * height);
            using var filtered = connected.SelectShape("area", "and", settings.MinArea, upperArea);
            var visionRegion = JLVisionRegions.FromNative(filtered, width, height, cancellationToken);
            if (settings.MergeDistancePx > 0)
                visionRegion = ReferenceCompareRegionHelpers.MergeRegionComponents(visionRegion, width, height, settings.MergeDistancePx);
            if (settings.MinDefectLength > 0)
            {
                var kept = new List<VisionRegionComponent>();
                foreach (var component in visionRegion.Components)
                {
                    var cw = component.Runs.Max(run => run.EndColumn) - component.Runs.Min(run => run.StartColumn) + 1;
                    var ch = component.Runs[^1].Row - component.Runs[0].Row + 1;
                    if (Math.Max(cw, ch) >= settings.MinDefectLength) kept.Add(component);
                }
                visionRegion = new VisionRegion(width, height, kept);
            }

            var result = RegionNodeHelpers.Result(visionRegion, cancellationToken);
            var report = ReferenceDiffAnalyzer.BuildDefectReport(visionRegion, differenceMap, normalizedSource, normalizedReference,
                settings, criticalMask, maxValue, cancellationToken);
            var globalScore = ReferenceDiffAnalyzer.ComputeGlobalScore(normalizedSource, normalizedReference, effectiveDomainMask, maxValue, cancellationToken);
            var registrationStatus = model.Status == "failed" ? "failed" : registrationUncertain ? "uncertain" : model.Status;
            var confirmed = report.Defects.Count(item => item.Status == "fail");
            var uncertainDefects = report.Defects.Count(item => item.Status == "uncertain");
            var verdict = registrationUncertain ? "uncertain"
                : !referenceValid ? "uncertain"
                : confirmed > 0 ? "fail"
                : uncertainDefects > 0 ? "uncertain" : "pass";
            var reason = registrationUncertain ? (model.Status == "failed" ? "registration-failed" : "registration-quality-below-threshold")
                : !referenceValid ? $"reference-invalid:{string.Join(',', referenceIssues)}"
                : confirmed > 0 ? $"confirmed-defects:{confirmed}"
                : uncertainDefects > 0 ? $"uncertain-defects:{uncertainDefects}" : "no-defect";
            var referenceRegistrationsJson = JsonSerializer.Serialize(model.Registrations);
            var defectsJson = JsonSerializer.Serialize(report.Defects.Select(ReferenceDiffAnalyzer.ToDefectJson));
            var transformJson = JsonSerializer.Serialize(new
            {
                mode = settings.RegistrationMode, matrix = model.Transform,
                shiftX = Math.Round(model.ShiftX, 4), shiftY = Math.Round(model.ShiftY, 4),
                rotationDeg = Math.Round(model.RotationDeg, 4), scale = Math.Round(model.Scale, 6),
                quality = Math.Round(model.Quality, 6), overlapRatio = Math.Round(model.OverlapRatio, 6),
                inlierCount = model.InlierCount, status = registrationStatus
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
                    mode = settings.RegistrationMode, tolerance = settings.RegistrationTolerance,
                    quality = Math.Round(model.Quality, 6), overlapRatio = Math.Round(model.OverlapRatio, 6),
                    inlierCount = model.InlierCount, status = registrationStatus, transform = model.Transform,
                    twoStageApplied = model.TwoStageApplied, maskedPixels = model.MaskedPixels,
                    partitionGrid = settings.PartitionGrid, deformationMagnitude = Math.Round(model.DeformationMagnitude, 4)
                },
                normalization = ReferenceDiffAnalyzer.CanonicalNormalization(settings.Normalization), gamma = settings.Gamma,
                compareMode = ReferenceDiffAnalyzer.CanonicalCompareMode(settings.CompareMode), polarity = settings.Polarity,
                threshold = settings.Threshold, weakThreshold = weak, strongThreshold = strong,
                criticalThreshold = settings.CriticalThreshold, criticalRegionWeight = settings.CriticalRegionWeight,
                variationK = settings.VariationK, variationWindow = settings.VariationWindow,
                morphologyOpen = settings.OpenSize, morphologyClose = settings.CloseSize,
                fillHoles = settings.FillHoles, mergeDistancePx = settings.MergeDistancePx,
                minDefectLength = settings.MinDefectLength, edgeMarginPx = settings.EdgeMarginPx,
                guardBandRatio = settings.GuardBandRatio, referenceValid, referenceIssues, referenceWarnings,
                referenceValidationMode = config.ReferenceValidationMode,
                referenceSaturatedRatio = Math.Round(referenceSaturatedRatio, 6),
                sourceSaturatedRatio = Math.Round(sourceSaturatedRatio, 6),
                globalScore = Math.Round(globalScore, 6), defectCount = report.Defects.Count,
                verdict, reason, parameters = settings
            });

            using var overlayMat = ReferenceDiffAnalyzer.BuildReferenceOverlay(source.Mat, visionRegion, report.Defects, model, settings, criticalMask, width, height);
            using var diffImageMat = ReferenceDiffAnalyzer.BuildDifferenceImage(differenceMap, width, height, maxValue, settings.Threshold);
            using var heatmapMat = BuildAnomalyHeatmap(zMap, width, height, Math.Max(settings.ZScoreThreshold * 2.0, maxZScore));
            var (modelVersion, modelHash, modelManifestJson) = BuildModelManifest(
                settings.ReferenceVersion, settings.ReferenceAggregation, width, height,
                referenceSamples.Count, model.AcceptedTrainingSamples, model.RejectedTrainingSamples,
                model.Values, model.StdDev);
            var validation = EvaluateValidationSet(
                config.ValidationPackagePath, width, height, model.Values, model.StdDev,
                effectiveDomainMask, settings.ZEpsilon, settings.ZScoreThreshold,
                model.TextureMean, model.TextureStd, settings.TextureModelEnabled ? settings.TextureWeight : 0d,
                config.ValidationMaxFpr, cancellationToken);
            using var alignedReferenceMat = new Mat(height, width, MatType.CV_32FC1);
            alignedReferenceMat.SetArray(model.Values);

            var outputs = ReferenceDiffAnalyzer.BuildOutputs(result.Outputs, defectsJson, referenceRegistrationsJson, report, referenceSamples.Count,
                model, maxZScore, meanZScore, heatmapMat, modelVersion, modelHash, modelManifestJson, validation,
                registrationStatus, transformJson, globalScore, verdict, reason, sourceSaturatedRatio, referenceSaturatedRatio,
                referenceValid, referenceIssues, referenceWarnings, config.ReferenceValidationMode,
                overlayMat, diffImageMat, alignedReferenceMat, evidenceJson, settings, width, height);
            var summary = ReferenceDiffAnalyzer.BuildSummary(result.Summary, settings, loaded, config, model, report, referenceSamples.Count,
                singleReferenceWarning, referenceValid, referenceIssues, referenceWarnings, referenceSaturatedRatio,
                sourceSaturatedRatio, globalScore, verdict, reason, registrationStatus, transformJson,
                referenceRegistrationsJson, evidenceJson, weak, strong);
            return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
        }
        finally
        {
            foreach (var sample in ownedSamples) sample.Dispose();
        }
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
            foreach (var value in ReferenceAlignmentService.GrayValues(gray)) if (double.IsFinite(value) && value > max) max = value;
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
}
