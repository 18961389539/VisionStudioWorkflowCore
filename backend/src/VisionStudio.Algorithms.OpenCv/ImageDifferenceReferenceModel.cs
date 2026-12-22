using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal sealed record ReferenceSampleQuality(
    int Index, bool Accepted, IReadOnlyList<string> Reasons,
    double Mean, double StdDev, double Min, double Max, double SaturationRatio,
    double ShiftX, double ShiftY, double? ResidualScore);

internal sealed record ReferenceModelOptions(
    string ModelMode, bool RejectOutliers, double TrimRatio, int MinValidReferences,
    string AlignmentMode, int AlignmentTolerance, double OutlierThreshold,
    double QualityMinStd, double QualityMaxSaturation, double SaturationThreshold);

internal sealed class ReferenceModelResult : IDisposable
{
    public required Mat Background { get; init; }
    public required Mat Fluctuation { get; init; }
    public required IReadOnlyList<ReferenceSampleQuality> Samples { get; init; }
    public required IReadOnlyList<int> KeepIndices { get; init; }
    public int ReferenceCount { get; init; }
    public int ValidReferenceCount { get; init; }
    public int RejectedReferenceCount { get; init; }
    public double FluctuationMean { get; init; }
    public double FluctuationMax { get; init; }

    public void Dispose()
    {
        Background.Dispose();
        Fluctuation.Dispose();
    }
}

/// <summary>多参考图建模：质量检查、亚像素配准、异常参考剔除、均值/中值/截尾均值聚合与像素波动图。</summary>
internal static class ImageDifferenceReferenceModel
{
    public static ReferenceModelResult Build(
        IReadOnlyList<Mat> references, Mat? domainMask, ReferenceModelOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (references.Count == 0) throw new InvalidOperationException("image.difference reference model requires at least one reference image.");
        var width = references[0].Cols;
        var height = references[0].Rows;
        if (width < 1 || height < 1) throw new InvalidOperationException("image.difference reference model requires non-empty reference images.");
        foreach (var reference in references)
            if (reference.Empty() || reference.Cols != width || reference.Rows != height || reference.Type() != MatType.CV_32FC1)
                throw new InvalidOperationException("image.difference reference images must be equal-size CV_32FC1 grayscale images.");
        if (options.ModelMode is not ("mean" or "median" or "trimmedMean"))
            throw new InvalidOperationException($"image.difference multiReferenceMode '{options.ModelMode}' is not supported.");
        if (!double.IsFinite(options.TrimRatio) || options.TrimRatio is < 0 or > 0.49)
            throw new InvalidOperationException("image.difference referenceTrimRatio must be finite in 0..0.49.");
        if (options.MinValidReferences < 1 || options.MinValidReferences > references.Count)
            throw new InvalidOperationException($"image.difference minValidReferences must be in 1..{references.Count}.");

        var domainBytes = ToDomainBytes(domainMask, width, height, cancellationToken);
        var count = references.Count;
        var samples = new List<ReferenceSampleQuality>(count);
        var qualityReasons = new List<string>[count];
        var aligned = new Mat?[count];
        var extraAligned = new List<Mat>();
        Mat? background = null;
        Mat? fluctuation = null;
        try
        {
            aligned[0] = references[0];
            var shiftX = new double[count];
            var shiftY = new double[count];
            double[] metricsMean = new double[count], metricsStd = new double[count],
                metricsMin = new double[count], metricsMax = new double[count], metricsSat = new double[count];
            for (var i = 0; i < count; i++)
            {
                var m = MeasureQuality(references[i], domainBytes, options.SaturationThreshold, cancellationToken);
                metricsMean[i] = m.Mean; metricsStd[i] = m.StdDev; metricsMin[i] = m.Min;
                metricsMax[i] = m.Max; metricsSat[i] = m.SaturationRatio;
                qualityReasons[i] = new List<string>();
                if (options.QualityMinStd > 0 && m.StdDev < options.QualityMinStd) qualityReasons[i].Add("low-contrast");
                if (options.QualityMaxSaturation > 0 && options.QualityMaxSaturation < 1
                    && m.SaturationRatio > options.QualityMaxSaturation) qualityReasons[i].Add("saturated");
            }
            for (var i = 1; i < count; i++)
            {
                if (options.AlignmentMode is "none" or "")
                {
                    aligned[i] = references[i];
                    continue;
                }
                try
                {
                    using var result = ImageDifferenceRegistration.Register(
                        references[0], references[i], domainMask, options.AlignmentMode,
                        options.AlignmentTolerance, true, 0, cancellationToken);
                    shiftX[i] = result.ShiftX; shiftY[i] = result.ShiftY;
                    var clone = result.WarpedReference.Clone();
                    extraAligned.Add(clone);
                    aligned[i] = clone;
                }
                catch (InvalidOperationException ex)
                {
                    qualityReasons[i].Add($"alignment-failed:{ex.Message}");
                    if (!options.RejectOutliers)
                        throw new InvalidOperationException($"image.difference reference {i + 1} alignment failed: {ex.Message}", ex);
                    aligned[i] = null;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();

            var eligible = new List<int>();
            for (var i = 0; i < count; i++)
                if (aligned[i] is not null && qualityReasons[i].Count == 0) eligible.Add(i);
            var baseline = eligible.Count > 0
                ? eligible
                : Enumerable.Range(0, count).Where(i => aligned[i] is not null).ToList();
            if (baseline.Count == 0)
                throw new InvalidOperationException("image.difference reference model has no usable reference images after alignment.");
            var residuals = new double[count];
            var rowBuffers = new float[count][];
            for (var i = 0; i < count; i++)
                if (aligned[i] is not null) rowBuffers[i] = new float[width];
            var values = new float[count];
            var medianValues = new float[count];
            long scorePixels = 0;
            for (var y = 0; y < height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (var i = 0; i < count; i++)
                    if (aligned[i] is not null) aligned[i]!.AsRows<float>()[y].CopyTo(rowBuffers[i]);
                for (var x = 0; x < width; x++)
                {
                    var index = y * width + x;
                    if (domainBytes is not null && domainBytes[index] == 0) continue;
                    for (var k = 0; k < baseline.Count; k++) medianValues[k] = rowBuffers[baseline[k]][x];
                    Array.Sort(medianValues, 0, baseline.Count);
                    var median = baseline.Count % 2 == 1
                        ? medianValues[baseline.Count / 2]
                        : (medianValues[baseline.Count / 2 - 1] + medianValues[baseline.Count / 2]) * 0.5f;
                    for (var i = 0; i < count; i++)
                        if (aligned[i] is not null) residuals[i] += Math.Abs(rowBuffers[i][x] - median);
                    scorePixels++;
                }
            }
            if (scorePixels > 0)
                for (var i = 0; i < count; i++) residuals[i] /= scorePixels;

            var accepted = new bool[count];
            for (var i = 0; i < count; i++)
                accepted[i] = aligned[i] is not null && (!options.RejectOutliers || qualityReasons[i].Count == 0);
            if (options.RejectOutliers)
            {
                var candidates = Enumerable.Range(0, count).Where(i => accepted[i]).ToList();
                if (candidates.Count >= 2 && (candidates.Count >= 3 || options.OutlierThreshold > 0))
                {
                    var sortedScores = candidates.Select(i => residuals[i]).OrderBy(value => value).ToArray();
                    var medianScore = sortedScores.Length % 2 == 1
                        ? sortedScores[sortedScores.Length / 2]
                        : (sortedScores[sortedScores.Length / 2 - 1] + sortedScores[sortedScores.Length / 2]) / 2;
                    var deviations = sortedScores.Select(value => Math.Abs(value - medianScore)).OrderBy(value => value).ToArray();
                    var mad = deviations.Length % 2 == 1
                        ? deviations[deviations.Length / 2]
                        : (deviations[deviations.Length / 2 - 1] + deviations[deviations.Length / 2]) / 2;
                    var threshold = options.OutlierThreshold > 0
                        ? options.OutlierThreshold
                        : medianScore + Math.Max(3 * 1.4826 * mad, 1.0);
                    foreach (var i in candidates)
                    {
                        if (residuals[i] <= threshold) continue;
                        accepted[i] = false;
                        qualityReasons[i].Add($"outlier-residual:{residuals[i]:0.###}>{threshold:0.###}");
                    }
                }
            }
            var keep = Enumerable.Range(0, count).Where(i => accepted[i]).ToList();
            if (keep.Count < options.MinValidReferences)
                throw new InvalidOperationException(
                    $"image.difference reference outlier rejection kept {keep.Count} of {count} references, below minValidReferences {options.MinValidReferences}.");

            background = new Mat(height, width, MatType.CV_32FC1);
            fluctuation = new Mat(height, width, MatType.CV_32FC1);
            var backgroundRows = background.AsRows<float>();
            var fluctuationRows = fluctuation.AsRows<float>();
            double fluctuationSum = 0, fluctuationMax = 0;
            long fluctuationCount = 0;
            for (var y = 0; y < height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (var i = 0; i < count; i++)
                    if (aligned[i] is not null) aligned[i]!.AsRows<float>()[y].CopyTo(rowBuffers[i]);
                var backgroundRow = backgroundRows[y];
                var fluctuationRow = fluctuationRows[y];
                for (var x = 0; x < width; x++)
                {
                    for (var k = 0; k < keep.Count; k++) values[k] = rowBuffers[keep[k]][x];
                    double modelValue;
                    double sum = 0;
                    for (var k = 0; k < keep.Count; k++) sum += values[k];
                    var mean = sum / keep.Count;
                    if (options.ModelMode == "mean") modelValue = mean;
                    else
                    {
                        Array.Sort(values, 0, keep.Count);
                        if (options.ModelMode == "median")
                            modelValue = keep.Count % 2 == 1
                                ? values[keep.Count / 2]
                                : (values[keep.Count / 2 - 1] + values[keep.Count / 2]) / 2d;
                        else
                        {
                            var trim = Math.Min((int)Math.Floor(keep.Count * options.TrimRatio), (keep.Count - 1) / 2);
                            double trimmedSum = 0;
                            for (var k = trim; k < keep.Count - trim; k++) trimmedSum += values[k];
                            modelValue = trimmedSum / (keep.Count - trim * 2);
                        }
                    }
                    double variance = 0;
                    if (keep.Count > 1)
                    {
                        for (var k = 0; k < keep.Count; k++)
                        {
                            var delta = values[k] - mean;
                            variance += delta * delta;
                        }
                        variance /= keep.Count - 1;
                    }
                    var std = Math.Sqrt(Math.Max(0, variance));
                    backgroundRow[x] = (float)modelValue;
                    fluctuationRow[x] = (float)std;
                    if (domainBytes is null || domainBytes[y * width + x] != 0)
                    {
                        fluctuationSum += std;
                        if (std > fluctuationMax) fluctuationMax = std;
                        fluctuationCount++;
                    }
                }
            }
            for (var i = 0; i < count; i++)
            {
                samples.Add(new ReferenceSampleQuality(i, accepted[i], qualityReasons[i].ToArray(),
                    metricsMean[i], metricsStd[i], metricsMin[i], metricsMax[i], metricsSat[i],
                    shiftX[i], shiftY[i], aligned[i] is null ? null : Math.Round(residuals[i], 6)));
            }
            var resultBackground = background;
            var resultFluctuation = fluctuation;
            background = null; fluctuation = null;
            return new ReferenceModelResult
            {
                Background = resultBackground, Fluctuation = resultFluctuation,
                Samples = samples, KeepIndices = keep, ReferenceCount = count,
                ValidReferenceCount = keep.Count, RejectedReferenceCount = count - keep.Count,
                FluctuationMean = fluctuationCount > 0 ? fluctuationSum / fluctuationCount : 0,
                FluctuationMax = fluctuationMax
            };
        }
        catch
        {
            background?.Dispose();
            fluctuation?.Dispose();
            throw;
        }
        finally
        {
            foreach (var mat in extraAligned) mat.Dispose();
        }
    }

    private static byte[]? ToDomainBytes(Mat? mask, int width, int height, CancellationToken cancellationToken)
    {
        if (mask is null || mask.Empty()) return null;
        if (mask.Cols != width || mask.Rows != height || mask.Depth() != MatType.CV_8U || mask.Channels() != 1)
            throw new InvalidOperationException("image.difference mask must be an 8-bit single-channel image matching the reference images.");
        var rows = mask.AsRows<byte>();
        var bytes = new byte[checked(width * height)];
        for (var y = 0; y < height; y++)
        {
            if ((y & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            var row = rows[y];
            for (var x = 0; x < width; x++) bytes[y * width + x] = row[x] != 0 ? (byte)255 : (byte)0;
        }
        return bytes;
    }

    private static (double Mean, double StdDev, double Min, double Max, double SaturationRatio) MeasureQuality(
        Mat image, byte[]? domainMask, double saturationThreshold, CancellationToken cancellationToken)
    {
        var width = image.Cols; var height = image.Rows;
        var rows = image.AsRows<float>();
        double sum = 0, sumSq = 0, min = double.PositiveInfinity, max = double.NegativeInfinity;
        long count = 0, saturated = 0;
        for (var y = 0; y < height; y++)
        {
            if ((y & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            var row = rows[y];
            for (var x = 0; x < width; x++)
            {
                var index = y * width + x;
                if (domainMask is not null && domainMask[index] == 0) continue;
                var value = row[x];
                if (!float.IsFinite(value)) continue;
                count++;
                sum += value; sumSq += (double)value * value;
                if (value < min) min = value; if (value > max) max = value;
                if (saturationThreshold > 0 && value >= saturationThreshold) saturated++;
            }
        }
        if (count == 0) return (0, 0, 0, 0, 0);
        var mean = sum / count;
        var variance = Math.Max(0, sumSq / count - mean * mean);
        return (mean, Math.Sqrt(variance), min, max, (double)saturated / count);
    }
}