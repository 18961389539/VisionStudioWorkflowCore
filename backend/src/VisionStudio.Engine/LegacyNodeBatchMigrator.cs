using System.Text.Json;

namespace VisionStudio.Engine;

public sealed record LegacyNodeReference(string DocumentId, string NodeId, string LegacyType, string CanonicalType);

public sealed record LegacyNodeDirectoryMigration(
    int DocumentsScanned,
    int DocumentsChanged,
    int NodesRewritten,
    int Skipped,
    bool Written,
    IReadOnlyList<LegacyNodeReference> References,
    IReadOnlyList<string> Errors);

/// <summary>
/// Rewrites retired node types onto their canonical nodes.
/// Directory migration is the offline one-shot; the host endpoint uses <see cref="Find"/> and <see cref="Apply"/>
/// on stored workflows. Applying a document does not increment deprecation counters.
/// </summary>
public static class LegacyNodeBatchMigrator
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static IReadOnlyList<LegacyNodeReference> Find(string documentId, WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var found = new List<LegacyNodeReference>();
        foreach (var node in workflow.Nodes)
        {
            if (!NodeTypeMigration.TryMigrate(node, out var migrated)) continue;
            found.Add(new LegacyNodeReference(documentId, node.Id, node.Type, migrated.Type));
        }
        return found;
    }

    public static WorkflowDefinition Apply(WorkflowDefinition workflow) =>
        NodeTypeMigration.Normalize(workflow, recordTelemetry: false);

    /// <summary>
    /// Rewrites workflow JSON files in <paramref name="directory"/> (top level only).
    /// Files that are not workflow documents are skipped. When <paramref name="write"/> is false, nothing is saved.
    /// </summary>
    public static LegacyNodeDirectoryMigration MigrateDirectory(string directory, bool write)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Workflow directory '{directory}' does not exist.");

        var references = new List<LegacyNodeReference>();
        var errors = new List<string>();
        var scanned = 0;
        var changed = 0;
        var rewritten = 0;
        var skipped = 0;

        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(".revision.json", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.'))
            {
                skipped++;
                continue;
            }

            WorkflowDefinition? workflow;
            try
            {
                workflow = JsonSerializer.Deserialize<WorkflowDefinition>(File.ReadAllText(path), Json);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                skipped++;
                errors.Add($"{name}: {ex.Message}");
                continue;
            }

            if (workflow?.Nodes is null)
            {
                skipped++;
                continue;
            }

            scanned++;
            var documentId = string.IsNullOrWhiteSpace(workflow.Id) ? Path.GetFileNameWithoutExtension(path) : workflow.Id;
            var found = Find(documentId, workflow);
            if (found.Count == 0) continue;
            references.AddRange(found);
            if (!write) continue;

            var tempPath = Path.Combine(directory, $".{name}.{Guid.NewGuid():N}.tmp");
            try
            {
                var migrated = Apply(workflow);
                File.WriteAllText(tempPath, JsonSerializer.Serialize(migrated, Json));
                File.Move(tempPath, path, overwrite: true);
                changed++;
                rewritten += found.Count;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{name}: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 临时文件清不掉不挡住其余文档 */ }
            }
        }

        return new LegacyNodeDirectoryMigration(scanned, changed, rewritten, skipped, write, references, errors);
    }
}
