using System.Collections.Concurrent;

namespace VisionStudio.Engine.Runtime;

public enum LeasedResourceKind
{
    Camera,
    Gpu,
    PlcChannel,
    TempFile
}

public sealed record ResourceLeaseInfo(
    string LeaseId,
    LeasedResourceKind Kind,
    string ResourceId,
    string OwnerId,
    DateTimeOffset AcquiredAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// 显式资源租约注册表：为相机、GPU、PLC 通道与临时文件提供有期限的租约和自动/显式释放，
/// 防止节点超时或异常退出后资源长期占用，并在取消后阻断延迟追溯写入。
/// </summary>
public sealed class ResourceLeaseRegistry
{
    private readonly ConcurrentDictionary<string, LeaseEntry> _active = new(StringComparer.Ordinal);

    public ManagedResourceLease Acquire(
        LeasedResourceKind kind,
        string resourceId,
        string ownerId,
        TimeSpan ttl,
        Action? onRelease = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        var now = DateTimeOffset.UtcNow;
        var leaseId = Guid.NewGuid().ToString("N");
        var entry = new LeaseEntry(
            new ResourceLeaseInfo(leaseId, kind, resourceId, ownerId, now, now + ttl),
            onRelease);
        _active[leaseId] = entry;
        return new ManagedResourceLease(this, leaseId, entry.Info);
    }

    public int ActiveCount => _active.Count;

    public IReadOnlyList<ResourceLeaseInfo> SnapshotActive()
        => _active.Values.Select(v => v.Info).ToList();

    public int RevokeExpired(DateTimeOffset? now = null)
    {
        var cutoff = now ?? DateTimeOffset.UtcNow;
        var revoked = 0;
        foreach (var pair in _active)
        {
            if (pair.Value.Info.ExpiresAt <= cutoff && Release(pair.Key))
                revoked++;
        }
        return revoked;
    }

    internal bool Release(string leaseId)
    {
        if (!_active.TryRemove(leaseId, out var entry)) return false;
        try { entry.OnRelease?.Invoke(); }
        catch (Exception ex)
        {
            // 忽略原因：单个租约释放回调失败不应阻断其余租约清理；记录 TraceWarning 日志并继续执行，不重试。
            System.Diagnostics.Trace.TraceWarning($"Resource lease release callback failed for '{leaseId}': {ex.Message}");
        }
        return true;
    }

    /// <summary>任务取消后禁止继续写入追溯结果。</summary>
    public static bool CanPersistTrace(CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested;

    private sealed record LeaseEntry(ResourceLeaseInfo Info, Action? OnRelease);
}

public sealed class ManagedResourceLease : IDisposable
{
    private readonly ResourceLeaseRegistry _registry;
    private string? _leaseId;

    internal ManagedResourceLease(ResourceLeaseRegistry registry, string leaseId, ResourceLeaseInfo info)
    {
        _registry = registry;
        _leaseId = leaseId;
        Info = info;
    }

    public ResourceLeaseInfo Info { get; }

    public void Dispose()
    {
        var id = Interlocked.Exchange(ref _leaseId, null);
        if (id is not null)
            _registry.Release(id);
    }
}
