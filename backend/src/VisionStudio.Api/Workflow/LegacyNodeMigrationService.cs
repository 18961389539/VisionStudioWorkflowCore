using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;

namespace VisionStudio.Api;

public sealed record LegacyNodeMigrationReport(
    bool Written,
    int WorkflowDocumentsScanned,
    int WorkflowDocumentsChanged,
    int NodesRewritten,
    IReadOnlyList<LegacyNodeReference> WorkflowReferences,
    IReadOnlyList<LegacyNodeReference> JobReferences,
    IReadOnlyList<LegacyNodeReference> ModuleReferences,
    IReadOnlyList<LegacyNodeUsage> Telemetry,
    IReadOnlyList<string> Errors,
    string Note);

/// <summary>
/// One-shot retirement pass for merged node aliases.
/// Saved workflow documents are rewritten in place. Job versions and workflow modules are reported
/// only: their content hashes are part of the publication record, so those copies are cleared by re-saving.
/// </summary>
public sealed class LegacyNodeMigrationService(WorkflowStore workflows, IVisionStudioDbFactory dbFactory)
{
    public const string ReportNote =
        "Saved workflow documents are rewritten when write=true. Job versions and workflow modules are listed only; " +
        "re-save them from the editor. Their content hashes stay on the published snapshot. " +
        "Compile already rewrites aliases in memory, and each remaining hit is counted on load and compile.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<LegacyNodeMigrationReport> ExecuteAsync(bool write, CancellationToken cancellationToken) =>
        ExecuteAsync(workflows, dbFactory, write, cancellationToken);

    public static async Task<LegacyNodeMigrationReport> ExecuteAsync(
        WorkflowStore workflows,
        IVisionStudioDbFactory dbFactory,
        bool write,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workflows);
        ArgumentNullException.ThrowIfNull(dbFactory);

        var errors = new List<string>();
        var workflowReferences = new List<LegacyNodeReference>();
        var scanned = 0;
        var changed = 0;
        var rewritten = 0;

        foreach (var document in await workflows.ReadAllAsync(cancellationToken))
        {
            if (document.Error is not null)
            {
                errors.Add(document.Error);
                continue;
            }
            if (document.Workflow is null) continue;
            scanned++;
            var found = LegacyNodeBatchMigrator.Find(document.Id, document.Workflow);
            if (found.Count == 0) continue;
            if (!write)
            {
                workflowReferences.AddRange(found);
                continue;
            }
            try
            {
                var migrated = LegacyNodeBatchMigrator.Apply(document.Workflow);
                await workflows.SaveAsync(document.Id, migrated, cancellationToken, document.Revision);
                changed++;
                rewritten += found.Count;
            }
            catch (Exception ex) when (ex is ApiConflictException or ArgumentException or IOException)
            {
                workflowReferences.AddRange(found);
                errors.Add($"{document.Id}: {ex.Message}");
            }
        }

        var jobReferences = new List<LegacyNodeReference>();
        var moduleReferences = new List<LegacyNodeReference>();
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var jobs = await db.JobVersions
                .Select(version => new { version.JobId, version.Version, version.WorkflowJson, version.BaseWorkflowJson })
                .ToListAsync(cancellationToken);
            foreach (var job in jobs)
            {
                Collect(job.WorkflowJson, $"job:{job.JobId}:v{job.Version}", jobReferences, errors);
                if (!string.IsNullOrWhiteSpace(job.BaseWorkflowJson))
                    Collect(job.BaseWorkflowJson, $"job:{job.JobId}:v{job.Version}:base", jobReferences, errors);
            }

            var modules = await db.WorkflowModuleVersions
                .Select(version => new { version.ModuleId, version.Version, version.WorkflowJson })
                .ToListAsync(cancellationToken);
            foreach (var module in modules)
                Collect(module.WorkflowJson, $"module:{module.ModuleId}:v{module.Version}", moduleReferences, errors);
        }

        return new LegacyNodeMigrationReport(
            write,
            scanned,
            changed,
            rewritten,
            workflowReferences,
            jobReferences,
            moduleReferences,
            LegacyNodeDeprecation.Snapshot(),
            errors,
            ReportNote);
    }

    private static void Collect(string? json, string documentId, List<LegacyNodeReference> references, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        WorkflowDefinition? workflow;
        try
        {
            workflow = JsonSerializer.Deserialize<WorkflowDefinition>(json, Json);
        }
        catch (JsonException ex)
        {
            errors.Add($"{documentId}: {ex.Message}");
            return;
        }
        if (workflow is null) return;
        references.AddRange(LegacyNodeBatchMigrator.Find(documentId, workflow));
    }
}
