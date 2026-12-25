using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Workflow;

public sealed record ParameterHistoryEntry(
    string Id,
    string WorkflowId,
    string NodeId,
    string ParameterKey,
    JsonElement? BeforeValue,
    JsonElement? AfterValue,
    string Operator,
    DateTimeOffset ChangedAt,
    string Reason,
    string WorkflowVersion,
    bool Published);

public sealed record AppendParameterHistoryRequest(
    string NodeId,
    string ParameterKey,
    JsonElement? BeforeValue,
    JsonElement? AfterValue,
    string? Operator,
    string? Reason,
    string? WorkflowVersion,
    bool Published = false);

public sealed record ResultLockRecord(
    string WorkflowId,
    string RunId,
    string? NodeId,
    string LockedBy,
    DateTimeOffset LockedAt,
    JsonElement? ResultSnapshot = null);

public sealed record SetResultLockRequest(
    string RunId,
    string? NodeId,
    string? LockedBy,
    JsonElement? ResultSnapshot = null);

/// <summary>
/// 持久化参数历史存储：记录每次调参的修改前/后值、操作人员、修改时间、变更原因、工作流版本与发布状态。
/// </summary>
public sealed class ParameterHistoryStore
{
    private const int MaxEntriesPerWorkflow = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _sync = new();
    private readonly string _root;

    [ActivatorUtilitiesConstructor]
    public ParameterHistoryStore(IWebHostEnvironment environment, IConfiguration configuration)
        : this(Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "debug", "parameter-history"))
    {
    }

    internal ParameterHistoryStore(string rootDir)
    {
        _root = rootDir;
    }

    public IReadOnlyList<ParameterHistoryEntry> List(string workflowId)
    {
        var file = FilePath(workflowId);
        lock (_sync)
        {
            return ReadList(file);
        }
    }

    public ParameterHistoryEntry Append(string workflowId, AppendParameterHistoryRequest request, string fallbackOperator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentNullException.ThrowIfNull(request);

        var entry = new ParameterHistoryEntry(
            Guid.NewGuid().ToString("N")[..12],
            workflowId,
            request.NodeId,
            request.ParameterKey,
            request.BeforeValue,
            request.AfterValue,
            string.IsNullOrWhiteSpace(request.Operator) ? fallbackOperator : request.Operator.Trim(),
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(request.Reason) ? "Parameter tuning preview" : request.Reason.Trim(),
            string.IsNullOrWhiteSpace(request.WorkflowVersion) ? "draft" : request.WorkflowVersion.Trim(),
            request.Published);

        var file = FilePath(workflowId);
        lock (_sync)
        {
            var list = ReadList(file);
            list.Insert(0, entry);
            if (list.Count > MaxEntriesPerWorkflow)
                list.RemoveRange(MaxEntriesPerWorkflow, list.Count - MaxEntriesPerWorkflow);
            WriteJson(file, list);
        }
        return entry;
    }

    public void Clear(string workflowId)
    {
        var file = FilePath(workflowId);
        lock (_sync)
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private string FilePath(string workflowId)
    {
        var safe = string.Concat(workflowId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return Path.Combine(_root, $"{safe}.json");
    }

    private static List<ParameterHistoryEntry> ReadList(string file)
    {
        if (!File.Exists(file)) return [];
        var json = File.ReadAllText(file);
        return JsonSerializer.Deserialize<List<ParameterHistoryEntry>>(json, Json) ?? [];
    }

    private static void WriteJson<T>(string file, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = $"{file}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, Json));
        File.Move(tmp, file, overwrite: true);
    }
}

/// <summary>
/// 跨会话结果锁定存储：按工作流持久化当前锁定的调试运行批次与快照，刷新或重建会话后仍可恢复。
/// </summary>
public sealed class ResultLockStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _sync = new();
    private readonly string _root;

    [ActivatorUtilitiesConstructor]
    public ResultLockStore(IWebHostEnvironment environment, IConfiguration configuration)
        : this(Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "debug", "result-locks"))
    {
    }

    internal ResultLockStore(string rootDir)
    {
        _root = rootDir;
    }

    public ResultLockRecord? Get(string workflowId)
    {
        var file = FilePath(workflowId);
        lock (_sync)
        {
            if (!File.Exists(file)) return null;
            return JsonSerializer.Deserialize<ResultLockRecord>(File.ReadAllText(file), Json);
        }
    }

    public ResultLockRecord Set(string workflowId, SetResultLockRequest request, string fallbackActor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentNullException.ThrowIfNull(request);

        var record = new ResultLockRecord(
            workflowId,
            request.RunId,
            request.NodeId,
            string.IsNullOrWhiteSpace(request.LockedBy) ? fallbackActor : request.LockedBy.Trim(),
            DateTimeOffset.UtcNow,
            request.ResultSnapshot);

        var file = FilePath(workflowId);
        lock (_sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = $"{file}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(record, Json));
            File.Move(tmp, file, overwrite: true);
        }
        return record;
    }

    public bool Clear(string workflowId)
    {
        var file = FilePath(workflowId);
        lock (_sync)
        {
            if (!File.Exists(file)) return false;
            File.Delete(file);
            return true;
        }
    }

    private string FilePath(string workflowId)
    {
        var safe = string.Concat(workflowId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return Path.Combine(_root, $"{safe}.json");
    }
}
