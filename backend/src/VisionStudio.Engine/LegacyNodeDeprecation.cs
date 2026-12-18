using System.Collections.Concurrent;

namespace VisionStudio.Engine;

public enum LegacyNodeStage
{
    Load,
    Compile
}

/// <summary>How often one retired node type was still seen, and where.</summary>
public sealed record LegacyNodeUsage(
    string LegacyType,
    string CanonicalType,
    long LoadCount,
    long CompileCount,
    DateTimeOffset? LastSeenUtc,
    IReadOnlyList<string> RecentDocuments);

/// <summary>
/// In-process counts of retired node types. Load counts a stored document being opened;
/// compile counts <see cref="NodeTypeMigration.Normalize"/> rewriting a document.
/// Counts stay in memory so an operator can confirm a type is idle before its alias executor is removed.
/// </summary>
public static class LegacyNodeDeprecation
{
    public const int RecentDocumentLimit = 8;

    private static readonly ConcurrentDictionary<string, Counter> Counters = new(StringComparer.OrdinalIgnoreCase);

    public static void Observe(WorkflowDefinition workflow, LegacyNodeStage stage)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var documentId = string.IsNullOrWhiteSpace(workflow.Id) ? null : workflow.Id;
        foreach (var node in workflow.Nodes)
        {
            if (!NodeTypeMigration.TryMigrate(node, out _)) continue;
            Record(node.Type, stage, documentId);
        }
    }

    public static void Record(string legacyType, LegacyNodeStage stage, string? documentId)
    {
        if (string.IsNullOrWhiteSpace(legacyType)) return;
        var canonical = NodeTypeMigration.CanonicalType(legacyType) ?? legacyType;
        var counter = Counters.GetOrAdd(legacyType, _ => new Counter(canonical));
        counter.Add(stage, documentId);
    }

    public static IReadOnlyList<LegacyNodeUsage> Snapshot() =>
        Counters
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Value.Read(pair.Key))
            .ToArray();

    /// <summary>Test hook. Production counts are process-wide and are not cleared on a schedule.</summary>
    public static void Reset() => Counters.Clear();

    private sealed class Counter(string canonical)
    {
        private long _load;
        private long _compile;
        private long _lastSeenTicks;
        private readonly object _gate = new();
        private readonly Queue<string> _documents = new();

        public void Add(LegacyNodeStage stage, string? documentId)
        {
            if (stage == LegacyNodeStage.Load) Interlocked.Increment(ref _load);
            else Interlocked.Increment(ref _compile);
            Interlocked.Exchange(ref _lastSeenTicks, DateTimeOffset.UtcNow.UtcTicks);
            if (string.IsNullOrWhiteSpace(documentId)) return;
            lock (_gate)
            {
                if (_documents.Contains(documentId)) return;
                _documents.Enqueue(documentId);
                while (_documents.Count > RecentDocumentLimit) _documents.Dequeue();
            }
        }

        public LegacyNodeUsage Read(string legacyType)
        {
            string[] documents;
            lock (_gate) documents = _documents.ToArray();
            var ticks = Interlocked.Read(ref _lastSeenTicks);
            return new LegacyNodeUsage(
                legacyType,
                canonical,
                Interlocked.Read(ref _load),
                Interlocked.Read(ref _compile),
                ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero),
                documents);
        }
    }
}
