using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisionStudio.Optimization;

public interface IOptimizationHistoryStore
{
    Task SaveAsync(OptimizationSession session, CancellationToken ct = default);
    Task<OptimizationSession?> GetAsync(string sessionId, CancellationToken ct = default);
    Task<IReadOnlyList<OptimizationSession>> ListAsync(int take = 50, CancellationToken ct = default);
    Task<OptimizationSession> UpdateAsync(string sessionId, Func<OptimizationSession, OptimizationSession> update, CancellationToken ct = default);
}

/// <summary>
/// 优化会话历史存储：单 JSON 文件 + 信号量串行 + 临时文件原子替换，
/// 保留自然语言需求、候选、报告与采用/拒绝决定，支持重启后回查与审计。
/// </summary>
public sealed class OptimizationHistoryStore : IOptimizationHistoryStore
{
    private readonly string _path;
    private readonly int _maxSessions;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public OptimizationHistoryStore(string rootDirectory, int maxSessions = 200)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        Directory.CreateDirectory(rootDirectory);
        _path = Path.Combine(rootDirectory, "optimization-sessions.json");
        _maxSessions = Math.Clamp(maxSessions, 1, 2000);
    }

    public string FilePath => _path;

    public async Task SaveAsync(OptimizationSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await _gate.WaitAsync(ct);
        try
        {
            var sessions = await ReadUnsafeAsync(ct);
            sessions.RemoveAll(item => string.Equals(item.SessionId, session.SessionId, StringComparison.Ordinal));
            sessions.Add(session);
            if (sessions.Count > _maxSessions)
                sessions = sessions.OrderBy(item => item.CreatedAt).TakeLast(_maxSessions).ToList();
            await WriteUnsafeAsync(sessions, ct);
        }
        finally { _gate.Release(); }
    }

    public async Task<OptimizationSession?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        await _gate.WaitAsync(ct);
        try
        {
            var sessions = await ReadUnsafeAsync(ct);
            return sessions.FirstOrDefault(item => string.Equals(item.SessionId, sessionId, StringComparison.Ordinal));
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<OptimizationSession>> ListAsync(int take = 50, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var sessions = await ReadUnsafeAsync(ct);
            return sessions
                .OrderByDescending(item => item.CreatedAt)
                .Take(Math.Clamp(take, 1, _maxSessions))
                .ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task<OptimizationSession> UpdateAsync(
        string sessionId, Func<OptimizationSession, OptimizationSession> update, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await _gate.WaitAsync(ct);
        try
        {
            var sessions = await ReadUnsafeAsync(ct);
            var index = sessions.FindIndex(item => string.Equals(item.SessionId, sessionId, StringComparison.Ordinal));
            if (index < 0) throw new KeyNotFoundException($"Optimization session '{sessionId}' was not found.");
            var updated = update(sessions[index]);
            sessions[index] = updated;
            await WriteUnsafeAsync(sessions, ct);
            return updated;
        }
        finally { _gate.Release(); }
    }

    private async Task<List<OptimizationSession>> ReadUnsafeAsync(CancellationToken ct)
    {
        if (!File.Exists(_path)) return [];
        await using var stream = File.OpenRead(_path);
        if (stream.Length == 0) return [];
        try
        {
            return await JsonSerializer.DeserializeAsync<List<OptimizationSession>>(stream, _json, ct) ?? [];
        }
        catch (JsonException)
        {
            // 损坏文件保留为 .corrupt 备份，不静默覆盖历史证据。
            var backup = _path + $".corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            try { File.Copy(_path, backup, overwrite: true); } catch { /* 备份失败不阻断后续写入 */ }
            return [];
        }
    }

    private async Task WriteUnsafeAsync(List<OptimizationSession> sessions, CancellationToken ct)
    {
        var temp = _path + ".tmp";
        await using (var stream = File.Create(temp))
            await JsonSerializer.SerializeAsync(stream, sessions, _json, ct);
        File.Move(temp, _path, overwrite: true);
    }
}
