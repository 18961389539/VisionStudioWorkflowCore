using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api;

public sealed partial class StorageBackupService
{
    private async Task<StorageBackupManifest> ReadManifestAsync(ZipArchive zip, CancellationToken ct)
    {
        var entry = zip.GetEntry("manifest.json") ?? throw new ApiValidationException("Backup bundle has no manifest.");
        await using var stream = entry.Open();
        return await JsonSerializer.DeserializeAsync<StorageBackupManifest>(stream, _json, ct)
            ?? throw new ApiValidationException("Backup manifest is invalid.");
    }

    private string BackupPath(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 96 || id.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_')))
            throw new ApiValidationException("Backup id is invalid.");
        return ResolveBackupPath(id);
    }

    private static StorageBackupDescriptor ToDescriptor(StorageBackupManifest manifest, long archiveBytes)
        => new(manifest.BackupId, manifest.CreatedAt, manifest.SchemaVersion, archiveBytes, manifest.IncludesArtifacts, manifest.ArtifactCount, manifest.ArtifactBytes, manifest.IncludesSystemAssets);

    private static async Task ExtractEntryAsync(ZipArchiveEntry entry, string destination, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using var source = entry.Open();
        await using var target = File.Create(destination);
        await source.CopyToAsync(target, ct);
    }

    private static string SafeChildPath(string root, string relative)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) throw new ApiValidationException("Backup artifact path escapes the restore root.");
        return path;
    }

    private static async Task<string> Sha256FileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>
    /// Q08：快照的**逻辑内容**指纹——按名称遍历所有用户表、按 rowid 逐行累积哈希。
    /// 与文件字节无关：SQLite 备份输出的页布局/头字段/空闲页差异不影响结果，只有真实的数据
    /// 差异才会导致不一致（此前用文件哈希比较两个独立备份，属于必然误报的比较）。
    /// </summary>
    internal static async Task<string> ComputeSnapshotContentSha256Async(string snapshotPath, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = snapshotPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(ct);

        var tables = new List<string>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            await using var reader = await list.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) tables.Add(reader.GetString(0));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var table in tables)
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(table));
            hash.AppendData([0]);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" ORDER BY rowid;";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var value = reader.IsDBNull(i)
                        ? "<null>"
                        : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
                    hash.AppendData(System.Text.Encoding.UTF8.GetBytes(value ?? string.Empty));
                    hash.AppendData([0]);
                }
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static string ComputeDirectorySha256(string path) => ComputeDirectorySha256Except(path, []);

    /// <summary>
    /// R01：目录哈希（可排除指定相对路径，统一以 '/' 规范化）。恢复的安装一致性校验对
    /// production 段必须忽略安全账本——它们按"当前事实"复刻，不属于备份资产。
    /// </summary>
    internal static string ComputeDirectorySha256Except(string path, IReadOnlyList<string> excludedRelativePaths)
    {
        HashSet<string>? excluded = excludedRelativePaths.Count == 0
            ? null
            : new HashSet<string>(excludedRelativePaths.Select(x => x.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(path, file).Replace('\\', '/');
            if (excluded is not null && excluded.Contains(relative)) continue;
            var relativeBytes = System.Text.Encoding.UTF8.GetBytes(relative);
            hash.AppendData(BitConverter.GetBytes(relativeBytes.Length));
            hash.AppendData(relativeBytes);
            using var stream = File.OpenRead(file);
            hash.AppendData(BitConverter.GetBytes(stream.Length));
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task ValidateArtifactReferencesAsync(string databasePath, string artifactsRoot, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, artifact FROM (" +
            "SELECT 'preview' AS kind, preview_relative_path AS artifact FROM run_traces WHERE has_preview=1 AND preview_relative_path IS NOT NULL " +
            "UNION ALL SELECT 'replay', replay_relative_path FROM run_traces WHERE has_replay_input=1 AND replay_relative_path IS NOT NULL " +
            "UNION ALL SELECT 'frameset', replay_frameset_relative_path FROM run_traces WHERE has_replay_frameset=1 AND replay_frameset_relative_path IS NOT NULL);";
        await using var reader = await command.ExecuteReaderAsync(ct);
        var root = Path.GetFullPath(artifactsRoot);
        while (await reader.ReadAsync(ct))
        {
            var kind = reader.GetString(0);
            var relative = reader.GetString(1).Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative.Split('/').Any(part => part is ".." or "."))
                throw new ApiValidationException($"Backup contains unsafe artifact reference '{relative}'.");
            var candidate = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                throw new ApiValidationException($"Database artifact reference '{relative}' has no file in the restored asset set.");
            if (kind != "frameset") continue;
            try
            {
                await ReplayFrameSetManifest.ValidateStoredAsync(candidate, root, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ApiValidationException(
                    $"Database FrameSet evidence '{relative}' failed integrity verification in the restored asset set: {ex.Message}");
            }
        }
    }
}
