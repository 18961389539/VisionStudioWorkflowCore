using System.Text.Json;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Knowledge;

/// <summary>
/// AI 建议的本地存证库（JSON 文件，位于数据根 data/ai 下）。
///
/// 为什么不用数据库：建议记录是“低频、文档型、需要整份快照”的数据，文件即可满足；
/// 但写入必须原子（临时文件 + 覆盖移动），避免断电留下半份 JSON 让追溯链失效。
/// 存储内容不包含图像，只包含诊断指标与前后参数快照。
/// </summary>
public sealed class AiSuggestionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly int _maxRecords;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<AiSuggestionRecord>? _cache;

    public AiSuggestionStore(string filePath, int maxRecords = 500)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Suggestion store path is required.", nameof(filePath));
        _filePath = Path.GetFullPath(filePath);
        _maxRecords = Math.Clamp(maxRecords, 10, 5000);
    }

    public async Task<AiSuggestionRecord> RecordAsync(
        AiSuggestionRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.SuggestionId))
            throw new ArgumentException("SuggestionId is required.", nameof(record));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            if (records.Any(item => item.SuggestionId.Equals(record.SuggestionId, StringComparison.Ordinal)))
                throw new InvalidOperationException($"建议 '{record.SuggestionId}' 已存在，拒绝覆盖历史记录。");
            var withHistory = record.History is { Count: > 0 }
                ? record
                : record with
                {
                    History = [new AiSuggestionEvent("Proposed", record.CreatedAt, record.Actor)]
                };
            records.Add(withHistory);
            if (records.Count > _maxRecords)
            {
                records = records.OrderByDescending(item => item.CreatedAt)
                    .ThenBy(item => item.SuggestionId, StringComparer.Ordinal)
                    .Take(_maxRecords)
                    .ToList();
            }
            await SaveCoreAsync(records, cancellationToken).ConfigureAwait(false);
            _cache = records;
            return withHistory;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await LoadCoreAsync(cancellationToken).ConfigureAwait(false)).Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AiSuggestionRecord>> ListAsync(
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            return records
                .OrderByDescending(item => item.CreatedAt)
                .ThenBy(item => item.SuggestionId, StringComparer.Ordinal)
                .Take(Math.Clamp(take, 1, 500))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AiSuggestionRecord?> GetAsync(
        string suggestionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(suggestionId)) return null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            return records.FirstOrDefault(item =>
                item.SuggestionId.Equals(suggestionId.Trim(), StringComparison.Ordinal));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>应用建议只改变记录状态；真正的参数/流程变更由工程师在编辑器中确认。</summary>
    public Task<AiSuggestionRecord> ApplyAsync(
        string suggestionId,
        string? actor,
        string? note = null,
        CancellationToken cancellationToken = default)
        => TransitionAsync(suggestionId, "Applied", actor, note, cancellationToken);

    public Task<AiSuggestionRecord> UndoAsync(
        string suggestionId,
        string? actor,
        string? note = null,
        CancellationToken cancellationToken = default)
        => TransitionAsync(suggestionId, "Undone", actor, note, cancellationToken);

    public Task<AiSuggestionRecord> RejectAsync(
        string suggestionId,
        string? actor,
        string? note = null,
        CancellationToken cancellationToken = default)
        => TransitionAsync(suggestionId, "Rejected", actor, note, cancellationToken);

    private async Task<AiSuggestionRecord> TransitionAsync(
        string suggestionId,
        string targetStatus,
        string? actor,
        string? note,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(suggestionId))
            throw new ArgumentException("SuggestionId is required.", nameof(suggestionId));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            var index = records.FindIndex(item =>
                item.SuggestionId.Equals(suggestionId.Trim(), StringComparison.Ordinal));
            if (index < 0) throw new KeyNotFoundException($"建议 '{suggestionId}' 不存在。");
            var current = records[index];
            var allowed = targetStatus switch
            {
                "Applied" => current.Status is "Proposed" or "Undone",
                "Undone" => current.Status == "Applied",
                "Rejected" => current.Status == "Proposed",
                _ => false
            };
            if (!allowed)
            {
                throw new InvalidOperationException(
                    $"建议 '{suggestionId}' 当前状态为 {current.Status}，不能转换为 {targetStatus}。");
            }

            var now = DateTimeOffset.UtcNow;
            var updated = current with
            {
                Status = targetStatus,
                AppliedAt = targetStatus == "Applied" ? now : current.AppliedAt,
                AppliedBy = targetStatus == "Applied" ? actor : current.AppliedBy,
                UndoneAt = targetStatus == "Undone" ? now : current.UndoneAt,
                UndoneBy = targetStatus == "Undone" ? actor : current.UndoneBy,
                History = [
                    .. current.History ?? [],
                    new AiSuggestionEvent(targetStatus, now, actor, note)
                ]
            };
            records[index] = updated;
            await SaveCoreAsync(records, cancellationToken).ConfigureAwait(false);
            _cache = records;
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<AiSuggestionRecord>> LoadCoreAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null) return _cache;
        if (!File.Exists(_filePath))
        {
            _cache = [];
            return _cache;
        }

        try
        {
            var json = await File.ReadAllTextAsync(_filePath, cancellationToken).ConfigureAwait(false);
            _cache = JsonSerializer.Deserialize<List<AiSuggestionRecord>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            // 保留损坏文件供人工取证，再以空库继续服务；绝不静默删除历史。
            var backup = $"{_filePath}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            File.Move(_filePath, backup, overwrite: true);
            _cache = [];
        }
        return _cache;
    }

    private async Task SaveCoreAsync(List<AiSuggestionRecord> records, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var temp = _filePath + ".tmp";
        var json = JsonSerializer.Serialize(records, JsonOptions);
        await File.WriteAllTextAsync(temp, json, cancellationToken).ConfigureAwait(false);
        File.Move(temp, _filePath, overwrite: true);
    }
}