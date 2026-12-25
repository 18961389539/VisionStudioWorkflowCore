using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api;

public sealed record BackupRestoreDrillReport(
    string BackupId,
    bool Passed,
    DateTimeOffset ExecutedAt,
    long DurationMs,
    int SourceSchemaVersion,
    int VerifiedSchemaVersion,
    string SqliteIntegrityResult,
    int ArtifactsVerified,
    int FrameSetsVerified,
    int SampleTracesRead,
    IReadOnlyList<string> Errors);

public sealed partial class StorageBackupService
{
    /// <summary>
    /// Executes an isolated-environment restore drill for a backup bundle without touching live data.
    /// </summary>
    public async Task<BackupRestoreDrillReport> RunRestoreDrillAsync(string backupId, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var executedAt = DateTimeOffset.UtcNow;
        var errors = new List<string>();
        var sourceSchemaVersion = 0;
        var verifiedSchemaVersion = 0;
        var integrityResult = "not-checked";
        var artifactsVerified = 0;
        var frameSetsVerified = 0;
        var sampleTracesRead = 0;

        var archivePath = BackupPath(backupId);
        if (!File.Exists(archivePath))
            throw new ApiNotFoundException($"Backup '{backupId}' does not exist.");

        var sandbox = Path.Combine(_tempRoot, $"drill-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(sandbox);
            var incomingDb = Path.Combine(sandbox, "drill.db");
            var stagedArtifacts = Path.Combine(sandbox, "artifacts");
            var stagedSystem = Path.Combine(sandbox, "system");
            var extractedHashes = new Dictionary<string, string>(StringComparer.Ordinal);

            StorageBackupManifest manifest;
            await using (var input = File.OpenRead(archivePath))
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: false))
            {
                manifest = await ReadManifestAsync(zip, ct);
                if (manifest.FormatVersion != BackupFormatVersion)
                    errors.Add($"Unsupported backup format v{manifest.FormatVersion}.");

                var dbEntry = zip.GetEntry("database/visionstudio.db");
                if (dbEntry is null)
                {
                    errors.Add("Backup bundle has no database snapshot.");
                }
                else
                {
                    await ExtractEntryAsync(dbEntry, incomingDb, ct);
                    var actualHash = await Sha256FileAsync(incomingDb, ct);
                    if (!string.Equals(actualHash, manifest.DatabaseSha256, StringComparison.OrdinalIgnoreCase))
                        errors.Add("Backup database SHA-256 does not match manifest.");
                }

                if (manifest.IncludesArtifacts)
                {
                    Directory.CreateDirectory(stagedArtifacts);
                    foreach (var entry in zip.Entries.Where(x => x.FullName.StartsWith("artifacts/", StringComparison.Ordinal) && !string.IsNullOrEmpty(x.Name)))
                    {
                        var relative = entry.FullName["artifacts/".Length..].Replace('/', Path.DirectorySeparatorChar);
                        var destination = SafeChildPath(stagedArtifacts, relative);
                        await ExtractEntryAsync(entry, destination, ct);
                        extractedHashes[$"artifacts/{relative.Replace('\\', '/')}"] = ComputeFileSha256(destination);
                        artifactsVerified++;
                    }
                }

                if (manifest.IncludesSystemAssets)
                {
                    Directory.CreateDirectory(stagedSystem);
                    foreach (var entry in zip.Entries.Where(x => x.FullName.StartsWith("system/", StringComparison.Ordinal) && !string.IsNullOrEmpty(x.Name)))
                    {
                        var relative = entry.FullName["system/".Length..].Replace('/', Path.DirectorySeparatorChar);
                        var destination = SafeChildPath(stagedSystem, relative);
                        await ExtractEntryAsync(entry, destination, ct);
                        extractedHashes[$"system/{relative.Replace('\\', '/')}"] = ComputeFileSha256(destination);
                    }
                }
            }

            if (manifest.AssetSha256 is not null)
            {
                foreach (var pair in manifest.AssetSha256)
                {
                    if (!extractedHashes.TryGetValue(pair.Key, out var actual) ||
                        !string.Equals(actual, pair.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add($"Asset hash mismatch for '{pair.Key}'.");
                    }
                }
            }

            if (File.Exists(incomingDb))
            {
                var validation = await SqliteMetadataDatabase.ValidateSnapshotAsync(incomingDb, ct);
                sourceSchemaVersion = validation.SchemaVersion;
                integrityResult = validation.Result;
                if (!validation.Ok)
                    errors.Add($"SQLite integrity check failed: {validation.Result}");
                if (validation.SchemaVersion > _database.CurrentSchemaVersion)
                    errors.Add($"Backup schema v{validation.SchemaVersion} is newer than host v{_database.CurrentSchemaVersion}.");

                if (errors.Count == 0)
                {
                    var prepared = await _database.PrepareSnapshotForRestoreAsync(incomingDb, ct);
                    verifiedSchemaVersion = prepared.SchemaVersion;
                    if (!prepared.Ok || prepared.SchemaVersion != _database.CurrentSchemaVersion)
                        errors.Add($"Prepared drill DB failed validation: {prepared.Result}");

                    // Sample read verification from the isolated sandbox DB
                    var connStr = new SqliteConnectionStringBuilder { DataSource = incomingDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
                    await using var conn = new SqliteConnection(connStr);
                    await conn.OpenAsync(ct);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT run_id, has_replay_frameset, replay_frameset_relative_path FROM run_traces ORDER BY started_at DESC LIMIT 10;";
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        sampleTracesRead++;
                        var hasFs = !reader.IsDBNull(1) && reader.GetInt32(1) != 0;
                        var relFs = reader.IsDBNull(2) ? null : reader.GetString(2);
                        if (hasFs && !string.IsNullOrWhiteSpace(relFs) && manifest.IncludesArtifacts)
                        {
                            var fsPath = Path.Combine(stagedArtifacts, relFs.Replace('/', Path.DirectorySeparatorChar));
                            await ReplayFrameSetManifest.ValidateStoredAsync(fsPath, stagedArtifacts, ct);
                            frameSetsVerified++;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add(ex.Message);
        }
        finally
        {
            sw.Stop();
            try { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true); } catch { /* ignore drill sandbox cleanup */ }
        }

        return new BackupRestoreDrillReport(
            backupId,
            errors.Count == 0,
            executedAt,
            sw.ElapsedMilliseconds,
            sourceSchemaVersion,
            verifiedSchemaVersion,
            integrityResult,
            artifactsVerified,
            frameSetsVerified,
            sampleTracesRead,
            errors);
    }
}
