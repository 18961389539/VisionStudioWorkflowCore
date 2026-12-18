using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VisionStudio.OfflineTool;

public static class ConfigDataBackup
{
    private static readonly (string Name, string RelativeUnderDataRoot)[] ConfigDataFolders =
    [
        ("site-config", "site-config"),
        ("devices", "devices"),
        ("provenance", "provenance"),
        ("production", "production"),
        ("plugin-trust", "plugin-trust")
    ];

    private static readonly (string Name, string RelativeUnderDataRoot)[] DataFolders =
    [
        ("workflows", "workflows"),
        ("plugin-packages", "plugin-packages"),
        ("plugins", "plugins")
    ];

    public static OfflineBackupManifest CreateBackup(
        string dataRoot,
        string backupDir,
        string? installDir = null,
        bool includeMedia = false,
        bool includeArtifacts = false)
    {
        var fullDataRoot = Path.GetFullPath(dataRoot);
        var fullBackupDir = Path.GetFullPath(backupDir);
        var fullInstallDir = string.IsNullOrWhiteSpace(installDir) ? null : Path.GetFullPath(installDir);

        if (Directory.Exists(fullBackupDir) && Directory.EnumerateFileSystemEntries(fullBackupDir).Any())
            throw new InvalidOperationException($"Backup directory '{fullBackupDir}' already exists and is not empty.");

        var staging = fullBackupDir + ".staging-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(staging);

        try
        {
            var files = new List<BackupFileEntry>();
            var configRoot = Path.Combine(staging, "config");
            var dataOutRoot = Path.Combine(staging, "data");
            Directory.CreateDirectory(configRoot);
            Directory.CreateDirectory(dataOutRoot);

            // Track 1: Independent Configuration Backup
            foreach (var (name, rel) in ConfigDataFolders)
            {
                var src = Path.Combine(fullDataRoot, rel);
                if (Directory.Exists(src))
                    CopyTrackedDirectory(src, Path.Combine(configRoot, name), "config", $"config/{name}", files);
            }

            if (fullInstallDir is not null && Directory.Exists(fullInstallDir))
            {
                var hostCfgDir = Path.Combine(configRoot, "host-appsettings");
                Directory.CreateDirectory(hostCfgDir);
                foreach (var cfgFile in Directory.EnumerateFiles(fullInstallDir, "appsettings*.json", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(cfgFile);
                    var dst = Path.Combine(hostCfgDir, name);
                    File.Copy(cfgFile, dst, overwrite: true);
                    files.Add(new BackupFileEntry("config", $"config/host-appsettings/{name}", new FileInfo(dst).Length, IntegrityAndSigning.ComputeFileSha256(dst)));
                }
            }

            // Track 2: Independent Data Backup (SQLite Online Backup API + workflows + plugins + optional media/artifacts)
            var liveDb = Path.Combine(fullDataRoot, "visionstudio.db");
            var hasDb = false;
            var schemaVersion = 0;
            string? integrity = null;
            if (File.Exists(liveDb))
            {
                var dbOutDir = Path.Combine(dataOutRoot, "database");
                Directory.CreateDirectory(dbOutDir);
                var dbCopy = Path.Combine(dbOutDir, "visionstudio.db");
                CreateSqliteOnlineSnapshot(liveDb, dbCopy);
                (schemaVersion, integrity) = ValidateSqliteSnapshot(dbCopy);
                if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"SQLite backup integrity check failed: {integrity}");
                hasDb = true;
                files.Add(new BackupFileEntry("data", "data/database/visionstudio.db", new FileInfo(dbCopy).Length, IntegrityAndSigning.ComputeFileSha256(dbCopy)));
            }

            foreach (var (name, rel) in DataFolders)
            {
                var src = Path.Combine(fullDataRoot, rel);
                if (Directory.Exists(src))
                    CopyTrackedDirectory(src, Path.Combine(dataOutRoot, name), "data", $"data/{name}", files);
            }

            if (includeMedia)
            {
                var mediaSrc = Path.Combine(fullDataRoot, "media");
                if (Directory.Exists(mediaSrc))
                    CopyTrackedDirectory(mediaSrc, Path.Combine(dataOutRoot, "media"), "data", "data/media", files);
            }

            if (includeArtifacts)
            {
                var artifactsSrc = Path.Combine(fullDataRoot, "artifacts");
                if (Directory.Exists(artifactsSrc))
                    CopyTrackedDirectory(artifactsSrc, Path.Combine(dataOutRoot, "artifacts"), "data", "data/artifacts", files);
            }

            var sourceVersion = ReadSourceVersion(fullInstallDir);
            var configFiles = files.Where(f => f.Track == "config").ToArray();
            var dataFiles = files.Where(f => f.Track == "data").ToArray();

            var manifest = new OfflineBackupManifest(
                FormatVersion: 1,
                BackupId: $"bkp-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid().ToString("N")[..8]}",
                CreatedAt: DateTimeOffset.UtcNow,
                SourceVersion: sourceVersion,
                DataRoot: fullDataRoot,
                InstallDir: fullInstallDir,
                HasDatabase: hasDb,
                DatabaseSchemaVersion: schemaVersion,
                DatabaseIntegrity: integrity,
                IncludesMedia: includeMedia,
                IncludesArtifacts: includeArtifacts,
                ConfigFileCount: configFiles.Length,
                ConfigTotalBytes: configFiles.Sum(f => f.Bytes),
                DataFileCount: dataFiles.Length,
                DataTotalBytes: dataFiles.Sum(f => f.Bytes),
                Files: files.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToArray());

            File.WriteAllText(
                Path.Combine(staging, "backup-manifest.json"),
                JsonSerializer.Serialize(manifest, OfflineJson.Options),
                new UTF8Encoding(false));

            Directory.CreateDirectory(Path.GetDirectoryName(fullBackupDir)!);
            if (Directory.Exists(fullBackupDir)) Directory.Delete(fullBackupDir, recursive: false);
            Directory.Move(staging, fullBackupDir);
            return manifest;
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { /* best-effort */ }
            throw;
        }
    }

    public static OfflineBackupManifest VerifyBackup(string backupDir)
    {
        var fullBackupDir = Path.GetFullPath(backupDir);
        var manifestPath = Path.Combine(fullBackupDir, "backup-manifest.json");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"backup-manifest.json not found in '{fullBackupDir}'.");

        var manifest = JsonSerializer.Deserialize<OfflineBackupManifest>(File.ReadAllBytes(manifestPath), OfflineJson.Options)
            ?? throw new InvalidDataException("Could not parse backup-manifest.json.");

        foreach (var entry in manifest.Files)
        {
            var path = IntegrityAndSigning.SafeChildPath(fullBackupDir, entry.RelativePath);
            if (!File.Exists(path))
                throw new FileNotFoundException($"Backup file missing: {entry.RelativePath}");
            var actualHash = IntegrityAndSigning.ComputeFileSha256(path);
            if (!string.Equals(actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Backup SHA-256 mismatch for '{entry.RelativePath}'.");
        }

        if (manifest.HasDatabase)
        {
            var dbPath = Path.Combine(fullBackupDir, "data", "database", "visionstudio.db");
            var (_, integrity) = ValidateSqliteSnapshot(dbPath);
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Backup database integrity check failed: {integrity}");
        }

        return manifest;
    }

    public static OfflineBackupManifest RestoreBackup(
        string backupDir,
        string dataRoot,
        string? installDir = null,
        bool restoreConfig = true,
        bool restoreData = true,
        bool force = false)
    {
        var fullBackupDir = Path.GetFullPath(backupDir);
        var fullDataRoot = Path.GetFullPath(dataRoot);
        var fullInstallDir = string.IsNullOrWhiteSpace(installDir) ? null : Path.GetFullPath(installDir);

        var manifest = VerifyBackup(fullBackupDir);
        Directory.CreateDirectory(fullDataRoot);

        var liveDb = Path.Combine(fullDataRoot, "visionstudio.db");
        if (restoreData && manifest.HasDatabase && !force)
        {
            foreach (var sidecar in new[] { liveDb + "-wal", liveDb + "-journal" })
            {
                if (File.Exists(sidecar) && new FileInfo(sidecar).Length > 0)
                    throw new InvalidOperationException($"Live database has non-empty sidecar '{sidecar}'. Stop the host and pass --force.");
            }
        }

        var safetyDir = Path.Combine(fullDataRoot, ".offline-restore-safety", DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssZ") + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(safetyDir);

        if (restoreData)
        {
            if (manifest.HasDatabase)
            {
                var backupDb = Path.Combine(fullBackupDir, "data", "database", "visionstudio.db");
                if (File.Exists(liveDb))
                    File.Copy(liveDb, Path.Combine(safetyDir, "visionstudio.db.pre-restore"), overwrite: true);

                var stagedDb = liveDb + ".restoring-" + Guid.NewGuid().ToString("N")[..8];
                File.Copy(backupDb, stagedDb, overwrite: true);
                foreach (var sidecar in new[] { liveDb + "-wal", liveDb + "-shm", liveDb + "-journal" })
                {
                    if (File.Exists(sidecar)) File.Delete(sidecar);
                }
                File.Move(stagedDb, liveDb, overwrite: true);
            }

            foreach (var (name, rel) in DataFolders)
                RestoreDirectoryIfPresent(Path.Combine(fullBackupDir, "data", name), Path.Combine(fullDataRoot, rel), Path.Combine(safetyDir, "data-" + name));

            if (manifest.IncludesMedia)
                RestoreDirectoryIfPresent(Path.Combine(fullBackupDir, "data", "media"), Path.Combine(fullDataRoot, "media"), Path.Combine(safetyDir, "data-media"));
            if (manifest.IncludesArtifacts)
                RestoreDirectoryIfPresent(Path.Combine(fullBackupDir, "data", "artifacts"), Path.Combine(fullDataRoot, "artifacts"), Path.Combine(safetyDir, "data-artifacts"));
        }

        if (restoreConfig)
        {
            foreach (var (name, rel) in ConfigDataFolders)
                RestoreDirectoryIfPresent(Path.Combine(fullBackupDir, "config", name), Path.Combine(fullDataRoot, rel), Path.Combine(safetyDir, "config-" + name));

            if (fullInstallDir is not null && Directory.Exists(fullInstallDir))
            {
                var hostCfg = Path.Combine(fullBackupDir, "config", "host-appsettings");
                if (Directory.Exists(hostCfg))
                {
                    foreach (var file in Directory.EnumerateFiles(hostCfg, "appsettings*.json", SearchOption.TopDirectoryOnly))
                        File.Copy(file, Path.Combine(fullInstallDir, Path.GetFileName(file)), overwrite: true);
                }
            }
        }

        return manifest;
    }

    internal static void CreateSqliteOnlineSnapshot(string sourceDbPath, string destinationDbPath)
    {
        var srcConnStr = new SqliteConnectionStringBuilder { DataSource = sourceDbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        var dstConnStr = new SqliteConnectionStringBuilder { DataSource = destinationDbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using var src = new SqliteConnection(srcConnStr);
        using var dst = new SqliteConnection(dstConnStr);
        src.Open();
        dst.Open();
        src.BackupDatabase(dst);
    }

    internal static (int SchemaVersion, string Integrity) ValidateSqliteSnapshot(string dbPath)
    {
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var conn = new SqliteConnection(connStr);
        conn.Open();

        string integrity;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA integrity_check;";
            integrity = Convert.ToString(cmd.ExecuteScalar()) ?? "unknown";
        }

        var schemaVersion = 0;
        using (var existsCmd = conn.CreateCommand())
        {
            existsCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='schema_info';";
            if (Convert.ToInt64(existsCmd.ExecuteScalar()) > 0)
            {
                using var verCmd = conn.CreateCommand();
                verCmd.CommandText = "SELECT version FROM schema_info WHERE id=1;";
                var result = verCmd.ExecuteScalar();
                if (result is not null && result is not DBNull)
                    schemaVersion = Convert.ToInt32(result);
            }
        }

        return (schemaVersion, integrity);
    }

    private static void CopyTrackedDirectory(string srcRoot, string dstRoot, string track, string zipPrefix, List<BackupFileEntry> files)
    {
        Directory.CreateDirectory(dstRoot);
        foreach (var file in Directory.EnumerateFiles(srcRoot, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(srcRoot, file).Replace('\\', '/');
            var parts = rel.Split('/');
            if (parts.Any(p => p.StartsWith('.')) || rel.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                continue;
            var dst = Path.Combine(dstRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: true);
            files.Add(new BackupFileEntry(track, $"{zipPrefix}/{rel}", new FileInfo(dst).Length, IntegrityAndSigning.ComputeFileSha256(dst)));
        }
    }

    private static void RestoreDirectoryIfPresent(string backupSubDir, string liveSubDir, string safetyCopyDir)
    {
        if (!Directory.Exists(backupSubDir)) return;
        if (Directory.Exists(liveSubDir))
        {
            if (Directory.Exists(safetyCopyDir)) Directory.Delete(safetyCopyDir, recursive: true);
            Directory.Move(liveSubDir, safetyCopyDir);
        }
        Directory.CreateDirectory(liveSubDir);
        foreach (var file in Directory.EnumerateFiles(backupSubDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(backupSubDir, file);
            var dst = Path.Combine(liveSubDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: true);
        }
    }

    private static string? ReadSourceVersion(string? installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir)) return null;
        var buildInfo = Path.Combine(installDir, "build-info.json");
        if (!File.Exists(buildInfo)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(buildInfo));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
