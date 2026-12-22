using System.Collections.Concurrent;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Shadow;

public sealed record ShadowDisagreementRecord(
    string DisagreementId,
    string ShadowSessionId,
    string StationId,
    string CycleId,
    string PrimaryRunId,
    string? FrameReference,
    string PrimaryDisposition,
    string ShadowDisposition,
    double PrimaryDurationMs,
    double ShadowDurationMs,
    DateTimeOffset CapturedAt,
    string? ShadowError = null);

/// <summary>
/// 影子运行判定差异存储：自动记录新旧配方所有判定不一致的样本，支持一键创建人工复核数据集。
/// </summary>
public sealed class ShadowDisagreementStore
{
    private readonly ConcurrentQueue<ShadowDisagreementRecord> _records = new();
    private const int MaxRetainedRecords = 10_000;

    public void Record(ShadowDisagreementRecord item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _records.Enqueue(item);
        while (_records.Count > MaxRetainedRecords && _records.TryDequeue(out _)) { }
    }

    public IReadOnlyList<ShadowDisagreementRecord> List(string? shadowSessionId = null, int take = 500)
    {
        var query = _records.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(shadowSessionId))
            query = query.Where(x => string.Equals(x.ShadowSessionId, shadowSessionId.Trim(), StringComparison.Ordinal));
        return query.Reverse().Take(Math.Clamp(take, 1, 5000)).ToArray();
    }

    public void Clear(string? shadowSessionId = null)
    {
        if (string.IsNullOrWhiteSpace(shadowSessionId))
        {
            while (_records.TryDequeue(out _)) { }
            return;
        }
        var remaining = _records
            .Where(x => !string.Equals(x.ShadowSessionId, shadowSessionId.Trim(), StringComparison.Ordinal))
            .ToArray();
        while (_records.TryDequeue(out _)) { }
        foreach (var item in remaining) _records.Enqueue(item);
    }

    public async Task<ValidationDatasetDetail> CreateReviewDatasetAsync(
        DatasetValidationStore datasets,
        string datasetName,
        string? shadowSessionId = null,
        CancellationToken ct = default)
    {
        var items = List(shadowSessionId, 5000);
        if (items.Count == 0)
            throw new ApiConflictException("当前没有判定不一致的影子样本，无需创建复核数据集。");

        var created = await datasets.CreateDatasetAsync(
            new CreateValidationDatasetRequest(
                datasetName,
                $"Shadow Mode 判定差异复核数据集（共 {items.Count} 条差异）"),
            ct);

        var inputs = items
            .Where(x => !string.IsNullOrWhiteSpace(x.PrimaryRunId))
            .DistinctBy(x => x.PrimaryRunId)
            .Select(x => new ValidationDatasetItemInput(
                SourceKind: "TRACE",
                SourceRef: x.PrimaryRunId,
                ExpectedDisposition: x.PrimaryDisposition is "OK" or "NG" ? x.PrimaryDisposition : "NG",
                Note: $"Shadow 差异：正式={x.PrimaryDisposition}, 候选={x.ShadowDisposition}"))
            .ToArray();

        if (inputs.Length == 0)
            return created;

        return await datasets.AddItemsAsync(created.Dataset.Id, new AddValidationDatasetItemsRequest(inputs), ct);
    }
}
