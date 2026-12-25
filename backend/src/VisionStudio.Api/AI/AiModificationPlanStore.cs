using System.Text.Json;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.Api.AI;

/// <summary>AI 修改计划持久化存储（原子文件写入）。</summary>
public sealed class AiModificationPlanStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly int _maxRecords;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<AiModificationPlan>? _cache;

    public AiModificationPlanStore(string filePath, int maxRecords = 500)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Plan store path is required.", nameof(filePath));
        _filePath = Path.GetFullPath(filePath);
        _maxRecords = Math.Clamp(maxRecords, 20, 5000);
    }

    public async Task<AiModificationPlan> SaveAsync(AiModificationPlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(ct).ConfigureAwait(false);
            var idx = records.FindIndex(p => string.Equals(p.PlanId, plan.PlanId, StringComparison.Ordinal));
            if (idx >= 0) records[idx] = plan;
            else records.Add(plan);

            if (records.Count > _maxRecords)
            {
                records = records
                    .OrderByDescending(p => p.CreatedAt)
                    .ThenBy(p => p.PlanId, StringComparer.Ordinal)
                    .Take(_maxRecords)
                    .ToList();
            }
            await SaveCoreAsync(records, ct).ConfigureAwait(false);
            _cache = records;
            return plan;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<AiModificationPlan>> ListAsync(int take = 50, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(ct).ConfigureAwait(false);
            return records
                .OrderByDescending(p => p.CreatedAt)
                .ThenBy(p => p.PlanId, StringComparer.Ordinal)
                .Take(Math.Clamp(take, 1, 500))
                .ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task<AiModificationPlan?> GetAsync(string planId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(planId)) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(ct).ConfigureAwait(false);
            return records.FirstOrDefault(p => string.Equals(p.PlanId, planId.Trim(), StringComparison.Ordinal));
        }
        finally { _gate.Release(); }
    }

    private async Task<List<AiModificationPlan>> LoadCoreAsync(CancellationToken ct)
    {
        if (_cache is not null) return _cache;
        if (!File.Exists(_filePath))
        {
            _cache = [];
            return _cache;
        }
        await using var stream = File.OpenRead(_filePath);
        var loaded = await JsonSerializer.DeserializeAsync<List<AiModificationPlan>>(stream, JsonOptions, ct).ConfigureAwait(false);
        _cache = loaded ?? [];
        return _cache;
    }

    private async Task SaveCoreAsync(List<AiModificationPlan> records, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tempPath = Path.Combine(dir ?? ".", $".{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, records, JsonOptions, ct).ConfigureAwait(false);
            }
            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                // 忽略原因：临时文件可能已被移动或短暂占用；
                // 记录 TraceWarning 日志，允许继续执行且不重试，主存储文件已写入成功。
                System.Diagnostics.Trace.TraceWarning($"Best-effort temp file cleanup failed for '{tempPath}': {ex.Message}");
            }
        }
    }
}
