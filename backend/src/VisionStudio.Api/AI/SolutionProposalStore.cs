using System.Text.Json;
using System.Text.Json.Serialization;
using VisionStudio.AI.Workflow;

namespace VisionStudio.Api.AI;

/// <summary>
/// AI 方案生成会话与完整修改记录（Revision Ledger）持久化存储。
/// 保留每次迭代、参数搜索、人工调整、影子运行与回滚的不可变历史记录。
/// </summary>
public sealed class SolutionProposalStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public SolutionProposalStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        Directory.CreateDirectory(rootDirectory);
        _filePath = Path.Combine(rootDirectory, "solution-proposals.json");
    }

    public string FilePath => _filePath;

    public async Task<SolutionProposalSession> CreateAsync(SolutionProposalSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await ReadUnsafeAsync(ct).ConfigureAwait(false);
            all.RemoveAll(s => string.Equals(s.SessionId, session.SessionId, StringComparison.Ordinal));
            all.Add(session);
            await WriteUnsafeAsync(all, ct).ConfigureAwait(false);
            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SolutionProposalSession?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await ReadUnsafeAsync(ct).ConfigureAwait(false);
            return all.FirstOrDefault(s => string.Equals(s.SessionId, sessionId.Trim(), StringComparison.Ordinal));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SolutionProposalSession>> ListAsync(int take = 50, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await ReadUnsafeAsync(ct).ConfigureAwait(false);
            return all
                .OrderByDescending(s => s.UpdatedAt)
                .Take(Math.Clamp(take, 1, 200))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SolutionProposalSession> UpdateAsync(
        string sessionId,
        Func<SolutionProposalSession, SolutionProposalSession> updater,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updater);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await ReadUnsafeAsync(ct).ConfigureAwait(false);
            var idx = all.FindIndex(s => string.Equals(s.SessionId, sessionId.Trim(), StringComparison.Ordinal));
            if (idx < 0)
                throw new KeyNotFoundException($"Solution proposal session '{sessionId}' was not found.");
            var updated = updater(all[idx]);
            all[idx] = updated;
            await WriteUnsafeAsync(all, ct).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<SolutionProposalSession>> ReadUnsafeAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath)) return [];
        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<List<SolutionProposalSession>>(stream, _json, ct).ConfigureAwait(false) ?? [];
    }

    private async Task WriteUnsafeAsync(List<SolutionProposalSession> items, CancellationToken ct)
    {
        var tmp = _filePath + ".tmp";
        await using (var stream = File.Create(tmp))
        {
            await JsonSerializer.SerializeAsync(stream, items, _json, ct).ConfigureAwait(false);
        }
        File.Move(tmp, _filePath, overwrite: true);
    }
}
