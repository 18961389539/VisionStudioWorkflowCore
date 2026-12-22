using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.ExternalTrain;

namespace VisionStudio.Engine.Nodes;

public sealed partial class ReferenceCompareNode
{
    private sealed record StatisticalDiagnostics(
        int AcceptedTrainingSamples,
        int RejectedTrainingSamples,
        IReadOnlyList<int> RejectedSampleIndices,
        double MaxZScore,
        double MeanZScore,
        string ModelVersion,
        string ModelHash,
        string ModelManifestJson,
        int ValidationSampleCount,
        double ValidationFalsePositiveRate,
        double ValidationMaxZScore,
        double ValidationMeanZScore,
        bool ValidationPass,
        string ValidationReportJson);

    private static (List<float[]> KeptSamples, List<byte[]> KeptMasks, List<int> RejectedIndices) FilterOutlierTrainingSamples(
        List<float[]> alignedSamples,
        List<byte[]> validMasks,
        byte[] domainMask,
        double outlierZThreshold,
        CancellationToken token)
    {
        if (alignedSamples.Count < 4 || outlierZThreshold <= 0)
            return (alignedSamples, validMasks, []);

        var pixelCount = alignedSamples[0].Length;
        var sampleCount = alignedSamples.Count;
        var stride = Math.Max(1, pixelCount / 4096);

        // Estimate per-pixel initial median across sampled pixels for robust outlier scoring
        var sampleScores = new double[sampleCount];
        var buf = new float[sampleCount];
        var domainSampled = 0;
        for (var i = 0; i < pixelCount; i += stride)
        {
            if (domainMask[i] == 0) continue;
            var n = 0;
            for (var s = 0; s < sampleCount; s++)
            {
                if (validMasks[s][i] != 0) buf[n++] = alignedSamples[s][i];
            }
            if (n < 3) continue;
            Array.Sort(buf, 0, n);
            var med = buf[n / 2];
            domainSampled++;
            for (var s = 0; s < sampleCount; s++)
            {
                if (validMasks[s][i] != 0)
                    sampleScores[s] += Math.Abs(alignedSamples[s][i] - med);
            }
        }
        if (domainSampled == 0)
            return (alignedSamples, validMasks, []);

        for (var s = 0; s < sampleCount; s++)
            sampleScores[s] /= domainSampled;

        var sortedScores = (double[])sampleScores.Clone();
        Array.Sort(sortedScores);
        var medianScore = sortedScores[sampleCount / 2];
        var absDevs = sortedScores.Select(v => Math.Abs(v - medianScore)).OrderBy(v => v).ToArray();
        var madScore = Math.Max(1e-3, 1.4826 * absDevs[absDevs.Length / 2]);
        var cutoff = medianScore + outlierZThreshold * madScore;

        var keptSamples = new List<float[]>(sampleCount);
        var keptMasks = new List<byte[]>(sampleCount);
        var rejected = new List<int>();
        for (var s = 0; s < sampleCount; s++)
        {
            token.ThrowIfCancellationRequested();
            if (sampleScores[s] > cutoff && keptSamples.Count + (sampleCount - s - 1) >= 2)
            {
                rejected.Add(s);
                continue;
            }
            keptSamples.Add(alignedSamples[s]);
            keptMasks.Add(validMasks[s]);
        }

        if (keptSamples.Count < 2)
            return (alignedSamples, validMasks, []);

        return (keptSamples, keptMasks, rejected);
    }

    private static (float[] Center, float[] MadScale, int MinValid, int MaxValid, long Fewer) ComputeMadModel(
        IReadOnlyList<float[]> alignedSamples,
        IReadOnlyList<byte[]> validMasks,
        float[] fallback,
        int totalReferenceCount,
        CancellationToken token)
    {
        var pixelCount = fallback.Length;
        var center = new float[pixelCount];
        var madScale = new float[pixelCount];
        var minValid = int.MaxValue;
        var maxValid = 0;
        long fewer = 0;
        var values = new float[alignedSamples.Count];
        var deviations = new float[alignedSamples.Count];

        for (var i = 0; i < pixelCount; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            var n = 0;
            for (var s = 0; s < alignedSamples.Count; s++)
            {
                if (validMasks[s][i] != 0) values[n++] = alignedSamples[s][i];
            }
            if (n == 0)
            {
                center[i] = fallback[i];
                madScale[i] = 0f;
                minValid = Math.Min(minValid, 0);
                fewer++;
                continue;
            }
            minValid = Math.Min(minValid, n);
            maxValid = Math.Max(maxValid, n);
            if (n < totalReferenceCount) fewer++;

            Array.Sort(values, 0, n);
            var median = (n & 1) == 1
                ? values[n / 2]
                : 0.5f * (values[n / 2 - 1] + values[n / 2]);
            center[i] = median;

            if (n > 1)
            {
                for (var j = 0; j < n; j++)
                    deviations[j] = MathF.Abs(values[j] - median);
                Array.Sort(deviations, 0, n);
                var mad = (n & 1) == 1
                    ? deviations[n / 2]
                    : 0.5f * (deviations[n / 2 - 1] + deviations[n / 2]);
                madScale[i] = 1.4826f * mad;
            }
        }
        return (center, madScale, minValid == int.MaxValue ? 0 : minValid, maxValid, fewer);
    }

    private static (float[] TexMean, float[] TexStd) BuildTextureModel(
        IReadOnlyList<float[]> alignedSamples, int width, int height, CancellationToken token)
    {
        var pixelCount = width * height;
        var texMean = new float[pixelCount];
        var m2 = new float[pixelCount];
        var count = 0;

        foreach (var sample in alignedSamples)
        {
            token.ThrowIfCancellationRequested();
            var grad = ComputeGradientMagnitude(sample, width, height);
            count++;
            for (var i = 0; i < pixelCount; i++)
            {
                var delta = grad[i] - texMean[i];
                texMean[i] += delta / count;
                var delta2 = grad[i] - texMean[i];
                m2[i] += delta * delta2;
            }
        }

        var texStd = new float[pixelCount];
        if (count > 1)
        {
            var inv = 1.0f / (count - 1);
            for (var i = 0; i < pixelCount; i++)
                texStd[i] = MathF.Sqrt(Math.Max(0f, m2[i] * inv));
        }
        return (texMean, texStd);
    }

    private static float[] ComputeGradientMagnitude(float[] values, int width, int height)
    {
        using var mat = new Mat(height, width, MatType.CV_32FC1);
        mat.SetArray(values);
        using var gx = new Mat();
        using var gy = new Mat();
        using var mag = new Mat();
        Cv2.Sobel(mat, gx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(mat, gy, MatType.CV_32F, 0, 1, 3);
        Cv2.Magnitude(gx, gy, mag);
        mag.GetArray(out float[] result);
        return result;
    }

    private static (float[] ZMap, double MaxZ, double MeanZ) ComputeZScoreMap(
        float[] sourceValues,
        float[] modelMean,
        float[]? modelStd,
        byte[] domainMask,
        int width,
        int height,
        double epsilon,
        float[]? texMean,
        float[]? texStd,
        double textureWeight)
    {
        var (zMap, maxZ, meanZ, _) = ComputeZScoreMapWithCount(
            sourceValues, modelMean, modelStd, domainMask, width, height, epsilon, texMean, texStd, textureWeight, double.PositiveInfinity);
        return (zMap, maxZ, meanZ);
    }

    private static (float[] ZMap, double MaxZ, double MeanZ, long ExceedCount) ComputeZScoreMapWithCount(
        float[] sourceValues,
        float[] modelMean,
        float[]? modelStd,
        byte[] domainMask,
        int width,
        int height,
        double epsilon,
        float[]? texMean,
        float[]? texStd,
        double textureWeight,
        double zThreshold)
    {
        var length = sourceValues.Length;
        var zMap = new float[length];
        var eps = (float)Math.Max(1e-3, epsilon);
        float[]? srcGrad = texMean is not null && textureWeight > 0 ? ComputeGradientMagnitude(sourceValues, width, height) : null;
        var wTex = (float)Math.Clamp(textureWeight, 0, 1);

        double maxZ = 0d, sumZ = 0d;
        long count = 0, exceed = 0;
        for (var i = 0; i < length; i++)
        {
            if (domainMask[i] == 0) continue;
            var sigma = modelStd is not null ? modelStd[i] : 0f;
            var z = MathF.Abs(sourceValues[i] - modelMean[i]) / (sigma + eps);
            if (srcGrad is not null && texMean is not null && texStd is not null)
            {
                var tz = MathF.Abs(srcGrad[i] - texMean[i]) / (texStd[i] + eps);
                z = (1f - wTex) * z + wTex * tz;
            }
            zMap[i] = z;
            if (z > maxZ) maxZ = z;
            if (z > zThreshold) exceed++;
            sumZ += z;
            count++;
        }
        return (zMap, maxZ, count > 0 ? sumZ / count : 0d, exceed);
    }

    private static Mat BuildAnomalyHeatmap(float[] zMap, int width, int height, double maxScaleZ)
    {
        var scale = (float)(255.0 / Math.Max(1.0, maxScaleZ));
        var scaled = new byte[zMap.Length];
        for (var i = 0; i < zMap.Length; i++)
            scaled[i] = (byte)Math.Clamp(Math.Round(zMap[i] * scale), 0, 255);
        using var gray = new Mat(height, width, MatType.CV_8UC1);
        gray.SetArray(scaled);
        var color = new Mat();
        Cv2.ApplyColorMap(gray, color, ColormapTypes.Inferno);
        return color;
    }

    private static (string Version, string Hash, string ManifestJson) BuildModelManifest(
        string referenceVersion,
        string aggregation,
        int width,
        int height,
        int totalSamples,
        int acceptedSamples,
        int rejectedSamples,
        float[] modelMean,
        float[]? modelStd)
    {
        var version = string.IsNullOrWhiteSpace(referenceVersion) ? "1.0.0" : referenceVersion;
        using var sha = SHA256.Create();
        var header = Encoding.UTF8.GetBytes($"{version}|{aggregation}|{width}x{height}|{acceptedSamples}/{totalSamples}");
        sha.TransformBlock(header, 0, header.Length, null, 0);
        var stride = Math.Max(1, modelMean.Length / 1024);
        var sampleBytes = new byte[8];
        for (var i = 0; i < modelMean.Length; i += stride)
        {
            BitConverter.TryWriteBytes(sampleBytes.AsSpan(0, 4), modelMean[i]);
            BitConverter.TryWriteBytes(sampleBytes.AsSpan(4, 4), modelStd is not null ? modelStd[i] : 0f);
            sha.TransformBlock(sampleBytes, 0, 8, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        var hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
        var manifest = JsonSerializer.Serialize(new
        {
            modelVersion = version,
            modelHash = hash,
            aggregation,
            width,
            height,
            totalTrainingSamples = totalSamples,
            acceptedTrainingSamples = acceptedSamples,
            rejectedTrainingSamples = rejectedSamples,
            hasVarianceModel = modelStd is not null
        });
        return (version, hash, manifest);
    }

    private static (int Count, double Fpr, double MaxZ, double MeanZ, bool Pass, string ReportJson) EvaluateValidationSet(
        string validationPackagePath,
        int width,
        int height,
        float[] modelMean,
        float[]? modelStd,
        byte[] domainMask,
        double zEpsilon,
        double zThreshold,
        float[]? texMean,
        float[]? texStd,
        double textureWeight,
        double maxFalsePositiveRate,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(validationPackagePath))
            return (0, 0d, 0d, 0d, true, "{}");

        var paths = ExternalTrainPackage.ResolveRuntimePaths(validationPackagePath).ReferencePaths;
        if (paths.Count == 0)
            throw new InvalidOperationException("defect.referenceCompare validationPackagePath contains no validation images.");

        var perImage = new List<object>(paths.Count);
        double globalMaxZ = 0d, sumMeanZ = 0d;
        var failedCount = 0;

        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            using var mat = Cv2.ImRead(path, ImreadModes.Unchanged);
            if (mat.Empty())
                throw new InvalidOperationException($"defect.referenceCompare could not load validation image '{path}'.");
            if (mat.Width != width || mat.Height != height)
                throw new InvalidOperationException($"Validation image '{path}' ({mat.Width}x{mat.Height}) does not match model ({width}x{height}).");
            using var vi = VisionImage.Own(mat.Clone());
            using var gray = DefectNodeHelpers.Gray(vi, true);
            var vals = GrayValues(gray);
            var (_, maxZ, meanZ, exceedCount) = ComputeZScoreMapWithCount(vals, modelMean, modelStd, domainMask, width, height, zEpsilon, texMean, texStd, textureWeight, zThreshold);
            var isFp = exceedCount >= 5;
            if (isFp) failedCount++;
            if (maxZ > globalMaxZ) globalMaxZ = maxZ;
            sumMeanZ += meanZ;
            perImage.Add(new { path = Path.GetFileName(path), maxZScore = Math.Round(maxZ, 4), meanZScore = Math.Round(meanZ, 4), falsePositive = isFp });
        }

        var fpr = (double)failedCount / paths.Count;
        var meanZAll = sumMeanZ / paths.Count;
        var pass = fpr <= maxFalsePositiveRate + 1e-9;
        var reportJson = JsonSerializer.Serialize(new
        {
            sampleCount = paths.Count,
            falsePositiveCount = failedCount,
            falsePositiveRate = Math.Round(fpr, 6),
            maxFalsePositiveRate,
            maxZScore = Math.Round(globalMaxZ, 4),
            meanZScore = Math.Round(meanZAll, 4),
            pass,
            samples = perImage
        });
        return (paths.Count, fpr, globalMaxZ, meanZAll, pass, reportJson);
    }
}
