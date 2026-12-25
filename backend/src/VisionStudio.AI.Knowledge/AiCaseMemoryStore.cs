using System.Text.Json;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Knowledge;

/// <summary>
/// 历史成功案例库（Case Memory）：
/// 沉淀“症状/问题 → 结构化参数修改 → 回归验证通过”的成功经验，
/// 支持基于中英文字符二元组 + 节点类型 + 标签的本地确定性检索。
/// </summary>
public sealed class AiCaseMemoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly int _maxRecords;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<AiCaseMemoryEntry>? _cache;

    public AiCaseMemoryStore(string filePath, int maxRecords = 1000)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Case memory path is required.", nameof(filePath));
        _filePath = Path.GetFullPath(filePath);
        _maxRecords = Math.Clamp(maxRecords, 20, 5000);
    }

    public async Task<AiCaseMemoryEntry> RecordAsync(AiCaseMemoryEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.CaseId))
            throw new ArgumentException("CaseId is required.", nameof(entry));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(ct).ConfigureAwait(false);
            var idx = records.FindIndex(r => string.Equals(r.CaseId, entry.CaseId, StringComparison.Ordinal));
            if (idx >= 0) records[idx] = entry;
            else records.Add(entry);

            if (records.Count > _maxRecords)
            {
                records = records
                    .OrderByDescending(r => r.CreatedAt)
                    .ThenBy(r => r.CaseId, StringComparer.Ordinal)
                    .Take(_maxRecords)
                    .ToList();
            }
            await SaveCoreAsync(records, ct).ConfigureAwait(false);
            _cache = records;
            return entry;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<AiCaseMatchResult>> SearchAsync(
        string? query,
        IReadOnlyList<string>? nodeTypes = null,
        int take = 10,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var records = await LoadCoreAsync(ct).ConfigureAwait(false);
            var queryTokens = Tokenize(query);
            var requestedTypes = (nodeTypes ?? [])
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var scored = new List<AiCaseMatchResult>();
            foreach (var item in records)
            {
                var reasons = new List<string>();
                double score = 0;

                if (requestedTypes.Count > 0)
                {
                    var matchedTypes = item.NodeTypes.Where(t => requestedTypes.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (matchedTypes.Length > 0)
                    {
                        score += 0.45 * ((double)matchedTypes.Length / requestedTypes.Count);
                        reasons.Add($"节点类型匹配: {string.Join(", ", matchedTypes)}");
                    }
                }

                if (queryTokens.Count > 0)
                {
                    var docText = $"{item.Title} {item.SymptomSummary} {item.ResolutionSummary} {string.Join(' ', item.Tags)} {string.Join(' ', item.NodeTypes)}";
                    var docTokens = Tokenize(docText);
                    var overlap = queryTokens.Count(t => docTokens.Contains(t));
                    if (overlap > 0)
                    {
                        var textSim = (double)overlap / queryTokens.Count;
                        score += 0.55 * textSim;
                        reasons.Add($"关键词/语义匹配度 {textSim:P0}");
                    }
                }
                else if (requestedTypes.Count == 0)
                {
                    score = 0.5;
                    reasons.Add("近期成功案例");
                }

                if (score > 0.05)
                {
                    if (item.RegressionAccuracy is >= 0.9)
                    {
                        score += 0.05;
                        reasons.Add($"回归准确率 {item.RegressionAccuracy.Value:P1}");
                    }
                    scored.Add(new AiCaseMatchResult(item, Math.Round(Math.Min(1.0, score), 3), reasons));
                }
            }

            return scored
                .OrderByDescending(s => s.SimilarityScore)
                .ThenByDescending(s => s.Case.CreatedAt)
                .Take(Math.Clamp(take, 1, 50))
                .ToArray();
        }
        finally { _gate.Release(); }
    }

    private static HashSet<string> Tokenize(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return set;
        var normalized = text.Trim().ToLowerInvariant();
        // 英文/数字词元
        var current = new System.Text.StringBuilder();
        foreach (var ch in normalized)
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-')
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                set.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) set.Add(current.ToString());

        // 中文/连续字符 2-gram，保证中文短语无需外部分词器也能精准匹配
        var compact = new string(normalized.Where(c => !char.IsWhiteSpace(c)).ToArray());
        for (var i = 0; i < compact.Length - 1; i++)
        {
            set.Add(compact.Substring(i, 2));
        }
        return set;
    }

    private async Task<List<AiCaseMemoryEntry>> LoadCoreAsync(CancellationToken ct)
    {
        if (_cache is not null) return _cache;
        if (!File.Exists(_filePath))
        {
            _cache = [];
            return _cache;
        }
        await using var stream = File.OpenRead(_filePath);
        var loaded = await JsonSerializer.DeserializeAsync<List<AiCaseMemoryEntry>>(stream, JsonOptions, ct).ConfigureAwait(false);
        _cache = loaded ?? [];
        return _cache;
    }

    private async Task SaveCoreAsync(List<AiCaseMemoryEntry> records, CancellationToken ct)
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
                // 记录 TraceWarning 日志，允许继续执行且不重试，案例记忆主文件已写入成功。
                System.Diagnostics.Trace.TraceWarning($"Best-effort temp file cleanup failed for '{tempPath}': {ex.Message}");
            }
        }
    }
}
