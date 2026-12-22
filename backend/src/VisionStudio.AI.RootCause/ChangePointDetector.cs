namespace VisionStudio.AI.RootCause;

public sealed record ChangePointResult(
    bool Detected,
    DateTimeOffset? AnomalyStartedAt,
    int SplitIndex,
    double BaselineNgRate,
    double AnomalyNgRate,
    double NgRateDelta);

/// <summary>
/// NG 率变点检测器：在有序生产样本中寻找使前后段 NG 率差异最大的统计变点。
/// </summary>
public static class ChangePointDetector
{
    public static ChangePointResult Detect(IReadOnlyList<RootCauseObservationSample> samples)
    {
        if (samples.Count < 4)
        {
            var overallRate = samples.Count == 0 ? 0 : samples.Count(s => s.IsNg) / (double)samples.Count;
            return new ChangePointResult(false, null, 0, overallRate, overallRate, 0);
        }

        var prefixNg = new int[samples.Count + 1];
        for (var i = 0; i < samples.Count; i++)
            prefixNg[i + 1] = prefixNg[i] + (samples[i].IsNg ? 1 : 0);

        var minWindow = Math.Max(2, samples.Count / 10);
        var bestScore = double.NegativeInfinity;
        var bestIdx = -1;
        double bestBaseRate = 0, bestAnomRate = 0;

        for (var split = minWindow; split <= samples.Count - minWindow; split++)
        {
            var baseRate = prefixNg[split] / (double)split;
            var anomCount = samples.Count - split;
            var anomRate = (prefixNg[samples.Count] - prefixNg[split]) / (double)anomCount;
            var delta = anomRate - baseRate;
            if (delta <= 0) continue;

            // 结合绝对差值与样本量加权，避免末端极短窗口偶然波动误判。
            var weight = Math.Sqrt((double)split * anomCount / samples.Count);
            var score = delta * weight;
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = split;
                bestBaseRate = baseRate;
                bestAnomRate = anomRate;
            }
        }

        if (bestIdx < 0 || bestAnomRate - bestBaseRate < 0.03)
        {
            var overall = prefixNg[samples.Count] / (double)samples.Count;
            return new ChangePointResult(false, null, 0, overall, overall, 0);
        }

        return new ChangePointResult(
            Detected: true,
            AnomalyStartedAt: samples[bestIdx].Timestamp,
            SplitIndex: bestIdx,
            BaselineNgRate: bestBaseRate,
            AnomalyNgRate: bestAnomRate,
            NgRateDelta: bestAnomRate - bestBaseRate);
    }
}
