using System.Text.Json;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Scripting;

namespace VisionStudio.Api.Security;

/// <summary>
/// Host-owned script approvals. The file lives under the data root (never inside a workflow document),
/// records approver/role/time and keeps revoked entries for audit instead of deleting them.
/// </summary>
public sealed class FileScriptApprovalStore : IScriptApprovalStore
{
    public const string PathConfigurationKey = "Security:ScriptApprovalsPath";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly string _path;

    public FileScriptApprovalStore(IWebHostEnvironment environment, IConfiguration configuration)
    {
        var configured = configuration[PathConfigurationKey];
        _path = !string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(configured)
            : Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "security", "script-approvals.json");
    }

    public string FilePath => _path;

    public async Task<ScriptApprovalRecord?> FindAsync(string sourceSha256, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeHash(sourceSha256);
        var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return entries.FirstOrDefault(entry => string.Equals(entry.SourceSha256, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<ScriptApprovalRecord>> ListAsync(CancellationToken cancellationToken = default)
        => (await ReadAsync(cancellationToken).ConfigureAwait(false))
            .OrderByDescending(entry => entry.ApprovedAt).ThenBy(entry => entry.SourceSha256, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public async Task<ScriptApprovalRecord> ApproveAsync(string sourceSha256, string approvedBy, string? role, string? note,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeHash(sourceSha256);
        if (string.IsNullOrWhiteSpace(approvedBy) || approvedBy.Length > 256)
            throw new InvalidOperationException("script approval approver must be 1..256 characters.");
        if (role is { Length: > 128 })
            throw new InvalidOperationException("script approval role must be at most 128 characters.");
        if (note is { Length: > 1024 })
            throw new InvalidOperationException("script approval note must be at most 1024 characters.");

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = (await ReadAsync(cancellationToken).ConfigureAwait(false)).ToList();
            entries.RemoveAll(entry => string.Equals(entry.SourceSha256, normalized, StringComparison.OrdinalIgnoreCase));
            var approval = new ScriptApprovalRecord(normalized, approvedBy.Trim(), string.IsNullOrWhiteSpace(role) ? null : role.Trim(),
                DateTimeOffset.UtcNow, Note: string.IsNullOrWhiteSpace(note) ? null : note.Trim());
            entries.Add(approval);
            await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
            return approval;
        }
        finally { Gate.Release(); }
    }

    public async Task<ScriptApprovalRecord?> RevokeAsync(string sourceSha256, string revokedBy, string? reason,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeHash(sourceSha256);
        if (string.IsNullOrWhiteSpace(revokedBy) || revokedBy.Length > 256)
            throw new InvalidOperationException("script approval revoker must be 1..256 characters.");
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = (await ReadAsync(cancellationToken).ConfigureAwait(false)).ToList();
            var index = entries.FindIndex(entry => string.Equals(entry.SourceSha256, normalized, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return null;
            var revoked = entries[index] with
            {
                Revoked = true,
                RevokedBy = revokedBy.Trim(),
                RevokedAt = DateTimeOffset.UtcNow,
                Note = string.IsNullOrWhiteSpace(reason) ? entries[index].Note : reason.Trim()
            };
            entries[index] = revoked;
            await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
            return revoked;
        }
        finally { Gate.Release(); }
    }

    private async Task<IReadOnlyList<ScriptApprovalRecord>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path)) return [];
        try
        {
            await using var stream = File.OpenRead(_path);
            var entries = await JsonSerializer.DeserializeAsync<List<ScriptApprovalRecord>>(stream, Json, cancellationToken)
                .ConfigureAwait(false) ?? [];
            return entries.Where(entry => !string.IsNullOrWhiteSpace(entry.SourceSha256)).ToArray();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"script approval store '{_path}' is corrupt; fix or restore the file before running scripts: {ex.Message}", ex);
        }
    }

    private async Task WriteAsync(IReadOnlyList<ScriptApprovalRecord> entries, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".script-approvals-{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
                Options = FileOptions.Asynchronous
            };
            await using (var stream = new FileStream(temporary, options))
                await JsonSerializer.SerializeAsync(stream, entries, Json, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { /* preserve the original failure */ }
        }
    }

    private static string NormalizeHash(string sourceSha256)
    {
        var normalized = (sourceSha256 ?? string.Empty).Trim();
        if (normalized.Length != 64 || normalized.Any(ch => !Uri.IsHexDigit(ch)))
            throw new InvalidOperationException("script approval sourceSha256 must be a 64-character SHA-256 hex string.");
        return normalized.ToUpperInvariant();
    }
}
