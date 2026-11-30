using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api;

/// <summary>
/// Host-owned PLC result sequences (2026-11-29). Persisted under the data root so a restart does
/// not replay an old sequence, and keyed by a stable result id so a retried run reuses the same
/// sequence instead of advancing it. Entries expire after 30 days; an explicit upstream sequence
/// is recorded as-is.
/// </summary>
public sealed class FileDeviceResultSequenceStore : IDeviceResultSequenceStore
{
    public const string PathConfigurationKey = "Devices:ResultSequencesPath";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private const int MaxEntries = 100_000;

    private sealed record Entry(string Scope, string? IdempotencyKey, long Sequence, DateTimeOffset UpdatedAt);

    private readonly string _path;

    public FileDeviceResultSequenceStore(IWebHostEnvironment environment, IConfiguration configuration)
    {
        var configured = configuration[PathConfigurationKey];
        _path = !string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(configured)
            : Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "runtime", "device-result-sequences.json");
    }

    public string FilePath => _path;

    public async Task<DeviceResultSequenceAllocation> AllocateAsync(
        string scope, string? idempotencyKey, long? requestedSequence, CancellationToken cancellationToken = default)
    {
        var normalizedScope = (scope ?? string.Empty).Trim();
        if (normalizedScope.Length is 0 or > 512)
            throw new InvalidOperationException("device result sequence scope must be 1..512 characters.");
        var normalizedKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
        if (normalizedKey is { Length: > 256 })
            throw new InvalidOperationException("device result sequence idempotency key must be at most 256 characters.");
        if (requestedSequence is < 0)
            throw new InvalidOperationException("device result sequence must be non-negative.");

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var entries = (await ReadAsync(cancellationToken).ConfigureAwait(false)).ToList();
            entries.RemoveAll(entry => now - entry.UpdatedAt > Retention);
            if (entries.Count > MaxEntries)
            {
                var keep = entries.OrderByDescending(entry => entry.UpdatedAt).Take(MaxEntries).ToHashSet();
                entries = entries.Where(keep.Contains).ToList();
            }

            if (normalizedKey is not null)
            {
                var existing = entries.FirstOrDefault(entry =>
                    entry.Scope.Equals(normalizedScope, StringComparison.Ordinal)
                    && string.Equals(entry.IdempotencyKey, normalizedKey, StringComparison.Ordinal));
                if (existing is not null)
                {
                    if (requestedSequence is { } requested && requested != existing.Sequence)
                        throw new InvalidOperationException(
                            $"device result sequence idempotency conflict: result id '{normalizedKey}' on '{normalizedScope}' was already allocated sequence {existing.Sequence}, but this run requested {requested}. " +
                            "Reuse the original sequence or use a new result id; rewriting a result id would make PLC deduplication unsafe.");
                    return new DeviceResultSequenceAllocation(existing.Sequence, Reused: true);
                }
            }

            var next = entries.Where(entry => entry.Scope.Equals(normalizedScope, StringComparison.Ordinal))
                .Select(entry => entry.Sequence)
                .DefaultIfEmpty(0)
                .Max() + 1;
            var sequence = requestedSequence ?? next;
            entries.Add(new Entry(normalizedScope, normalizedKey, sequence, now));
            await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
            return new DeviceResultSequenceAllocation(sequence, Reused: false);
        }
        finally { Gate.Release(); }
    }

    private async Task<IReadOnlyList<Entry>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path)) return [];
        try
        {
            await using var stream = File.OpenRead(_path);
            var entries = await JsonSerializer.DeserializeAsync<List<Entry>>(stream, Json, cancellationToken)
                .ConfigureAwait(false) ?? [];
            return entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Scope)).ToArray();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"device result sequence store '{_path}' is corrupt; fix or restore the file before writing PLC results: {ex.Message}", ex);
        }
    }

    private async Task WriteAsync(IReadOnlyList<Entry> entries, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".device-result-sequences-{Guid.NewGuid():N}.tmp");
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
}
