using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed partial class ReferenceCompareNode
{
    private sealed record ModelResult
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

    private sealed record SourceRegistrationResult(
        float[] Warped, float[]? StdDev, double ShiftX, double ShiftY, double Error, double Gain, double Offset,
        double Quality, double OverlapRatio, long Inliers, double RotationDeg, double Scale, double[] Transform,
        string Status, object RegistrationEntry);

    internal static float[] GrayValues(JlImage image)
    {
        using var mat = JLVisionImages.ToMat(image);
        mat.GetArray(out float[] values);
        return values;
    }

    private static ModelResult BuildReferenceModel(float[] sourceValues, int width, int height,
        List<VisionImage> referenceSamples, byte[] domainMask, byte[] effectiveDomainMask,
        Settings settings, double maxValue, CancellationToken token)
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
                    var sampleShiftX = 0d; var sampleShiftY = 0d;
                    byte[]? valid = null;
                    if (registrationEnabled)
                    {
                        var reg = ReferenceRegistration.Register(anchor, sampleValues, width, height, settings.RegistrationMode,
                            settings.RegistrationTolerance, domainMask, settings.SubpixelRegistration, maxValue, token);
                        sampleShiftX = reg.ShiftX; sampleShiftY = reg.ShiftY;
                        alignmentErrors.Add(reg.Error);
                        var displacementLimit = settings.MaxReferenceDisplacement > 0 ? settings.MaxReferenceDisplacement : settings.RegistrationTolerance;
                        if (Math.Abs(sampleShiftX) > displacementLimit || Math.Abs(sampleShiftY) > displacementLimit)
                            throw new InvalidOperationException($"reference{sampleIndex + 1} relative displacement ({sampleShiftX:F3},{sampleShiftY:F3}) exceeds {displacementLimit:F3} px.");
                        registrations.Add(new
                        {
                            referenceIndex = sampleIndex + 1, shiftX = sampleShiftX, shiftY = sampleShiftY,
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

                if (settings.RejectOutlierSamples)
                {
                    var filtered = FilterOutlierTrainingSamples(alignedSamples, validMasks, domainMask, settings.OutlierSampleZThreshold, token);
                    alignedSamples = filtered.KeptSamples;
                    validMasks = filtered.KeptMasks;
                    rejectedSampleIndices = filtered.RejectedIndices;
                    rejectedSamplesCount = rejectedSampleIndices.Count;
                    acceptedSamplesCount = alignedSamples.Count;
                }

                if (settings.TextureModelEnabled)
                    (textureMean, textureStd) = BuildTextureModel(alignedSamples, width, height, token);

                if (settings.ReferenceAggregation == "minDiff")
                {
                    var minDiff = ComputeMinDiffReference(sourceValues, alignedSamples, validMasks, width, height, effectiveDomainMask, settings, token);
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
                    var mad = ComputeMadModel(alignedSamples, validMasks, anchor, acceptedSamplesCount, token);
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
                    mean = new float[pixelCount];
                    modelStdDev = new float[pixelCount];
                    minValid = int.MaxValue; maxValid = 0; fewer = 0;
                    var values = new List<float>(alignedSamples.Count);
                    for (var i = 0; i < pixelCount; i++)
                    {
                        if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                        values.Clear();
                        for (var s = 0; s < alignedSamples.Count; s++)
                            if (validMasks[s][i] != 0) values.Add(alignedSamples[s][i]);
                        if (values.Count == 0) { values.Add(anchor[i]); }
                        var count = values.Count;
                        minValid = Math.Min(minValid, count); maxValid = Math.Max(maxValid, count);
                        if (count < referenceSamples.Count) fewer++;
                        values.Sort();
                        mean[i] = count % 2 == 1 ? values[count / 2] : 0.5f * (values[count / 2 - 1] + values[count / 2]);
                        if (count > 1)
                        {
                            var sampleMean = 0d; foreach (var v in values) sampleMean += v; sampleMean /= count;
                            var sumSq = 0d; foreach (var v in values) sumSq += (v - sampleMean) * (v - sampleMean);
                            modelStdDev[i] = (float)Math.Sqrt(sumSq / (count - 1));
                        }
                    }
                }
            }
            else
            {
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
                    var sampleShiftX = 0d; var sampleShiftY = 0d;
                    if (registrationEnabled && settings.RegistrationMode == "translation")
                    {
                        var sampleShift = ReferenceAlignment.SearchShift(anchor, sampleValues, width, height,
                            settings.RegistrationTolerance, domainMask, token, settings.SubpixelRegistration);
                        sampleShiftX = sampleShift.ShiftX; sampleShiftY = sampleShift.ShiftY;
                        alignmentErrors.Add(sampleShift.MeanAbsoluteDifference);
                        var displacementLimit = settings.MaxReferenceDisplacement > 0 ? settings.MaxReferenceDisplacement : settings.RegistrationTolerance;
                        if (Math.Abs(sampleShiftX) > displacementLimit || Math.Abs(sampleShiftY) > displacementLimit)
                            throw new InvalidOperationException($"reference{sampleIndex + 1} relative displacement ({sampleShiftX:F3},{sampleShiftY:F3}) exceeds {displacementLimit:F3} px.");
                        registrations.Add(new { referenceIndex = sampleIndex + 1, shiftX = sampleShiftX, shiftY = sampleShiftY, subpixel = settings.SubpixelRegistration, error = sampleShift.MeanAbsoluteDifference });
                        if (settings.MaxRegistrationError > 0 && sampleShift.MeanAbsoluteDifference > settings.MaxRegistrationError)
                            throw new InvalidOperationException($"reference{sampleIndex + 1} alignment error {sampleShift.MeanAbsoluteDifference:F3} exceeds maxRegistrationError {settings.MaxRegistrationError:F3}.");
                        ReferenceAlignment.AccumulateAlignedSample(mean, m2, sampleCounts, sampleValues, width, height, sampleShiftX, sampleShiftY, token);
                    }
                    else if (registrationEnabled)
                    {
                        var reg = ReferenceRegistration.Register(anchor, sampleValues, width, height, settings.RegistrationMode,
                            settings.RegistrationTolerance, domainMask, settings.SubpixelRegistration, maxValue, token);
                        sampleShiftX = reg.ShiftX; sampleShiftY = reg.ShiftY;
                        alignmentErrors.Add(reg.Error);
                        var displacementLimit = settings.MaxReferenceDisplacement > 0 ? settings.MaxReferenceDisplacement : settings.RegistrationTolerance;
                        if (Math.Abs(sampleShiftX) > displacementLimit || Math.Abs(sampleShiftY) > displacementLimit)
                            throw new InvalidOperationException($"reference{sampleIndex + 1} relative displacement ({sampleShiftX:F3},{sampleShiftY:F3}) exceeds {displacementLimit:F3} px.");
                        registrations.Add(new
                        {
                            referenceIndex = sampleIndex + 1, shiftX = sampleShiftX, shiftY = sampleShiftY,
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
                modelStdDev = ReferenceAlignment.SampleStdDev(m2, sampleCounts, token);
                minValid = sampleCounts.Min();
                maxValid = sampleCounts.Max();
                fewer = sampleCounts.LongCount(count => count < referenceSamples.Count);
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
                if (defectPixels > 0 && domainCount > 0)
                {
                    var radius = Math.Clamp(Math.Max(2, settings.RegistrationTolerance), 2, 10);
                    using var defectMat = new Mat(height, width, MatType.CV_8UC1);
                    defectMat.SetArray(defectMask);
                    using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * radius + 1, 2 * radius + 1));
                    using var dilated = new Mat();
                    Cv2.Dilate(defectMat, dilated, kernel);
                    dilated.GetArray(out byte[] dilatedBytes);
                    var maskedDomain = new byte[pixelCount];
                    long maskedDomainCount = 0;
                    for (var i = 0; i < pixelCount; i++)
                    {
                        if (effectiveDomainMask[i] != 0 && dilatedBytes[i] == 0) { maskedDomain[i] = 255; maskedDomainCount++; }
                    }
                    if (maskedDomainCount >= Math.Max(16, (long)(domainCount * 0.25)))
                    {
                        var stage2 = RegisterAndApply(sourceValues, meanBeforeWarp, stdBeforeWarp, width, height, maskedDomain, settings, maxValue, token);
                        mean = stage2.Warped; modelStdDev = stage2.StdDev;
                        gain = stage2.Gain; offset = stage2.Offset; shiftX = stage2.ShiftX; shiftY = stage2.ShiftY;
                        sourceRegistrationError = stage2.Error;
                        quality = stage2.Quality; overlap = stage2.OverlapRatio; inliers = stage2.Inliers;
                        rotation = stage2.RotationDeg; scaleValue = stage2.Scale; transform = stage2.Transform; status = stage2.Status;
                        registrations.Add(new
                        {
                            referenceIndex = 0, stage = 2, shiftX = stage2.ShiftX, shiftY = stage2.ShiftY,
                            subpixel = settings.SubpixelRegistration, error = stage2.Error,
                            mode = settings.RegistrationMode, quality = Math.Round(stage2.Quality, 6),
                            rotationDeg = Math.Round(stage2.RotationDeg, 4), scale = Math.Round(stage2.Scale, 6),
                            maskedPixels = defectPixels
                        });
                        twoStageApplied = true; maskedPixels = defectPixels;
                    }
                }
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
        return new ModelResult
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

    private sealed record MinDiffReference(
        float[] Values, float[] StdDev, int[] MatchIndex, double[] Contribution, double Consistency,
        int MinValid, int MaxValid, long Fewer);

    /// <summary>
    /// Min-difference reference aggregation: for each local block, pick the aligned reference whose
    /// clipped per-pixel residual to the live source is smallest, then use that single reference's
    /// values across the whole block. Block-wise selection enforces spatial consistency so an
    /// individual pixel cannot cherry-pick a reference that hides a real defect, and clipping the
    /// residual prevents an actual defect from steering the choice. It runs on references that have
    /// already been registered and gain/offset compensated (i.e. aligned + brightness normalized).
    /// </summary>
    private static MinDiffReference ComputeMinDiffReference(float[] source, List<float[]> samples,
        List<byte[]> validMasks, int width, int height, byte[] domainMask, Settings settings, CancellationToken token)
    {
        var pixelCount = source.Length;
        var values = new float[pixelCount];
        var stdDev = new float[pixelCount];
        var matchIndex = new int[pixelCount];
        var contribution = new long[samples.Count];
        var minValid = int.MaxValue; var maxValid = 0; long fewer = 0;

        var buffer = new List<float>(samples.Count);
        for (var i = 0; i < pixelCount; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            buffer.Clear();
            var sum = 0d;
            for (var s = 0; s < samples.Count; s++)
                if (validMasks[s][i] != 0) { buffer.Add(samples[s][i]); sum += samples[s][i]; }
            var count = buffer.Count;
            if (count == 0) { values[i] = samples[0][i]; count = 1; }
            else values[i] = (float)(sum / buffer.Count);
            minValid = Math.Min(minValid, count); maxValid = Math.Max(maxValid, count);
            if (count < samples.Count) fewer++;
            if (buffer.Count > 1)
            {
                var mean = sum / buffer.Count;
                var sumSq = 0d;
                foreach (var v in buffer) sumSq += (v - mean) * (v - mean);
                stdDev[i] = (float)Math.Sqrt(sumSq / (buffer.Count - 1));
            }
        }

        var cap = Math.Max(1.0, settings.Threshold);
        const int blockSize = 16;
        for (var blockY = 0; blockY < height; blockY += blockSize)
        for (var blockX = 0; blockX < width; blockX += blockSize)
        {
            token.ThrowIfCancellationRequested();
            var y1 = Math.Min(height, blockY + blockSize);
            var x1 = Math.Min(width, blockX + blockSize);
            var bestSample = -1; var bestScore = double.MaxValue;
            for (var s = 0; s < samples.Count; s++)
            {
                var score = 0d; var seen = 0;
                for (var y = blockY; y < y1; y++)
                for (var x = blockX; x < x1; x++)
                {
                    var index = y * width + x;
                    if (domainMask[index] == 0 || validMasks[s][index] == 0) continue;
                    var residual = Math.Abs((double)source[index] - samples[s][index]);
                    if (residual > cap) residual = cap;
                    score += residual; seen++;
                }
                if (seen > 0 && score < bestScore) { bestScore = score; bestSample = s; }
            }
            if (bestSample < 0) continue;
            for (var y = blockY; y < y1; y++)
            for (var x = blockX; x < x1; x++)
            {
                var index = y * width + x;
                if (domainMask[index] == 0 || validMasks[bestSample][index] == 0) continue;
                values[index] = samples[bestSample][index];
                matchIndex[index] = bestSample + 1;
                contribution[bestSample]++;
            }
        }

        long assigned = 0;
        foreach (var c in contribution) assigned += c;
        var shares = new double[samples.Count];
        long dominant = 0;
        for (var s = 0; s < samples.Count; s++)
        {
            shares[s] = assigned > 0 ? (double)contribution[s] / assigned : 0;
            if (contribution[s] > dominant) dominant = contribution[s];
        }
        var consistency = assigned > 0 ? (double)dominant / assigned : 0;
        return new MinDiffReference(values, stdDev, matchIndex, shares, consistency, minValid, maxValid, fewer);
    }

    private static SourceRegistrationResult RegisterAndApply(float[] sourceValues, float[] modelValues, float[]? modelStd,
        int width, int height, byte[] mask, Settings settings, double maxValue, CancellationToken token)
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

    /// <summary>
    /// 每个分区只做受上限约束的平移，用来吸收整幅刚体配准吃不掉的局部姿态差。
    /// 形变量被限制在 maxDeformationPx 内，避免把真实缺陷配准掉。
    /// </summary>
    private static float[] ApplyLocalPartition(float[] source, float[] reference, int width, int height, byte[]? domain,
        Settings settings, CancellationToken token, out double deformation)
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
