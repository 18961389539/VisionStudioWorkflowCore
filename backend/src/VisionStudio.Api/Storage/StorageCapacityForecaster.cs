namespace VisionStudio.Api;

/// <summary>
/// Tracks storage consumption samples over a rolling window and predicts time-to-warning / time-to-critical.
/// </summary>
public sealed class StorageCapacityForecaster
{
    private sealed record Sample(DateTimeOffset Timestamp, long AvailableFreeBytes, long TrackedUsedBytes);

    private readonly object _sync = new();
    private readonly List<Sample> _samples = new();
    private const int MaxSamples = 2880;

    public void RecordSample(DateTimeOffset timestamp, long availableFreeBytes, long trackedUsedBytes, TimeSpan window)
    {
        lock (_sync)
        {
            _samples.Add(new Sample(timestamp, availableFreeBytes, trackedUsedBytes));
            var cutoff = timestamp - window;
            while (_samples.Count > 2 && _samples[0].Timestamp < cutoff)
                _samples.RemoveAt(0);
            while (_samples.Count > MaxSamples)
                _samples.RemoveAt(0);
        }
    }

    public StorageCapacityForecast ComputeForecast(
        long availableFreeBytes,
        long warningFreeBytes,
        long criticalFreeBytes,
        int forecastWarningHours,
        DateTimeOffset now)
    {
        List<Sample> snapshot;
        lock (_sync)
        {
            snapshot = _samples.ToList();
        }

        if (snapshot.Count < 2)
            return new StorageCapacityForecast(0, null, null, null, false, snapshot.Count, now);

        var first = snapshot[0];
        var last = snapshot[^1];
        var elapsedHours = (last.Timestamp - first.Timestamp).TotalHours;
        if (elapsedHours <= 0.0001)
            return new StorageCapacityForecast(0, null, null, null, false, snapshot.Count, now);

        // Use positive consumption rate from free-space drop or tracked storage growth.
        var freeDropRate = (first.AvailableFreeBytes - last.AvailableFreeBytes) / elapsedHours;
        var usedGrowthRate = (last.TrackedUsedBytes - first.TrackedUsedBytes) / elapsedHours;
        var burnRate = Math.Max(0, Math.Max(freeDropRate, usedGrowthRate));

        if (burnRate <= 1.0)
            return new StorageCapacityForecast(Math.Round(burnRate, 2), null, null, null, false, snapshot.Count, now);

        var toWarning = availableFreeBytes <= warningFreeBytes
            ? 0.0
            : (availableFreeBytes - warningFreeBytes) / burnRate;
        var toCritical = availableFreeBytes <= criticalFreeBytes
            ? 0.0
            : (availableFreeBytes - criticalFreeBytes) / burnRate;
        var toFull = Math.Max(0.0, availableFreeBytes / burnRate);

        var earlyWarning = forecastWarningHours > 0 && toWarning <= forecastWarningHours;

        return new StorageCapacityForecast(
            Math.Round(burnRate, 2),
            Math.Round(toWarning, 2),
            Math.Round(toCritical, 2),
            Math.Round(toFull, 2),
            earlyWarning,
            snapshot.Count,
            now);
    }
}
