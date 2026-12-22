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

    /// <summary>
    /// 兼容旧调用：只改变记录状态，不建立参数变更事务；若记录此前有事务则一并清除
    /// （因为这次“应用”只代表工程师手工确认了处置状态，不能在撤销时误恢复旧参数）。
    /// </summary>
    public Task<AiSuggestionRecord> ApplyAsync(
        string suggestionId,
        string? actor,
        string? note = null,
        CancellationToken cancellationToken = default)
        => TransitionAsync(suggestionId, "Applied", actor, note, transaction: null, cancellationToken);

    /// <summary>记录真实的节点参数变更事务，供后续撤销时校验、展示差异并恢复原始参数。</summary>
    public Task<AiSuggestionRecord> ApplyTransactionAsync(
        string suggestionId,
        string? actor,
        AiSuggestionChangeTransaction transaction,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (string.IsNullOrWhiteSpace(transaction.WorkflowId))
            throw new ArgumentException("WorkflowId is required for a suggestion transaction.", nameof(transaction));
        if (string.IsNullOrWhiteSpace(transaction.NodeId))
            throw new ArgumentException("NodeId is required for a suggestion transaction.", nameof(transaction));
        if (transaction.BeforeParameters.ValueKind != JsonValueKind.Object
            || transaction.AfterParameters.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("BeforeParameters and AfterParameters must be JSON objects.", nameof(transaction));
        return TransitionAsync(suggestionId, "Applied", actor, note, transaction, cancellationToken);
    }

    /// <summary>
    /// 仅修改记录状态为 Undone（“标记已撤销”）。包含参数变更事务的建议禁止走此路径，
    /// 必须通过参数恢复流程完成撤销，避免审计记录显示已撤销而设计器参数实际未恢复。
    /// </summary>
    public Task<AiSuggestionRecord> UndoAsync(
        string suggestionId,
        string? actor,
        string? note = null,
        CancellationToken cancellationToken = default)
        => TransitionAsync(suggestionId, "Undone", actor, note, transaction: null, cancellationToken);

    public Task<AiSuggestionRecord> RejectAsync(
        string suggestionId,
        string? actor,
        string? note = null,
        CancellationToken cancellationToken = default)
        => TransitionAsync(suggestionId, "Rejected", actor, note, transaction: null, cancellationToken);

    /// <summary>撤销事务成功后更新审计记录：写入已恢复状态与不可变历史。</summary>
    public async Task<AiSuggestionRecord> CompleteUndoAsync(
        string suggestionId,
        string? actor,
        string? note,
        string? message = null,
        CancellationToken cancellationToken = default)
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
            if (!current.HasChangeTransaction)
                throw new InvalidOperationException($"建议 '{suggestionId}' 没有节点参数变更事务，只能标记已撤销。");
            if (current.Status != "Applied")
                throw new InvalidOperationException($"建议 '{suggestionId}' 当前状态为 {current.Status}，不能转换为 Undone。");

            var now = DateTimeOffset.UtcNow;
            var updated = current with
            {
                Status = "Undone",
                UndoStatus = SuggestionUndoStatuses.Undone,
                UndoMessage = message,
                UndoneAt = now,
                UndoneBy = actor,
                History = [
                    .. current.History ?? [],
                    new AiSuggestionEvent("Undone", now, actor, note)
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

    /// <summary>
    /// 撤销被检查阻止时保留 Applied 状态，但记录阻止原因（Conflict/Failed）与审计事件，
    /// 防止工程师误以为已恢复参数，也便于后续排查。
    /// </summary>
    public async Task<AiSuggestionRecord> RecordUndoBlockedAsync(
        string suggestionId,
        string undoStatus,
        string message,
        string? actor,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(suggestionId))
            throw new ArgumentException("SuggestionId is required.", nameof(suggestionId));
        if (undoStatus is not (SuggestionUndoStatuses.Conflict or SuggestionUndoStatuses.Failed))
            throw new ArgumentException("Blocked undo status must be Conflict or Failed.", nameof(undoStatus));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            var index = records.FindIndex(item =>
                item.SuggestionId.Equals(suggestionId.Trim(), StringComparison.Ordinal));
            if (index < 0) throw new KeyNotFoundException($"建议 '{suggestionId}' 不存在。");
            var current = records[index];
            if (!current.HasChangeTransaction)
                throw new InvalidOperationException($"建议 '{suggestionId}' 没有节点参数变更事务。");
            if (current.Status != "Applied")
                throw new InvalidOperationException($"建议 '{suggestionId}' 当前状态为 {current.Status}，不能记录撤销阻止。");

            var now = DateTimeOffset.UtcNow;
            var detail = string.IsNullOrWhiteSpace(note) ? message : $"{note}；{message}";
            var updated = current with
            {
                UndoStatus = undoStatus,
                UndoMessage = message,
                History = [
                    .. current.History ?? [],
                    new AiSuggestionEvent("UndoBlocked", now, actor, detail)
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

    private async Task<AiSuggestionRecord> TransitionAsync(
        string suggestionId,
        string targetStatus,
        string? actor,
        string? note,
        AiSuggestionChangeTransaction? transaction,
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
            if (targetStatus == "Undone" && current.HasChangeTransaction)
            {
                throw new InvalidOperationException(
                    $"建议 '{suggestionId}' 记录了节点参数变更事务，必须恢复原始参数并重新编译后才能撤销，不能只修改记录状态。");
            }

            var now = DateTimeOffset.UtcNow;
            var isApply = targetStatus == "Applied";
            var applyWithTransaction = isApply && transaction is not null;
            var applyWithoutTransaction = isApply && transaction is null;
            var updated = current with
            {
                Status = targetStatus,
                AppliedAt = isApply ? now : current.AppliedAt,
                AppliedBy = isApply ? actor : current.AppliedBy,
                UndoneAt = isApply ? null : targetStatus == "Undone" ? now : current.UndoneAt,
                UndoneBy = isApply ? null : targetStatus == "Undone" ? actor : current.UndoneBy,
                WorkflowId = transaction?.WorkflowId ?? current.WorkflowId,
                NodeId = transaction?.NodeId ?? current.NodeId,
                BeforeParameters = applyWithTransaction
                    ? transaction!.BeforeParameters
                    : applyWithoutTransaction ? null : current.BeforeParameters,
                AfterParameters = applyWithTransaction
                    ? transaction!.AfterParameters
                    : applyWithoutTransaction ? null : current.AfterParameters,
                BeforeVersion = applyWithTransaction
                    ? transaction!.BeforeVersion
                    : applyWithoutTransaction ? null : current.BeforeVersion,
                AfterVersion = applyWithTransaction
                    ? transaction!.AfterVersion
                    : applyWithoutTransaction ? null : current.AfterVersion,
                UndoStatus = applyWithTransaction
                    ? SuggestionUndoStatuses.Available
                    : applyWithoutTransaction ? SuggestionUndoStatuses.None : current.UndoStatus,
                UndoMessage = isApply ? null : current.UndoMessage,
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