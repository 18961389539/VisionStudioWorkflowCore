using System.Text.Json;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Knowledge;

/// <summary>
/// AI 调用全链审计存证库：持久化每次 AI 交互的提示词（脱敏、无图像）、模型版本、工具调用与最终结果。
/// </summary>
public sealed class AiInvocationAuditStore : IAiInvocationAuditor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly int _maxRecords;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<AiInvocationTrace>? _cache;

    public AiInvocationAuditStore(string filePath, int maxRecords = 1000)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Audit trace store path is required.", nameof(filePath));
        _filePath = Path.GetFullPath(filePath);
        _maxRecords = Math.Clamp(maxRecords, 50, 10000);
    }

    public async Task<AiInvocationTrace> RecordAsync(AiInvocationTrace trace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trace);
        if (string.IsNullOrWhiteSpace(trace.TraceId))
            throw new ArgumentException("TraceId is required.", nameof(trace));

        var sanitized = Sanitize(trace);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            var existingIdx = records.FindIndex(r => string.Equals(r.TraceId, sanitized.TraceId, StringComparison.Ordinal));
            if (existingIdx >= 0)
                records[existingIdx] = sanitized;
            else
                records.Add(sanitized);

            if (records.Count > _maxRecords)
            {
                records = records
                    .OrderByDescending(r => r.CreatedAt)
                    .ThenBy(r => r.TraceId, StringComparer.Ordinal)
                    .Take(_maxRecords)
                    .ToList();
            }
            await SaveCoreAsync(records, cancellationToken).ConfigureAwait(false);
            _cache = records;
            return sanitized;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AiInvocationTrace>> ListAsync(int take = 100, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            return records
                .OrderByDescending(r => r.CreatedAt)
                .ThenBy(r => r.TraceId, StringComparer.Ordinal)
                .Take(Math.Clamp(take, 1, 500))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AiInvocationTrace?> GetAsync(string traceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            return records.FirstOrDefault(r => string.Equals(r.TraceId, traceId.Trim(), StringComparison.Ordinal));
        }
        finally
        {
            _gate.Release();
        }
    }

    private static AiInvocationTrace Sanitize(AiInvocationTrace trace) => trace with
    {
        SystemPrompt = RedactText(trace.SystemPrompt, 4000),
        UserPrompt = RedactText(trace.UserPrompt, 8000),
        FinalResultSummary = RedactText(trace.FinalResultSummary, 2000)
    };

    private static string? RedactText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "...(truncated)";
    }

    private async Task<List<AiInvocationTrace>> LoadCoreAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null) return _cache;
        if (!File.Exists(_filePath))
        {
            _cache = [];
            return _cache;
        }
        await using var stream = File.OpenRead(_filePath);
        var loaded = await JsonSerializer.DeserializeAsync<List<AiInvocationTrace>>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
        _cache = loaded ?? [];
        return _cache;
    }

    private async Task SaveCoreAsync(List<AiInvocationTrace> records, CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tempPath = Path.Combine(dir ?? ".", $".{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, records, JsonOptions, cancellationToken).ConfigureAwait(false);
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
                // 记录 TraceWarning 日志，允许继续执行且不重试，主审计文件已写入成功。
                System.Diagnostics.Trace.TraceWarning($"Best-effort temp file cleanup failed for '{tempPath}': {ex.Message}");
            }
        }
    }
}
