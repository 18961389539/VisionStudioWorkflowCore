using System.Text.Json;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api.Security;

/// <summary>
/// Host-owned notification credentials (2026-11-29). The file lives under the data root and is the
/// only place where webhook URLs/tokens and SMTP passwords are stored. Recipe exports never contain
/// them, and the management API only returns non-secret metadata.
/// </summary>
public sealed class FileNotificationCredentialStore : INotificationCredentialStore
{
    public const string PathConfigurationKey = "Security:NotificationCredentialsPath";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly string _path;

    public FileNotificationCredentialStore(IWebHostEnvironment environment, IConfiguration configuration)
    {
        var configured = configuration[PathConfigurationKey];
        _path = !string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(configured)
            : Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "security", "notification-credentials.json");
    }

    public string FilePath => _path;

    public async Task<NotificationCredential?> FindAsync(string name, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeName(name);
        var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return entries.FirstOrDefault(entry => string.Equals(entry.Name, normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns full records for host-side auditing. Never expose this shape through an HTTP API.</summary>
    public async Task<IReadOnlyList<NotificationCredential>> ListAsync(CancellationToken cancellationToken = default)
        => (await ReadAsync(cancellationToken).ConfigureAwait(false))
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public async Task<NotificationCredential> UpsertAsync(string name, string kind, string? url, string? user, string? secret,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeName(name);
        var normalizedKind = (kind ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedKind is not ("webhook" or "wecom" or "smtp"))
            throw new InvalidOperationException("notification credential kind must be webhook, wecom or smtp.");

        var urlValue = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        var userValue = string.IsNullOrWhiteSpace(user) ? null : user.Trim();
        var secretValue = string.IsNullOrEmpty(secret) ? null : secret;
        if (urlValue is { Length: > 2048 })
            throw new InvalidOperationException("notification credential url must be at most 2048 characters.");
        if (userValue is { Length: > 256 })
            throw new InvalidOperationException("notification credential user must be at most 256 characters.");
        if (secretValue is { Length: > 4096 })
            throw new InvalidOperationException("notification credential secret must be at most 4096 characters.");

        if (normalizedKind is "webhook" or "wecom")
        {
            if (urlValue is null || !Uri.TryCreate(urlValue, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidOperationException("webhook/wecom notification credentials require an absolute http or https url.");
        }
        else if (secretValue is null)
        {
            throw new InvalidOperationException("smtp notification credentials require a secret (the password).");
        }

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = (await ReadAsync(cancellationToken).ConfigureAwait(false)).ToList();
            entries.RemoveAll(entry => string.Equals(entry.Name, normalized, StringComparison.OrdinalIgnoreCase));
            var credential = new NotificationCredential(normalized, normalizedKind, urlValue, userValue, secretValue, DateTimeOffset.UtcNow);
            entries.Add(credential);
            await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
            return credential;
        }
        finally { Gate.Release(); }
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeName(name);
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = (await ReadAsync(cancellationToken).ConfigureAwait(false)).ToList();
            var removed = entries.RemoveAll(entry => string.Equals(entry.Name, normalized, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;
            await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { Gate.Release(); }
    }

    private async Task<IReadOnlyList<NotificationCredential>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path)) return [];
        try
        {
            await using var stream = File.OpenRead(_path);
            var entries = await JsonSerializer.DeserializeAsync<List<NotificationCredential>>(stream, Json, cancellationToken)
                .ConfigureAwait(false) ?? [];
            return entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Name)).ToArray();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"notification credential store '{_path}' is corrupt; fix or restore the file before sending notifications: {ex.Message}", ex);
        }
    }

    private async Task WriteAsync(IReadOnlyList<NotificationCredential> entries, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".notification-credentials-{Guid.NewGuid():N}.tmp");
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

    private static string NormalizeName(string name)
    {
        var normalized = (name ?? string.Empty).Trim();
        if (normalized.Length is 0 or > 96 || normalized.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')))
            throw new InvalidOperationException("notification credential name must use 1..96 letters, digits, '-', '_' or '.'.");
        return normalized;
    }
}
