namespace VisionStudio.Engine.Runtime;

/// <summary>
/// 产线节拍的资源边界。0 表示“这一项不额外收紧”，因此缺省配置不会改变既有周期。
/// 采集与算法之间的队列由 <see cref="FrameProcessingLane{TFrame,TResult}"/> 消费这些值。
/// </summary>
public sealed class RealtimeResourcePolicy
{
    /// <summary>单次工作流的总超时。0 表示沿用调用方已经给出的周期预算。</summary>
    public int RunTimeoutMs { get; set; }

    /// <summary>未写 <c>__timeoutMs</c> 的节点使用的超时。0 表示不设节点级超时。</summary>
    public int DefaultNodeTimeoutMs { get; set; }

    /// <summary>待处理帧队列长度。0 在采集车道里会落到 4。</summary>
    public int MaxQueueLength { get; set; } = 4;

    public BackpressureMode Backpressure { get; set; } = BackpressureMode.Drop;

    /// <summary><see cref="BackpressureMode.Block"/> 时采集侧最多等待多久，之后仍按丢帧策略处理。</summary>
    public int BackpressureWaitMs { get; set; }

    public FrameDropPolicy FrameDrop { get; set; } = FrameDropPolicy.DropOldest;

    /// <summary>进程工作集以及车道内未完成帧字节的上限。0 表示不设内存预算。</summary>
    public long MemoryBudgetBytes { get; set; }

    /// <summary>同时执行的算法/分支上限。0 表示不额外限制（采集车道会落到 1）。</summary>
    public int MaxParallelism { get; set; }

    public bool PreserveResultOrder { get; set; } = true;

    public int CameraReconnectAttempts { get; set; } = 3;

    public int CameraReconnectDelayMs { get; set; } = 250;

    /// <summary>PLC 单次无响应超过该时间记一次超时。0 表示调用方自己判断超时。</summary>
    public int PlcUnresponsiveTimeoutMs { get; set; } = 500;

    public int PlcRetryAttempts { get; set; } = 2;

    /// <summary>剩余磁盘低于该值时拒绝新的周期/帧。0 表示不在执行入口检查磁盘。</summary>
    public long MinFreeDiskBytes { get; set; }

    public void Validate()
    {
        RequireRange(RunTimeoutMs, 0, NodeTimeoutPolicy.AbsoluteMaxTimeoutMs, nameof(RunTimeoutMs));
        RequireRange(DefaultNodeTimeoutMs, 0, NodeTimeoutPolicy.AbsoluteMaxTimeoutMs, nameof(DefaultNodeTimeoutMs));
        RequireRange(MaxQueueLength, 0, 4096, nameof(MaxQueueLength));
        RequireRange(BackpressureWaitMs, 0, 60_000, nameof(BackpressureWaitMs));
        if (MemoryBudgetBytes < 0) throw new ArgumentOutOfRangeException(nameof(MemoryBudgetBytes));
        RequireRange(MaxParallelism, 0, 256, nameof(MaxParallelism));
        RequireRange(CameraReconnectAttempts, 0, 100, nameof(CameraReconnectAttempts));
        RequireRange(CameraReconnectDelayMs, 0, 60_000, nameof(CameraReconnectDelayMs));
        RequireRange(PlcUnresponsiveTimeoutMs, 0, 120_000, nameof(PlcUnresponsiveTimeoutMs));
        RequireRange(PlcRetryAttempts, 0, 20, nameof(PlcRetryAttempts));
        if (MinFreeDiskBytes < 0) throw new ArgumentOutOfRangeException(nameof(MinFreeDiskBytes));
    }

    /// <summary>采集车道必须有界：未配置的队列和并行度在这里落到可运行的默认值。</summary>
    public RealtimeResourcePolicy MaterializeForLane()
    {
        Validate();
        var copy = Clone();
        if (copy.MaxQueueLength <= 0) copy.MaxQueueLength = 4;
        if (copy.MaxParallelism <= 0) copy.MaxParallelism = 1;
        if (copy.Backpressure == BackpressureMode.Drop && copy.FrameDrop == FrameDropPolicy.None)
            copy.FrameDrop = FrameDropPolicy.DropOldest;
        return copy;
    }

    public int ResolveItemTimeoutMs()
    {
        if (RunTimeoutMs > 0) return RunTimeoutMs;
        return DefaultNodeTimeoutMs > 0 ? DefaultNodeTimeoutMs : 0;
    }

    public RealtimeResourcePolicy Clone() => new()
    {
        RunTimeoutMs = RunTimeoutMs,
        DefaultNodeTimeoutMs = DefaultNodeTimeoutMs,
        MaxQueueLength = MaxQueueLength,
        Backpressure = Backpressure,
        BackpressureWaitMs = BackpressureWaitMs,
        FrameDrop = FrameDrop,
        MemoryBudgetBytes = MemoryBudgetBytes,
        MaxParallelism = MaxParallelism,
        PreserveResultOrder = PreserveResultOrder,
        CameraReconnectAttempts = CameraReconnectAttempts,
        CameraReconnectDelayMs = CameraReconnectDelayMs,
        PlcUnresponsiveTimeoutMs = PlcUnresponsiveTimeoutMs,
        PlcRetryAttempts = PlcRetryAttempts,
        MinFreeDiskBytes = MinFreeDiskBytes
    };

    private static void RequireRange(int value, int min, int max, string name)
    {
        if (value < min || value > max)
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be between {min} and {max}.");
    }
}

public enum BackpressureMode
{
    /// <summary>队列满时等待 <see cref="RealtimeResourcePolicy.BackpressureWaitMs"/>，超时后再丢弃或拒绝。</summary>
    Block,
    /// <summary>队列满时立即拒绝新帧，已在队列中的帧保留。</summary>
    Reject,
    /// <summary>队列满时按 <see cref="FrameDropPolicy"/> 丢帧，采集线程不等待算法。</summary>
    Drop
}

public enum FrameDropPolicy
{
    None,
    DropOldest,
    DropNewest
}
