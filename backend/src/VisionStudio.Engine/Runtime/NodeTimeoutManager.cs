using System.Diagnostics;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Manages CPU/GPU execution concurrency slots and node-level timeout budgets.
/// </summary>
public sealed class NodeTimeoutManager(
    ExecutionConcurrencyLimiter? concurrency = null,
    int defaultQueueTimeoutMs = 0)
{
    public int ResolveTimeoutMs(NodeDefinition node, int defaultNodeTimeoutMs)
    {
        var timeoutMs = NodeTimeoutPolicy.Resolve(node);
        if (timeoutMs == 0 && defaultNodeTimeoutMs > 0)
            timeoutMs = NodeTimeoutPolicy.Normalize(defaultNodeTimeoutMs);
        return timeoutMs;
    }

    internal async ValueTask<NodeExecutorResult> ExecuteWithTimeoutAsync(
        VisionNodeRegistration registration,
        NodeDefinition node,
        NodeExecutionContext context,
        int timeoutMs,
        int queueTimeoutMs,
        CancellationToken cancellationToken,
        Activity? activity)
    {
        var effectiveQueueTimeoutMs = queueTimeoutMs > 0 ? queueTimeoutMs : defaultQueueTimeoutMs;
        IExecutionSlot? cpuSlot = null;
        IExecutionSlot? gpuSlot = null;
        var queueStart = Stopwatch.GetTimestamp();
        long cpuHeldAt = 0;
        long gpuHeldAt = 0;
        try
        {
            if (concurrency is not null)
            {
                // GPU 优先：先申请 GPU，GPU 排队期间不持有 CPU 名额；GPU 到手后再申请 CPU 执行槽。
                if (registration.Catalog.Capabilities?.RequiresGpu == true)
                {
                    gpuSlot = await concurrency
                        .AcquireAsync(ExecutionResourceKind.Gpu, cancellationToken, effectiveQueueTimeoutMs)
                        .ConfigureAwait(false);
                    gpuHeldAt = Stopwatch.GetTimestamp();
                }
                cpuSlot = await concurrency
                    .AcquireAsync(ExecutionResourceKind.Cpu, cancellationToken, effectiveQueueTimeoutMs)
                    .ConfigureAwait(false);
                cpuHeldAt = Stopwatch.GetTimestamp();
            }

            var queueMs = Stopwatch.GetElapsedTime(queueStart).TotalMilliseconds;
            activity?.SetTag("vision.node.queue_time_ms", queueMs);

            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var executionStart = Stopwatch.GetTimestamp();
            NodeExecutorResult result;
            if (timeoutMs == 0)
            {
                result = await registration.ExecuteAsync(context, node, cancellationToken);
            }
            else
            {
                using var nodeBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                nodeBudget.CancelAfter(timeoutMs);
                try
                {
                    result = await registration.ExecuteAsync(context, node, nodeBudget.Token);
                    if (!cancellationToken.IsCancellationRequested && nodeBudget.IsCancellationRequested)
                    {
                        DisposeReturnedResources(context.Inputs, result);
                        throw new NodeTimeoutException(node.Type, timeoutMs, Stopwatch.GetElapsedTime(executionStart));
                    }
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && nodeBudget.IsCancellationRequested)
                {
                    throw new NodeTimeoutException(node.Type, timeoutMs, Stopwatch.GetElapsedTime(executionStart), ex);
                }
            }

            if (activity is not null)
            {
                var executionMs = Stopwatch.GetElapsedTime(executionStart).TotalMilliseconds;
                var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                activity.SetTag("vision.node.execution_time_ms", executionMs);
                activity.SetTag("vision.node.total_time_ms", queueMs + executionMs);
                activity.SetTag("vision.node.cpu_time_ms",
                    cpuHeldAt > 0 ? Stopwatch.GetElapsedTime(cpuHeldAt).TotalMilliseconds : 0d);
                activity.SetTag("vision.node.gpu_time_ms",
                    gpuHeldAt > 0 ? Stopwatch.GetElapsedTime(gpuHeldAt).TotalMilliseconds : 0d);
                activity.SetTag("vision.node.memory_allocated_bytes", allocatedBytes);
            }
            return result;
        }
        finally
        {
            gpuSlot?.Dispose();
            cpuSlot?.Dispose();
        }
    }

    internal static void DisposeReturnedResources(IReadOnlyDictionary<string, VisionValue> inputs, NodeExecutorResult result)
    {
        var released = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var value in result.Outputs.Values)
            if (value.Value is IDisposable disposable && released.Add(disposable)
                && !inputs.Values.Any(input => ReferenceEquals(input.Value, disposable)))
                try { disposable.Dispose(); } catch { /* preserve NodeTimeoutException */ }
    }
}
