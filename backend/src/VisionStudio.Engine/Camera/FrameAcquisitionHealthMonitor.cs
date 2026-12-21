namespace VisionStudio.Engine.Camera;

public sealed record FrameContinuityOptions(
    long MaxFrameAgeMs = 0,
    long ExpectedTriggerIntervalMs = 0,
    double TriggerTimeoutFactor = 1.5d)
{
    public void Validate()
    {
        if (MaxFrameAgeMs < 0) throw new ArgumentOutOfRangeException(nameof(MaxFrameAgeMs));
        if (ExpectedTriggerIntervalMs < 0) throw new ArgumentOutOfRangeException(nameof(ExpectedTriggerIntervalMs));
        if (!double.IsFinite(TriggerTimeoutFactor) || TriggerTimeoutFactor < 1)
            throw new ArgumentOutOfRangeException(nameof(TriggerTimeoutFactor), "TriggerTimeoutFactor must be >= 1.");
    }
}

public enum FrameDisposition
{
    Accept,
    DropStale,
    DropDuplicate,
    DropOutOfOrder
}

/// <summary>单帧健康判定结果。</summary>
public sealed record FrameObservation(
    long Sequence,
    long DroppedSincePrevious,
    bool IsDuplicate,
    bool IsOutOfOrder,
    bool IsStale,
    bool TriggerTimedOut,
    FrameDisposition Disposition)
{
    public bool ShouldDrop => Disposition != FrameDisposition.Accept;
}

/// <summary>
/// 相机采集健康监控（纯逻辑）：
/// - 帧号连续性检测（丢失帧计数）、重复帧与乱序帧识别；
/// - 旧帧过滤（按采集时间戳与当前时间差）；
/// - 硬触发超时检测（相邻到达间隔超过预期触发周期的容差）。
/// 只依赖 <see cref="VisionFrame"/> 的 Sequence/Timestamp，不触碰像素与硬件 SDK。
/// </summary>
public sealed class FrameContinuityMonitor
{
    private readonly FrameContinuityOptions _options;
    private long? _lastSequence;
    private DateTimeOffset? _lastArrival;

    public FrameContinuityMonitor(FrameContinuityOptions? options = null)
    {
        _options = options ?? new FrameContinuityOptions();
        _options.Validate();
    }

    public long TotalFrames { get; private set; }
    public long DroppedFrames { get; private set; }
    public long DuplicateFrames { get; private set; }
    public long OutOfOrderFrames { get; private set; }
    public long StaleFrames { get; private set; }
    public long TriggerTimeouts { get; private set; }
    public long? LastSequence => _lastSequence;

    public FrameObservation Observe(VisionFrame frame, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(frame);
        TotalFrames++;

        var isDuplicate = _lastSequence.HasValue && frame.Sequence == _lastSequence.Value;
        var isOutOfOrder = _lastSequence.HasValue && frame.Sequence < _lastSequence.Value && !isDuplicate;
        var dropped = !isDuplicate && !isOutOfOrder && _lastSequence.HasValue && frame.Sequence > _lastSequence.Value
            ? frame.Sequence - _lastSequence.Value - 1
            : 0;
        var isStale = _options.MaxFrameAgeMs > 0
            && (now - frame.Timestamp).TotalMilliseconds > _options.MaxFrameAgeMs;
        var triggerTimedOut = _options.ExpectedTriggerIntervalMs > 0 && _lastArrival.HasValue
            && (now - _lastArrival.Value).TotalMilliseconds > _options.ExpectedTriggerIntervalMs * _options.TriggerTimeoutFactor;

        FrameDisposition disposition;
        if (isStale) { StaleFrames++; disposition = FrameDisposition.DropStale; }
        else if (isDuplicate) { DuplicateFrames++; disposition = FrameDisposition.DropDuplicate; }
        else if (isOutOfOrder) { OutOfOrderFrames++; disposition = FrameDisposition.DropOutOfOrder; }
        else disposition = FrameDisposition.Accept;

        DroppedFrames += dropped;
        if (triggerTimedOut) TriggerTimeouts++;

        if (!isDuplicate && !isOutOfOrder) _lastSequence = frame.Sequence;
        _lastArrival = now;

        return new FrameObservation(frame.Sequence, dropped, isDuplicate, isOutOfOrder, isStale, triggerTimedOut, disposition);
    }
}

/// <summary>相机关键采集参数快照（曝光/增益/像素格式/分辨率），用于快照与变化监控。</summary>
public sealed record CameraParameterSnapshot(
    long? ExposureUs = null,
    double? Gain = null,
    string? PixelFormat = null,
    int? Width = null,
    int? Height = null);

/// <summary>参数漂移结果：列出相对基线发生变化的字段。</summary>
public sealed record CameraParameterDrift(IReadOnlyList<string> ChangedFields)
{
    public bool HasDrift => ChangedFields.Count > 0;
}

/// <summary>
/// 相机参数快照与曝光/增益变化监控：保存基线，之后每次快照比对，报告变化字段。
/// 现场价值：相机被误调参、光源/曝光漂移可被立即发现。
/// </summary>
public sealed class CameraParameterMonitor
{
    private CameraParameterSnapshot? _baseline;

    public CameraParameterSnapshot? Baseline => _baseline;

    public void CaptureBaseline(CameraParameterSnapshot snapshot)
        => _baseline = snapshot ?? throw new ArgumentNullException(nameof(snapshot));

    public CameraParameterDrift Detect(CameraParameterSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (_baseline is null) throw new InvalidOperationException("Capture a baseline snapshot before detecting parameter drift.");
        var changed = new List<string>();
        if (_baseline.ExposureUs != current.ExposureUs) changed.Add("exposureUs");
        if (!NullableEquals(_baseline.Gain, current.Gain, 1e-9)) changed.Add("gain");
        if (!string.Equals(_baseline.PixelFormat, current.PixelFormat, StringComparison.OrdinalIgnoreCase)) changed.Add("pixelFormat");
        if (_baseline.Width != current.Width) changed.Add("width");
        if (_baseline.Height != current.Height) changed.Add("height");
        return new CameraParameterDrift(changed);
    }

    private static bool NullableEquals(double? left, double? right, double tolerance)
    {
        if (left is null || right is null) return left is null && right is null;
        return Math.Abs(left.Value - right.Value) <= tolerance;
    }
}