using System.Collections.Concurrent;

namespace VisionStudio.Plugin.PpOcr;

/// <summary>
/// Process-wide cache of PP-OCR engines.
///
/// Why not per node: an engine owns two ONNX sessions (13 MB of weights) and a fixed intra-op
/// thread budget. With PerNode lifetime, a recipe that uses PP-OCR three times — or four stations
/// on one IPC — loads three or four identical copies and oversubscribes the CPU, which is exactly
/// the failure mode measured earlier (4 workers x 24 threads: 722 ms per frame instead of 155 ms).
///
/// Keyed by (model directory, threads) because those are the only inputs that affect session
/// construction. Detection thresholds and resize policy are per call, so two nodes with different
/// thresholds still share one session.
/// </summary>
internal static class PpOcrEnginePool
{
    private sealed record Entry(PpOcrEngine Engine, int References);

    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    public static Lease Acquire(string modelDirectory, int threads)
    {
        var key = string.Concat(modelDirectory, '\u001f', threads.ToString(System.Globalization.CultureInfo.InvariantCulture));
        lock (Gate)
        {
            if (Entries.TryGetValue(key, out var existing))
            {
                Entries[key] = existing with { References = existing.References + 1 };
                return new Lease(key, existing.Engine);
            }
            var engine = new PpOcrEngine(modelDirectory, threads);
            Entries[key] = new Entry(engine, 1);
            return new Lease(key, engine);
        }
    }

    private static void Release(string key)
    {
        PpOcrEngine? doomed = null;
        lock (Gate)
        {
            if (!Entries.TryGetValue(key, out var entry)) return;
            if (entry.References <= 1)
            {
                Entries.TryRemove(key, out _);
                doomed = entry.Engine;
            }
            else
            {
                Entries[key] = entry with { References = entry.References - 1 };
            }
        }
        // Dispose outside the lock: tearing down native sessions can take milliseconds and must not
        // block another node acquiring a different model.
        doomed?.Dispose();
    }

    /// <summary>Reference-counted handle. Disposing the last lease disposes the sessions.</summary>
    internal sealed class Lease : IDisposable
    {
        private readonly string _key;
        private int _disposed;

        internal Lease(string key, PpOcrEngine engine)
        {
            _key = key;
            Engine = engine;
        }

        public PpOcrEngine Engine { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Release(_key);
        }
    }
}
