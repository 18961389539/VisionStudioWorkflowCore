using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisionStudio.Api;

public enum OptimizationAdoptionTransactionState
{
    Started,
    VersionCreated,
    Completed,
    Failed
}

public sealed record OptimizationAdoptionTransactionRecord(
    string IdempotencyKey,
    string SessionId,
    string CandidateId,
    string? JobId,
    OptimizationAdoptionTransactionState State,
    int? CreatedJobVersion,
    string? Actor,
    string? Note,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    string? Error = null);

/// <summary>
/// 持久化采纳事务账本（按 SessionId + CandidateId + JobId 幂等键索引）：
/// 在创建配方版本前登记 Started，创建版本后立即落盘 VersionCreated 与版本号，
/// 使进程崩溃或重试时可识别已创建的版本，绝不重复生成配方版本。
/// </summary>
public sealed class OptimizationAdoptionTransaction
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public OptimizationAdoptionTransaction(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        Directory.CreateDirectory(rootDirectory);
        _path = Path.Combine(rootDirectory, "optimization-adoptions.json");
    }

    public static string BuildIdempotencyKey(string sessionId, string candidateId, string? jobId)
        => $"{sessionId.Trim()}:{candidateId.Trim()}:{(string.IsNullOrWhiteSpace(jobId) ? "-" : jobId.Trim())}";

    public static string BuildVersionNotePrefix(string sessionId, string candidateId)
        => $"AI 自动调参 {sessionId.Trim()} · {candidateId.Trim()}";

    public async Task<OptimizationAdoptionTransactionRecord?> GetBySessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        await _gate.WaitAsync(ct);
        try
        {
            var records = await ReadUnsafeAsync(ct);
            return records
                .Where(x => string.Equals(x.SessionId, sessionId.Trim(), StringComparison.Ordinal))
                .OrderByDescending(x => x.UpdatedAt)
                .FirstOrDefault();
        }
        finally { _gate.Release(); }
    }

    public async Task<OptimizationAdoptionTransactionRecord?> GetByKeyAsync(string idempotencyKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey)) return null;
        await _gate.WaitAsync(ct);
        try
        {
            var records = await ReadUnsafeAsync(ct);
            return records.FirstOrDefault(x => string.Equals(x.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        }
        finally { _gate.Release(); }
    }

    public async Task<OptimizationAdoptionTransactionRecord> BeginOrGetAsync(
        string sessionId, string candidateId, string? jobId, string? actor, string? note, CancellationToken ct = default)
    {
        var key = BuildIdempotencyKey(sessionId, candidateId, jobId);
        var now = DateTimeOffset.UtcNow;
        await _gate.WaitAsync(ct);
        try
        {
            var records = await ReadUnsafeAsync(ct);
            var existing = records.FirstOrDefault(x => string.Equals(x.IdempotencyKey, key, StringComparison.Ordinal));
            if (existing is not null) return existing;

            var created = new OptimizationAdoptionTransactionRecord(
                IdempotencyKey: key,
                SessionId: sessionId.Trim(),
                CandidateId: candidateId.Trim(),
                JobId: string.IsNullOrWhiteSpace(jobId) ? null : jobId.Trim(),
                State: OptimizationAdoptionTransactionState.Started,
                CreatedJobVersion: null,
                Actor: actor,
                Note: note,
                StartedAt: now,
                UpdatedAt: now);
            records.Add(created);
            await WriteUnsafeAsync(records, ct);
            return created;
        }
        finally { _gate.Release(); }
    }

    public async Task<OptimizationAdoptionTransactionRecord> MarkVersionCreatedAsync(
        string idempotencyKey, int? createdJobVersion, CancellationToken ct = default)
        => await UpdateStateAsync(idempotencyKey, record => record with
        {
            State = OptimizationAdoptionTransactionState.VersionCreated,
            CreatedJobVersion = createdJobVersion ?? record.CreatedJobVersion,
            UpdatedAt = DateTimeOffset.UtcNow,
            Error = null
        }, ct);

    public async Task<OptimizationAdoptionTransactionRecord> MarkCompletedAsync(
        string idempotencyKey, int? createdJobVersion, CancellationToken ct = default)
        => await UpdateStateAsync(idempotencyKey, record => record with
        {
            State = OptimizationAdoptionTransactionState.Completed,
            CreatedJobVersion = createdJobVersion ?? record.CreatedJobVersion,
            UpdatedAt = DateTimeOffset.UtcNow,
            Error = null
        }, ct);

    public async Task<OptimizationAdoptionTransactionRecord> MarkFailedAsync(
        string idempotencyKey, string error, CancellationToken ct = default)
        => await UpdateStateAsync(idempotencyKey, record => record with
        {
            State = OptimizationAdoptionTransactionState.Failed,
            UpdatedAt = DateTimeOffset.UtcNow,
            Error = error
        }, ct);

    private async Task<OptimizationAdoptionTransactionRecord> UpdateStateAsync(
        string idempotencyKey,
        Func<OptimizationAdoptionTransactionRecord, OptimizationAdoptionTransactionRecord> update,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var records = await ReadUnsafeAsync(ct);
            var index = records.FindIndex(x => string.Equals(x.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (index < 0) throw new KeyNotFoundException($"Adoption transaction '{idempotencyKey}' was not found.");
            var updated = update(records[index]);
            records[index] = updated;
            await WriteUnsafeAsync(records, ct);
            return updated;
        }
        finally { _gate.Release(); }
    }

    private async Task<List<OptimizationAdoptionTransactionRecord>> ReadUnsafeAsync(CancellationToken ct)
    {
        if (!File.Exists(_path)) return [];
        await using var stream = File.OpenRead(_path);
        if (stream.Length == 0) return [];
        return await JsonSerializer.DeserializeAsync<List<OptimizationAdoptionTransactionRecord>>(stream, _json, ct) ?? [];
    }

    private async Task WriteUnsafeAsync(List<OptimizationAdoptionTransactionRecord> records, CancellationToken ct)
    {
        var tempPath = _path + ".tmp." + Guid.NewGuid().ToString("N");
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, records, _json, ct);
            await stream.FlushAsync(ct);
        }
        File.Move(tempPath, _path, overwrite: true);
    }
}
