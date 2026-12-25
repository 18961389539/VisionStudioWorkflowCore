using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// 跨运行节点缓存键的上下文维度：节点版本、标定版本、模型版本、后端版本与运行环境。
/// </summary>
public sealed record NodeCacheContext(
    string? NodeVersion = null,
    string? CalibrationVersion = null,
    string? ModelVersion = null,
    string? BackendVersion = null,
    string? RuntimeEnvironment = null)
{
    public static string DefaultRuntimeEnvironment { get; } =
        $"{RuntimeInformation.OSDescription}|{RuntimeInformation.ProcessArchitecture}|{RuntimeInformation.FrameworkDescription}";

    public static string DefaultBackendVersion { get; } =
        typeof(NodeExecutionCacheKey).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    public static NodeCacheContext Resolve(NodeDefinition node, NodeCacheContext? explicitContext = null)
    {
        var nodeVersion = explicitContext?.NodeVersion
            ?? TryReadStringParam(node, "__nodeVersion")
            ?? "1";
        var calibrationVersion = explicitContext?.CalibrationVersion
            ?? TryReadStringParam(node, "calibrationVersion")
            ?? TryReadStringParam(node, "calibrationId")
            ?? string.Empty;
        var modelVersion = explicitContext?.ModelVersion
            ?? TryReadStringParam(node, "modelVersion")
            ?? TryReadStringParam(node, "modelPackageId")
            ?? TryReadStringParam(node, "modelPath")
            ?? string.Empty;
        var backendVersion = explicitContext?.BackendVersion
            ?? TryReadStringParam(node, "executionBackend")
            ?? DefaultBackendVersion;
        var runtimeEnvironment = explicitContext?.RuntimeEnvironment
            ?? DefaultRuntimeEnvironment;

        return new NodeCacheContext(nodeVersion, calibrationVersion, modelVersion, backendVersion, runtimeEnvironment);
    }

    private static string? TryReadStringParam(NodeDefinition node, string key)
    {
        if (node.Parameters is null || !node.Parameters.TryGetValue(key, out var el)) return null;
        return el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();
    }
}

/// <summary>
/// 节点输入与参数的稳定哈希计算器，以及受影响下游子图分析器。
/// 用于调试预览与跨运行缓存复用：上游未变化时跳过重复计算。
/// </summary>
public static class NodeExecutionCacheKey
{
    public static string Compute(
        NodeDefinition node,
        IReadOnlyDictionary<string, VisionValue> inputs,
        IReadOnlyDictionary<string, string>? upstreamHashes = null,
        NodeCacheContext? cacheContext = null)
    {
        ArgumentNullException.ThrowIfNull(node);

        var ctx = NodeCacheContext.Resolve(node, cacheContext);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendString(sha, node.Type);
        AppendString(sha, "|nodeVer:");
        AppendString(sha, ctx.NodeVersion ?? "1");
        AppendString(sha, "|calVer:");
        AppendString(sha, ctx.CalibrationVersion ?? string.Empty);
        AppendString(sha, "|modelVer:");
        AppendString(sha, ctx.ModelVersion ?? string.Empty);
        AppendString(sha, "|backendVer:");
        AppendString(sha, ctx.BackendVersion ?? string.Empty);
        AppendString(sha, "|env:");
        AppendString(sha, ctx.RuntimeEnvironment ?? string.Empty);
        AppendString(sha, "|params:");

        if (node.Parameters is { Count: > 0 })
        {
            foreach (var kv in node.Parameters.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                AppendString(sha, kv.Key);
                AppendString(sha, "=");
                AppendCanonicalJson(sha, kv.Value);
                AppendString(sha, ";");
            }
        }

        AppendString(sha, "|inputs:");
        foreach (var kv in inputs.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            AppendString(sha, kv.Key);
            AppendString(sha, "=");
            AppendVisionValueFingerprint(sha, kv.Value);
            AppendString(sha, ";");
        }

        if (upstreamHashes is { Count: > 0 })
        {
            AppendString(sha, "|upstream:");
            foreach (var kv in upstreamHashes.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                AppendString(sha, kv.Key);
                AppendString(sha, "=");
                AppendString(sha, kv.Value);
                AppendString(sha, ";");
            }
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>计算给定变更节点集合在工作流拓扑中的所有受影响节点（含自身及下游传递闭包）。</summary>
    public static HashSet<string> FindAffectedSubgraph(
        WorkflowDefinition workflow,
        IEnumerable<string> changedNodeIds)
    {
        var affected = new HashSet<string>(changedNodeIds, StringComparer.OrdinalIgnoreCase);
        if (affected.Count == 0 || workflow.Edges.Count == 0) return affected;

        var outgoing = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var edge in workflow.Edges)
        {
            if (!outgoing.TryGetValue(edge.SourceNodeId, out var list))
            {
                list = [];
                outgoing[edge.SourceNodeId] = list;
            }
            list.Add(edge.TargetNodeId);
        }

        var queue = new Queue<string>(affected);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!outgoing.TryGetValue(current, out var targets)) continue;
            foreach (var next in targets)
            {
                if (affected.Add(next))
                    queue.Enqueue(next);
            }
        }

        return affected;
    }

    private static void AppendString(IncrementalHash sha, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        sha.AppendData(Encoding.UTF8.GetBytes(value));
    }

    private static void AppendCanonicalJson(IncrementalHash sha, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                AppendString(sha, "{");
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    AppendString(sha, prop.Name);
                    AppendString(sha, ":");
                    AppendCanonicalJson(sha, prop.Value);
                    AppendString(sha, ",");
                }
                AppendString(sha, "}");
                break;
            case JsonValueKind.Array:
                AppendString(sha, "[");
                foreach (var item in element.EnumerateArray())
                {
                    AppendCanonicalJson(sha, item);
                    AppendString(sha, ",");
                }
                AppendString(sha, "]");
                break;
            default:
                AppendString(sha, element.GetRawText());
                break;
        }
    }

    private static void AppendVisionValueFingerprint(IncrementalHash sha, VisionValue value)
    {
        AppendString(sha, value.Type.ToString());
        AppendString(sha, ":");
        if (value.Value is null)
        {
            AppendString(sha, "null");
            return;
        }

        if (value.Value is VisionImage img)
        {
            var mat = img.Mat;
            AppendString(sha, $"img:{mat.Width}x{mat.Height}x{mat.Type()}");
            if (!mat.Empty() && mat.IsContinuous())
            {
                // Sample up to 4KB across the image buffer for a fast, deterministic content fingerprint.
                var totalBytes = (int)Math.Min(int.MaxValue, mat.Total() * mat.ElemSize());
                if (totalBytes <= 4096)
                {
                    var buf = new byte[totalBytes];
                    System.Runtime.InteropServices.Marshal.Copy(mat.Data, buf, 0, totalBytes);
                    sha.AppendData(buf);
                }
                else
                {
                    const int sampleSize = 512;
                    var buf = new byte[sampleSize];
                    for (var i = 0; i < 8; i++)
                    {
                        var offset = (long)i * (totalBytes - sampleSize) / 7;
                        System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(mat.Data, (int)offset), buf, 0, sampleSize);
                        sha.AppendData(buf);
                    }
                }
            }
            return;
        }

        try
        {
            AppendString(sha, JsonSerializer.Serialize(value.Value));
        }
        catch
        {
            AppendString(sha, value.Value.ToString());
        }
    }
}
