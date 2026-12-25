using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal sealed record ReferenceCompareModelResult
{
    public required float[] Values { get; init; }
    public float[]? StdDev { get; init; }
    public List<object> Registrations { get; init; } = [];
    public List<double> AlignmentErrors { get; init; } = [];
    public int MinValidReferenceCount { get; init; }
    public int MaxValidReferenceCount { get; init; }
    public long PixelsWithFewerReferences { get; init; }
    public double ShiftX { get; init; }
    public double ShiftY { get; init; }
    public double? SourceRegistrationError { get; init; }
    public double Quality { get; init; } = 1;
    public double OverlapRatio { get; init; } = 1;
    public long InlierCount { get; init; }
    public double RotationDeg { get; init; }
    public double Scale { get; init; } = 1;
    public required double[] Transform { get; init; }
    public string Status { get; init; } = "ok";
    public double Gain { get; init; } = 1;
    public double Offset { get; init; }
    public bool TwoStageApplied { get; init; }
    public long MaskedPixels { get; init; }
    public double DeformationMagnitude { get; init; }
    public int[]? MinDiffIndex { get; init; }
    public double[]? ReferenceContribution { get; init; }
    public double? MinDiffConsistency { get; init; }
    public int AcceptedTrainingSamples { get; init; } = 1;
    public int RejectedTrainingSamples { get; init; }
    public IReadOnlyList<int> RejectedSampleIndices { get; init; } = [];
    public float[]? TextureMean { get; init; }
    public float[]? TextureStd { get; init; }
}

internal sealed record SourceRegistrationResult(
    float[] Warped, float[]? StdDev, double ShiftX, double ShiftY, double Error, double Gain, double Offset,
    double Quality, double OverlapRatio, long Inliers, double RotationDeg, double Scale, double[] Transform,
    string Status, object RegistrationEntry);

internal static class ReferenceAlignmentService
{
    public static float[] GrayValues(JlImage image)
    {
        using var mat = JLVisionImages.ToMat(image);
        mat.GetArray(out float[] values);
        return values;
    }

    public static ReferenceCompareModelResult BuildReferenceModel(
        float[] sourceValues, int width, int height,
        List<VisionImage> referenceSamples, byte[] domainMask, byte[] effectiveDomainMask,
        ReferenceCompareSettings settings, double maxValue, CancellationToken token)
    {
        var pixelCount = checked(width * height);
        using var firstReferenceGray = DefectNodeHelpers.Gray(referenceSamples[0], true);
        var anchor = GrayValues(firstReferenceGray);
        var mean = (float[])anchor.Clone();
        float[]? modelStdDev = null;
        var registrations = new List<object>();
        var alignmentErrors = new List<double>();
        var minValid = referenceSamples.Count;
        var maxValid = referenceSamples.Count;
        long fewer = 0;
        var registrationEnabled = settings.RegistrationTolerance > 0 || settings.RegistrationMode != "translation";
        int[]? minDiffIndex = null;
        double[]? minDiffContribution = null;
        double? minDiffConsistency = null;
        var acceptedSamplesCount = referenceSamples.Count;
        var rejectedSamplesCount = 0;
        IReadOnlyList<int> rejectedSampleIndices = [];
        float[]? textureMean = null;
        float[]? textureStd = null;

        if (referenceSamples.Count > 1)
        {
            if (settings.ReferenceAggregation is "median" or "mad" or "minDiff" || settings.RejectOutlierSamples || settings.TextureModelEnabled)
            {
                var (alignedSamples, validMasks) = AlignMultiSamplesForBufferedAggregation(
                    anchor, width, height, referenceSamples, domainMask, settings, maxValue, registrationEnabled,
                    registrations, alignmentErrors, token);

                if (settings.RejectOutlierSamples)
                {
                    var filtered = ReferenceCompareNode.FilterOutlierTrainingSamples(alignedSamples, validMasks, domainMask, settings.OutlierSampleZThreshold, token);
                    alignedSamples = filtered.KeptSamples;
                    validMasks = filtered.KeptMasks;
                    rejectedSampleIndices = filtered.RejectedIndices;
                    rejectedSamplesCount = rejectedSampleIndices.Count;
                    acceptedSamplesCount = alignedSamples.Count;
                }

                if (settings.TextureModelEnabled)
                    (textureMean, textureStd) = ReferenceCompareNode.BuildTextureModel(alignedSamples, width, height, token);

                if (settings.ReferenceAggregation == "minDiff")
                {
                    var minDiff = ReferenceCompareNode.ComputeMinDiffReference(sourceValues, alignedSamples, validMasks, width, height, effectiveDomainMask, settings, token);
                    mean = minDiff.Values;
                    modelStdDev = minDiff.StdDev;
                    minValid = minDiff.MinValid;
                    maxValid = minDiff.MaxValid;
                    fewer = minDiff.Fewer;
                    minDiffIndex = minDiff.MatchIndex;
                    minDiffContribution = minDiff.Contribution;
                    minDiffConsistency = minDiff.Consistency;
                }
                else if (settings.ReferenceAggregation == "mad")
                {
                    var mad = ReferenceCompareNode.ComputeMadModel(alignedSamples, validMasks, anchor, acceptedSamplesCount, token);
                    mean = mad.Center;
                    modelStdDev = mad.MadScale;
                    minValid = mad.MinValid;
                    maxValid = mad.MaxValid;
                    fewer = mad.Fewer;
                }
                else if (settings.ReferenceAggregation == "mean")
                {
                    mean = new float[pixelCount];
                    var m2 = new float[pixelCount];
                    var sampleCounts = new int[pixelCount];
                    for (var s = 0; s < alignedSamples.Count; s++)
                        AccumulateMaskedSample(mean, m2, sampleCounts, alignedSamples[s], validMasks[s], token);
                    modelStdDev = ReferenceAlignment.SampleStdDev(m2, sampleCounts, token);
                    minValid = sampleCounts.Min();
                    maxValid = sampleCounts.Max();
                    fewer = sampleCounts.LongCount(count => count < acceptedSamplesCount);
                }
                else
                {
                    (mean, modelStdDev, minValid, maxValid, fewer) = ReferenceCompareNode.ComputeMedianModel(
                        alignedSamples, validMasks, anchor, referenceSamples.Count, token);
                }
            }
            else
            {
                (modelStdDev, minValid, maxValid, fewer) = AccumulateStreamingMeanModel(
                    anchor, mean, width, height, referenceSamples, domainMask, settings, maxValue, registrationEnabled,
                    registrations, alignmentErrors, token);
            }
        }

        var meanBeforeWarp = mean;
        var stdBeforeWarp = modelStdDev;
        var gain = 1d; var offset = 0d;
        var shiftX = 0d; var shiftY = 0d;
        double? sourceRegistrationError = null;
        var quality = 1d; var overlap = 1d; var inliers = (long)pixelCount;
        var rotation = 0d; var scaleValue = 1d;
        double[] transform = [1, 0, 0, 0, 1, 0];
        var status = "ok";
        var twoStageApplied = false; long maskedPixels = 0;

        if (registrationEnabled)
        {
            var stage = RegisterAndApply(sourceValues, mean, modelStdDev, width, height, effectiveDomainMask, settings, maxValue, token);
            mean = stage.Warped; modelStdDev = stage.StdDev;
            gain = stage.Gain; offset = stage.Offset; shiftX = stage.ShiftX; shiftY = stage.ShiftY;
            sourceRegistrationError = stage.Error;
            quality = stage.Quality; overlap = stage.OverlapRatio; inliers = stage.Inliers;
            rotation = stage.RotationDeg; scaleValue = stage.Scale; transform = stage.Transform; status = stage.Status;
            registrations.Add(stage.RegistrationEntry);

            if (settings.TwoStageRegistration)
            {
                (mean, modelStdDev, gain, offset, shiftX, shiftY, sourceRegistrationError, quality, overlap, inliers,
                    rotation, scaleValue, transform, status, twoStageApplied, maskedPixels) = TryTwoStageRegistration(
                    sourceValues, mean, meanBeforeWarp, stdBeforeWarp, modelStdDev, width, height, effectiveDomainMask,
                    settings, maxValue, gain, offset, shiftX, shiftY, sourceRegistrationError, quality, overlap, inliers,
                    rotation, scaleValue, transform, status, registrations, token);
            }
        }
        else
        {
            if (settings.Compensation != "none")
            {
                (gain, offset) = settings.RobustCompensation
                    ? ReferenceAlignment.FitGainOffsetRobust(sourceValues, mean, effectiveDomainMask, token)
                    : ReferenceAlignment.FitGainOffset(sourceValues, mean, effectiveDomainMask, token);
                if (settings.Compensation != "gainoffset") gain = 1d;
                mean = ReferenceAlignment.ApplyGainOffset(mean, width, height, gain, offset, token);
                if (modelStdDev is not null) modelStdDev = ReferenceAlignment.ApplyGainOffset(modelStdDev, width, height, gain, 0d, token);
            }
            var evaluated = ReferenceRegistration.Evaluate(sourceValues, mean, width, height, effectiveDomainMask, null, maxValue, token);
            quality = evaluated.Quality; overlap = evaluated.OverlapRatio; inliers = evaluated.InlierCount;
        }

        if (registrations.Count == 0)
        {
            for (var sampleIndex = 0; sampleIndex < referenceSamples.Count; sampleIndex++)
                registrations.Add(new { referenceIndex = sampleIndex, shiftX = 0d, shiftY = 0d, subpixel = false, error = (double?)null });
        }
        double deformation = 0;
        if (settings.PartitionGrid > 1 && status != "failed")
        {
            mean = ApplyLocalPartition(sourceValues, mean, width, height, effectiveDomainMask, settings, token, out deformation);
            var evaluated = ReferenceRegistration.Evaluate(sourceValues, mean, width, height, effectiveDomainMask, null, maxValue, token);
            quality = evaluated.Quality;
            overlap = evaluated.OverlapRatio;
            inliers = evaluated.InlierCount;
            if (evaluated.Error < double.MaxValue) sourceRegistrationError = evaluated.Error;
        }
        return new ReferenceCompareModelResult
        {
            Values = mean, StdDev = modelStdDev, Registrations = registrations, AlignmentErrors = alignmentErrors,
            MinValidReferenceCount = minValid, MaxValidReferenceCount = maxValid, PixelsWithFewerReferences = fewer,
            ShiftX = shiftX, ShiftY = shiftY, SourceRegistrationError = sourceRegistrationError,
            Quality = quality, OverlapRatio = overlap, InlierCount = inliers, RotationDeg = rotation, Scale = scaleValue,
            Transform = transform, Status = status, Gain = gain, Offset = offset,
            TwoStageApplied = twoStageApplied, MaskedPixels = maskedPixels, DeformationMagnitude = deformation,
            MinDiffIndex = minDiffIndex, ReferenceContribution = minDiffContribution, MinDiffConsistency = minDiffConsistency,
            AcceptedTrainingSamples = acceptedSamplesCount,
            RejectedTrainingSamples = rejectedSamplesCount,
            RejectedSampleIndices = rejectedSampleIndices,
            TextureMean = textureMean,
            TextureStd = textureStd
        };
    }

    private static (List<float[]> AlignedSamples, List<byte[]> ValidMasks) AlignMultiSamplesForBufferedAggregation(
        float[] anchor, int width, int height, List<VisionImage> referenceSamples, byte[] domainMask,
        ReferenceCompareSettings settings, double maxValue, bool registrationEnabled,
        List<object> registrations, List<double> alignmentErrors, CancellationToken token)
    {
        var pixelCount = anchor.Length;
        var alignedSamples = new List<float[]> { (float[])anchor.Clone() };
        var validMasks = new List<byte[]> { Enumerable.Repeat((byte)255, pixelCount).ToArray() };
        for (var sampleIndex = 1; sampleIndex < referenceSamples.Count; sampleIndex++)
        {
            token.ThrowIfCancellationRequested();
            using var sampleGray = DefectNodeHelpers.Gray(referenceSamples[sampleIndex], true);
            var sampleValues = GrayValues(sampleGray);
            if (settings.Compensation != "none")
            {
                var (sampleGain, sampleOffset) = settings.RobustCompensation
                    ? ReferenceAlignment.FitGainOffsetRobust(anchor, sampleValues, domainMask, token)
                    : ReferenceAlignment.FitGainOffset(anchor, sampleValues, domainMask, token);
                if (settings.Compensation != "gainoffset") sampleGain = 1d;
                sampleValues = ReferenceAlignment.ApplyGainOffset(sampleValues, width, height, sampleGain, sampleOffset, token);
            }
            byte[]? valid = null;
            if (registrationEnabled)
            {
                var reg = ReferenceRegistration.Register(anchor, sampleValues, width, height, settings.RegistrationMode,
                    settings.RegistrationTolerance, domainMask, settings.SubpixelRegistration, maxValue, token);
                alignmentErrors.Add(reg.Error);
                var displacementLimit = settings.MaxReferenceDisplacement > 0 ? settings.MaxReferenceDisplacement : settings.RegistrationTolerance;
                if (Math.Abs(reg.ShiftX) > displacementLimit || Math.Abs(reg.ShiftY) > displacementLimit)
                    throw new InvalidOperationException($"reference{sampleIndex + 1} relative displacement ({reg.ShiftX:F3},{reg.ShiftY:F3}) exceeds {displacementLimit:F3} px.");
                registrations.Add(new
                {
                    referenceIndex = sampleIndex + 1, shiftX = reg.ShiftX, shiftY = reg.ShiftY,
                    subpixel = settings.SubpixelRegistration, error = reg.Error,
                    mode = settings.RegistrationMode, quality = Math.Round(reg.Quality, 6),
                    rotationDeg = Math.Round(reg.RotationDeg, 4), scale = Math.Round(reg.Scale, 6)
                });
                if (settings.MaxRegistrationError > 0 && reg.Error > settings.MaxRegistrationError)
                    throw new InvalidOperationException($"reference{sampleIndex + 1} alignment error {reg.Error:F3} exceeds maxRegistrationError {settings.MaxRegistrationError:F3}.");
                sampleValues = reg.Warped;
                valid = reg.OverlapMask;
            }
            alignedSamples.Add(sampleValues);
            validMasks.Add(valid ?? Enumerable.Repeat((byte)255, pixelCount).ToArray());
        }
        return (alignedSamples, validMasks);
    }

    private static (float[] StdDev, int MinValid, int MaxValid, long Fewer) AccumulateStreamingMeanModel(
        float[] anchor, float[] mean, int width, int height, List<VisionImage> referenceSamples, byte[] domainMask,
        ReferenceCompareSettings settings, double maxValue, bool registrationEnabled,
        List<object> registrations, List<double> alignmentErrors, CancellationToken token)
    {
        var pixelCount = anchor.Length;
        var m2 = new float[pixelCount];
        var sampleCounts = Enumerable.Repeat(1, pixelCount).ToArray();
        for (var sampleIndex = 1; sampleIndex < referenceSamples.Count; sampleIndex++)
        {
            token.ThrowIfCancellationRequested();
            using var sampleGray = DefectNodeHelpers.Gray(referenceSamples[sampleIndex], true);
            var sampleValues = GrayValues(sampleGray);
            if (settings.Compensation != "none")
            {
                var (sampleGain, sampleOffset) = settings.RobustCompensation
                    ? ReferenceAlignment.FitGainOffsetRobust(anchor, sampleValues, domainMask, token)
                    : ReferenceAlignment.FitGainOffset(anchor, sampleValues, domainMask, token);
                if (settings.Compensation != "gainoffset") sampleGain = 1d;
                sampleValues = ReferenceAlignment.ApplyGainOffset(sampleValues, width, height, sampleGain, sampleOffset, token);
            }
            if (registrationEnabled && settings.RegistrationMode == "translation")
            {
                var sampleShift = ReferenceAlignment.SearchShift(anchor, sampleValues, width, height,
                    settings.RegistrationTolerance, domainMask, token, settings.SubpixelRegistration);
                alignmentErrors.Add(sampleShift.MeanAbsoluteDifference);
                var displacementLimit = settings.MaxReferenceDisplacement > 0 ? settings.MaxReferenceDisplacement : settings.RegistrationTolerance;
                if (Math.Abs(sampleShift.ShiftX) > displacementLimit || Math.Abs(sampleShift.ShiftY) > displacementLimit)
                    throw new InvalidOperationException($"reference{sampleIndex + 1} relative displacement ({sampleShift.ShiftX:F3},{sampleShift.ShiftY:F3}) exceeds {displacementLimit:F3} px.");
                registrations.Add(new { referenceIndex = sampleIndex + 1, shiftX = sampleShift.ShiftX, shiftY = sampleShift.ShiftY, subpixel = settings.SubpixelRegistration, error = sampleShift.MeanAbsoluteDifference });
                if (settings.MaxRegistrationError > 0 && sampleShift.MeanAbsoluteDifference > settings.MaxRegistrationError)
                    throw new InvalidOperationException($"reference{sampleIndex + 1} alignment error {sampleShift.MeanAbsoluteDifference:F3} exceeds maxRegistrationError {settings.MaxRegistrationError:F3}.");
                ReferenceAlignment.AccumulateAlignedSample(mean, m2, sampleCounts, sampleValues, width, height, sampleShift.ShiftX, sampleShift.ShiftY, token);
            }
            else if (registrationEnabled)
            {
                var reg = ReferenceRegistration.Register(anchor, sampleValues, width, height, settings.RegistrationMode,
                    settings.RegistrationTolerance, domainMask, settings.SubpixelRegistration, maxValue, token);
                alignmentErrors.Add(reg.Error);
                var displacementLimit = settings.MaxReferenceDisplacement > 0 ? settings.MaxReferenceDisplacement : settings.RegistrationTolerance;
                if (Math.Abs(reg.ShiftX) > displacementLimit || Math.Abs(reg.ShiftY) > displacementLimit)
                    throw new InvalidOperationException($"reference{sampleIndex + 1} relative displacement ({reg.ShiftX:F3},{reg.ShiftY:F3}) exceeds {displacementLimit:F3} px.");
                registrations.Add(new
                {
                    referenceIndex = sampleIndex + 1, shiftX = reg.ShiftX, shiftY = reg.ShiftY,
                    subpixel = settings.SubpixelRegistration, error = reg.Error,
                    mode = settings.RegistrationMode, quality = Math.Round(reg.Quality, 6),
                    rotationDeg = Math.Round(reg.RotationDeg, 4), scale = Math.Round(reg.Scale, 6)
                });
                if (settings.MaxRegistrationError > 0 && reg.Error > settings.MaxRegistrationError)
                    throw new InvalidOperationException($"reference{sampleIndex + 1} alignment error {reg.Error:F3} exceeds maxRegistrationError {settings.MaxRegistrationError:F3}.");
                AccumulateMaskedSample(mean, m2, sampleCounts, reg.Warped, reg.OverlapMask, token);
            }
            else
            {
                ReferenceAlignment.AccumulateAlignedSample(mean, m2, sampleCounts, sampleValues, width, height, 0, 0, token);
            }
        }
        var modelStdDev = ReferenceAlignment.SampleStdDev(m2, sampleCounts, token);
        return (modelStdDev, sampleCounts.Min(), sampleCounts.Max(), sampleCounts.LongCount(count => count < referenceSamples.Count));
    }

    private static (float[] Mean, float[]? StdDev, double Gain, double Offset, double ShiftX, double ShiftY,
        double? Error, double Quality, double Overlap, long Inliers, double RotationDeg, double Scale,
        double[] Transform, string Status, bool TwoStageApplied, long MaskedPixels) TryTwoStageRegistration(
        float[] sourceValues, float[] mean, float[] meanBeforeWarp, float[]? stdBeforeWarp, float[]? modelStdDev,
        int width, int height, byte[] effectiveDomainMask, ReferenceCompareSettings settings, double maxValue,
        double gain, double offset, double shiftX, double shiftY, double? sourceRegistrationError,
        double quality, double overlap, long inliers, double rotation, double scaleValue, double[] transform,
        string status, List<object> registrations, CancellationToken token)
    {
        var pixelCount = sourceValues.Length;
        var domainCount = effectiveDomainMask.Count(v => v != 0);
        var defectMask = new byte[pixelCount];
        long defectPixels = 0;
        for (var i = 0; i < pixelCount; i++)
        {
            if (effectiveDomainMask[i] == 0) continue;
            var signed = sourceValues[i] - mean[i];
            var oriented = settings.Polarity switch
            {
                "bright" => Math.Max(0, signed),
                "dark" => Math.Max(0, -signed),
                _ => Math.Abs(signed)
            };
            if (oriented >= Math.Max(1, settings.Threshold)) { defectMask[i] = 255; defectPixels++; }
        }
        if (defectPixels == 0 || domainCount == 0)
            return (mean, modelStdDev, gain, offset, shiftX, shiftY, sourceRegistrationError, quality, overlap, inliers, rotation, scaleValue, transform, status, false, 0);

        var radius = Math.Clamp(Math.Max(2, settings.RegistrationTolerance), 2, 10);
        var dilatedBytes = ReferenceCompareOperations.DilateEllipse(defectMask, width, height, radius);
        var maskedDomain = new byte[pixelCount];
        long maskedDomainCount = 0;
        for (var i = 0; i < pixelCount; i++)
        {
            if (effectiveDomainMask[i] != 0 && dilatedBytes[i] == 0) { maskedDomain[i] = 255; maskedDomainCount++; }
        }
        if (maskedDomainCount < Math.Max(16, (long)(domainCount * 0.25)))
            return (mean, modelStdDev, gain, offset, shiftX, shiftY, sourceRegistrationError, quality, overlap, inliers, rotation, scaleValue, transform, status, false, 0);

        var stage2 = RegisterAndApply(sourceValues, meanBeforeWarp, stdBeforeWarp, width, height, maskedDomain, settings, maxValue, token);
        registrations.Add(new
        {
            referenceIndex = 0, stage = 2, shiftX = stage2.ShiftX, shiftY = stage2.ShiftY,
            subpixel = settings.SubpixelRegistration, error = stage2.Error,
            mode = settings.RegistrationMode, quality = Math.Round(stage2.Quality, 6),
            rotationDeg = Math.Round(stage2.RotationDeg, 4), scale = Math.Round(stage2.Scale, 6),
            maskedPixels = defectPixels
        });
        return (stage2.Warped, stage2.StdDev, stage2.Gain, stage2.Offset, stage2.ShiftX, stage2.ShiftY,
            stage2.Error, stage2.Quality, stage2.OverlapRatio, stage2.Inliers, stage2.RotationDeg, stage2.Scale,
            stage2.Transform, stage2.Status, true, defectPixels);
    }

    private static SourceRegistrationResult RegisterAndApply(float[] sourceValues, float[] modelValues, float[]? modelStd,
        int width, int height, byte[] mask, ReferenceCompareSettings settings, double maxValue, CancellationToken token)
    {
        double fitGain = 1, fitOffset = 0;
        var registrationInput = sourceValues;
        var registrationScale = 1d;
        if (settings.Compensation != "none")
        {
            (fitGain, fitOffset) = settings.RobustCompensation
                ? ReferenceAlignment.FitGainOffsetRobust(sourceValues, modelValues, mask, token)
                : ReferenceAlignment.FitGainOffset(sourceValues, modelValues, mask, token);
            registrationScale = settings.Compensation == "gainoffset" ? fitGain : 1d;
            if (Math.Abs(registrationScale) < 1e-9) registrationScale = 1d;
            registrationInput = ReferenceAlignment.ApplyGainOffset(sourceValues, width, height, 1d / registrationScale, -fitOffset / registrationScale, token);
        }
        var reg = ReferenceRegistration.Register(registrationInput, modelValues, width, height, settings.RegistrationMode,
            settings.RegistrationTolerance, mask, settings.SubpixelRegistration, maxValue, token);
        var registrationError = reg.Error * registrationScale;
        if (settings.MaxRegistrationError > 0 && registrationError > settings.MaxRegistrationError)
            throw new InvalidOperationException($"Source alignment error {registrationError:F3} exceeds maxRegistrationError {settings.MaxRegistrationError:F3}.");
        var warped = (float[])reg.Warped.Clone();
        for (var i = 0; i < warped.Length; i++)
            if (reg.OverlapMask[i] == 0) warped[i] = sourceValues[i];
        float[]? warpedStd = null;
        if (modelStd is not null)
        {
            if (settings.RegistrationMode == "translation")
                warpedStd = ReferenceAlignment.WarpTranslate(modelStd, new float[modelStd.Length], width, height, reg.ShiftX, reg.ShiftY, token);
            else
                warpedStd = ReferenceRegistration.Warp(modelStd, new float[modelStd.Length], width, height, settings.RegistrationMode, reg.Transform, out _);
        }
        var gain = 1d; var offset = 0d;
        if (settings.Compensation != "none")
        {
            (gain, offset) = settings.RobustCompensation
                ? ReferenceAlignment.FitGainOffsetRobust(sourceValues, warped, mask, token)
                : ReferenceAlignment.FitGainOffset(sourceValues, warped, mask, token);
            if (settings.Compensation != "gainoffset") gain = 1d;
            warped = ReferenceAlignment.ApplyGainOffset(warped, width, height, gain, offset, token);
            if (warpedStd is not null) warpedStd = ReferenceAlignment.ApplyGainOffset(warpedStd, width, height, gain, 0d, token);
        }
        var entry = new
        {
            referenceIndex = 0, shiftX = reg.ShiftX, shiftY = reg.ShiftY, subpixel = settings.SubpixelRegistration,
            error = registrationError, mode = settings.RegistrationMode, quality = Math.Round(reg.Quality, 6),
            rotationDeg = Math.Round(reg.RotationDeg, 4), scale = Math.Round(reg.Scale, 6)
        };
        return new SourceRegistrationResult(warped, warpedStd, reg.ShiftX, reg.ShiftY, registrationError, gain, offset,
            reg.Quality, reg.OverlapRatio, reg.InlierCount, reg.RotationDeg, reg.Scale, reg.Transform, reg.Status, entry);
    }

    private static void AccumulateMaskedSample(float[] mean, float[] m2, int[] counts, float[] sample, byte[] validMask, CancellationToken token)
    {
        for (var i = 0; i < mean.Length; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (validMask[i] == 0) continue;
            var count = ++counts[i];
            var delta = sample[i] - mean[i];
            mean[i] += delta / count;
            m2[i] += delta * (sample[i] - mean[i]);
        }
    }

    /// <summary>每个分区只做受上限约束的平移，用来吸收整幅刚体配准吃不掉的局部姿态差。</summary>
    private static float[] ApplyLocalPartition(float[] source, float[] reference, int width, int height, byte[]? domain,
        ReferenceCompareSettings settings, CancellationToken token, out double deformation)
    {
        var grid = settings.PartitionGrid;
        var search = Math.Clamp((int)Math.Ceiling(Math.Max(1, settings.MaxDeformationPx)), 1, 8);
        var cellWidth = (width + grid - 1) / grid;
        var cellHeight = (height + grid - 1) / grid;
        var shifts = new (double X, double Y)[grid * grid];
        deformation = 0;
        for (var cellY = 0; cellY < grid; cellY++)
        for (var cellX = 0; cellX < grid; cellX++)
        {
            token.ThrowIfCancellationRequested();
            var x0 = cellX * cellWidth;
            var y0 = cellY * cellHeight;
            var x1 = Math.Min(width, x0 + cellWidth);
            var y1 = Math.Min(height, y0 + cellHeight);
            var mask = new byte[width * height];
            var count = 0;
            for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var index = y * width + x;
                if (domain is not null && domain[index] == 0) continue;
                mask[index] = 255;
                count++;
            }
            if (count < 16) continue;
            var local = ReferenceAlignment.SearchShift(source, reference, width, height, search, mask, token, false);
            var shiftX = local.ShiftX;
            var shiftY = local.ShiftY;
            var magnitude = Math.Sqrt(shiftX * shiftX + shiftY * shiftY);
            if (settings.MaxDeformationPx > 0 && magnitude > settings.MaxDeformationPx && magnitude > 1e-9)
            {
                var scale = settings.MaxDeformationPx / magnitude;
                shiftX *= scale;
                shiftY *= scale;
                magnitude = settings.MaxDeformationPx;
            }
            deformation = Math.Max(deformation, magnitude);
            shifts[cellY * grid + cellX] = (shiftX, shiftY);
        }

        var warped = new float[reference.Length];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var cellX = Math.Min(grid - 1, x / cellWidth);
            var cellY = Math.Min(grid - 1, y / cellHeight);
            var shift = shifts[cellY * grid + cellX];
            warped[y * width + x] = SampleBilinear(reference, source[y * width + x], width, height, x - shift.X, y - shift.Y);
        }
        return warped;
    }

    private static float SampleBilinear(float[] image, float fill, int width, int height, double x, double y)
    {
        if (x < 0 || y < 0 || x > width - 1 || y > height - 1) return fill;
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var x1 = Math.Min(width - 1, x0 + 1);
        var y1 = Math.Min(height - 1, y0 + 1);
        var fx = x - x0;
        var fy = y - y0;
        var top = image[y0 * width + x0] * (1 - fx) + image[y0 * width + x1] * fx;
        var bottom = image[y1 * width + x0] * (1 - fx) + image[y1 * width + x1] * fx;
        return (float)(top * (1 - fy) + bottom * fy);
    }
}
