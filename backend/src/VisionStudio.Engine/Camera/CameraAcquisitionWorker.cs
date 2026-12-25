using System.Diagnostics;

namespace VisionStudio.Engine.Camera;

/// <summary>
/// Long-running producer for one camera. It owns the grab loop/reconnect policy, while CameraManager owns device lifecycle.
/// Software trigger is host-gated and invokes the adapter command; External trigger is host-gated only for simulators.
/// Real vendor adapters keep GrabAsync blocked until the hardware SDK delivers an externally-triggered frame.
/// </summary>
public sealed class CameraAcquisitionWorker : IAsyncDisposable
{
    private readonly ICameraDevice _device;
    private readonly CameraFrameHub _hub;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _trigger = new(0, 1);
    private readonly object _statsGate = new();
    /// <summary>
    /// R02/A02：随触发信号传递的命令派发许可。许可在派发入口（调用方上下文）获取，
    /// 由工作线程持有至**实际下发阶段**（含底层触发调用/Grab）结束——"入队成功"不等于
    /// 物理动作完成，释放在下发返回之后；信号被合并/排空时立即释放，绝不泄漏在途计数。
    /// </summary>
    private readonly object _permitGate = new();
    private IDisposable? _pendingPermit;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    /// <summary>F08：停止收尾进行中——期间的 Start 被拒绝，防止新采集任务被旧 Stop 误清或失去控制句柄。</summary>
    private bool _stopping;
    private long _stopInvocationSequence;
    /// <summary>
    /// Q03：停止未确认隔离。宽限期结束时旧采集调用仍未返回（厂商 GrabAsync 忽略取消/卡死）——
    /// 此时绝不能清句柄/解除隔离，否则下一次 Start 会与仍在执行的旧 Grab 并发调用同一设备。
    /// 仅在旧循环真正结束（下次 Stop 的收尾核对通过）后解除。
    /// </summary>
    private volatile bool _stopUnconfirmed;
    private readonly TimeSpan _stopDrainGrace;
    private CameraAcquisitionState _state = CameraAcquisitionState.Stopped;
    private long _framesPublished;
    private long _errors;
    private long _reconnects;
    private long _timeouts;
    private long _lastSequence;
    /// <summary>
    /// Q03：采集代次。每次 Start 递增，进入"停止未确认"隔离时也递增（作废旧循环的状态与帧写入权）。
    /// 旧循环是孤儿任务时，它的状态更新与迟到帧都因代次不匹配被丢弃，不会覆盖隔离/新循环状态。
    /// </summary>
    private long _generation;
    private double _actualFps;
    private DateTimeOffset? _lastFrameAt;
    private string? _runtimeError;

    // Internal scheduling seam used only by lifecycle race tests. It runs after drain and before
    // identity reconciliation, outside the lifecycle lock and without changing stop semantics.
    internal Func<long, Task>? BeforeStopFinalizeAsync { get; set; }

    public CameraAcquisitionWorker(ICameraDevice device, CameraFrameHub hub, TimeSpan? stopDrainGrace = null)
    {
        _device = device;
        _hub = hub;
        // F08：旧采集循环的独立收尾期限（默认 5 秒）——Stop 绝不无限等待，也不依赖调用方 token。
        _stopDrainGrace = stopDrainGrace ?? TimeSpan.FromSeconds(5);
    }

    public bool IsRunning => _loop is { IsCompleted: false };
    public bool IsStopUnconfirmed => _stopUnconfirmed;

    public CameraAcquisitionStats Snapshot()
    {
        lock (_statsGate)
        {
            var telemetry = _device is ICameraTelemetryProvider provider
                ? provider.GetTelemetry()
                : new CameraDeviceTelemetry();
            return new CameraAcquisitionStats(
                _state,
                Interlocked.Read(ref _framesPublished),
                _hub.RingOverwrites,
                Interlocked.Read(ref _errors),
                Interlocked.Read(ref _reconnects),
                Interlocked.Read(ref _lastSequence),
                _actualFps,
                _lastFrameAt,
                _runtimeError,
                Interlocked.Read(ref _timeouts),
                telemetry.DriverDroppedFrames,
                telemetry.NativePixelFormat,
                telemetry.Transport);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            // Q03：停止未确认时绝不允许新采集——旧 GrabAsync 仍在对同一设备执行（隔离中），
            // 新循环会造成两条采集链并发调用厂商 SDK。必须显式失败而不是静默返回，
            // 否则调用方会把"未启动"当成"已启动"。
            if (_stopUnconfirmed)
                throw new InvalidOperationException(
                    "The previous stop could not be confirmed within the drain grace period; an acquisition call is still in flight " +
                    "on this device. Retry stop until it is confirmed (or restart the host) before starting acquisition again.");
            // F08：停止收尾进行中同样拒绝 Start——旧循环未收尾时创建新任务会被旧 Stop 的清理误伤。
            if (_stopping || IsRunning) return;
            SetState(CameraAcquisitionState.Starting, null);
            await _device.OpenAsync(cancellationToken);
            await _device.StartAsync(cancellationToken);
            DrainTrigger();
            _cts = new CancellationTokenSource();
            var generation = NextGeneration();
            _loop = Task.Run(() => LoopAsync(_cts.Token, generation), CancellationToken.None);
        }
        finally { _lifecycle.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? cts;
        Task? loop;
        long stopInvocation;
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            stopInvocation = ++_stopInvocationSequence;
            cts = _cts;
            loop = _loop;
            if (cts is null && loop is null)
            {
                _stopUnconfirmed = false;
                // R02：即便采集从未启动，也要排空待命信号与随信号挂起的派发许可（不泄漏在途计数）。
                DrainTrigger();
                SetState(CameraAcquisitionState.Stopped, null);
                return;
            }
            // F08：进入停止收尾——期间的 Start 一律被拒（见 StartAsync），收尾完成后做身份核对再清理。
            _stopping = true;
            SetState(CameraAcquisitionState.Stopping, null);
            cts?.Cancel();
        }
        finally { _lifecycle.Release(); }

        var drainTimedOut = false;
        if (loop is not null)
        {
            // F08：独立收尾期限——不依赖调用方 token（可能永不触发取消），也绝不无限等待旧循环。
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drain.CancelAfter(_stopDrainGrace);
            try { await loop.WaitAsync(drain.Token); }
            catch (OperationCanceledException) { drainTimedOut = !cancellationToken.IsCancellationRequested; }
            catch { /* loop 自身异常不得阻断收尾清理：控制句柄必须被一致地归还 */ }
        }

        if (BeforeStopFinalizeAsync is { } beforeFinalize)
            await beforeFinalize(stopInvocation).ConfigureAwait(false);

        // F08：清理必须完成（不可取消）——状态残留会让后续 Start/Stop 语义错乱。
        await _lifecycle.WaitAsync(CancellationToken.None);
        try
        {
            // Another Stop for this generation may have completed first, followed by a fresh Start.
            // A stale continuation must never clear or overwrite the newer generation's handles/state.
            if (!ReferenceEquals(_cts, cts) || !ReferenceEquals(_loop, loop))
                return;
            // Q03：旧循环仍未结束（宽限期已过，或调用方在收尾完成前取消了等待）⇒ 停止未确认。
            // 句柄、_cts 与隔离位全部保留：下一次 Start 会被显式拒绝，直到旧调用真正返回。
            // 取消"软件等待"不等于底层调用已终止——清理完成同样不等于。
            if (loop is { IsCompleted: false })
            {
                _stopUnconfirmed = true;
                // 作废旧循环的写入权：它若在隔离期间继续循环，状态更新与迟到帧都因代次不匹配被丢弃，
                // 不会把界面/接口从 StopUnconfirmed 覆盖回 Running。
                NextGeneration();
                var why = drainTimedOut
                    ? "the drain grace period elapsed"
                    : "the stop request was cancelled before the acquisition loop finished";
                SetState(CameraAcquisitionState.StopUnconfirmed,
                    $"Stop was not confirmed ({why}); the in-flight acquisition call blocks new starts until it returns. Retry stop to re-check.");
                return;
            }

            // F08：身份核对（与 _stopping 双保险）——只清理由本次 Stop 捕获的实例，绝不误清新任务。
            _cts?.Dispose();
            _cts = null;
            _loop = null;
            _stopping = false;
            _stopUnconfirmed = false;
            DrainTrigger();
            SetState(CameraAcquisitionState.Stopped,
                drainTimedOut ? "Stop drainage exceeded the grace period; the acquisition loop is finishing in the background." : null);
        }
        finally { _lifecycle.Release(); }
    }

    public void Trigger(IDisposable? dispatchPermit = null)
    {
        var mode = _device.Settings.TriggerMode;
        if (mode == CameraTriggerMode.Continuous) { dispatchPermit?.Dispose(); return; }
        if (mode == CameraTriggerMode.External && !_device.Capabilities.HostSimulatedExternalTrigger)
        {
            dispatchPermit?.Dispose();
            throw new InvalidOperationException($"Camera '{_device.Id}' is configured for hardware external trigger; the host cannot synthesize that line trigger.");
        }
        Signal(dispatchPermit);
    }

    /// <summary>R01：待处理触发对应的"真实下发完成"任务槽——与信号/许可同槽（_permitGate 保护）。</summary>
    private TaskCompletionSource? _pendingDispatch;

    /// <summary>
    /// R01（2026-10-11 复审）：入队触发并等待**真实下发**完成——返回即驱动软件触发调用已返回
    /// （下发确认成功）；抛出 = 已入队但下发失败/被取消（动作结果未知，调用方必须保留耐久记录）；
    /// 校验拒绝（相机停止/外触发模式）抛出 <see cref="CameraTriggerNotIssuedException"/>（未下发，可安全清除）。
    /// 与既有 Signal 合并语义一致：已存在待处理触发时并入同一次下发（等待同一完成任务）。
    /// </summary>
    public Task TriggerAndWaitAsync(IDisposable? dispatchPermit = null)
    {
        var mode = _device.Settings.TriggerMode;
        if (mode == CameraTriggerMode.Continuous) { dispatchPermit?.Dispose(); return Task.CompletedTask; }
        if (mode == CameraTriggerMode.External && !_device.Capabilities.HostSimulatedExternalTrigger)
        {
            dispatchPermit?.Dispose();
            throw new CameraTriggerNotIssuedException($"Camera '{_device.Id}' is configured for hardware external trigger; the host cannot synthesize that line trigger.");
        }
        Task dispatch;
        bool enqueued = false;
        lock (_permitGate)
        {
            // 判据是"是否已有未完成的下发"，不是信号计数（2026-12-01 修正）。
            // 旧实现只在 _trigger.CurrentCount > 0 时并入，而在"信号已被采集循环取走、下发尚未返回"
            // 的窗口里 CurrentCount 已归零 —— 此时会新建并覆盖 _pendingDispatch：前一个调用方的
            // 完成任务从此无人置位，而本方法没有 CancellationToken，调用方将永久挂起
            //（DrainTrigger 也只取消当前那一个）。这也与本方法注释声明的"并入同一次下发"不符。
            if (_pendingDispatch is not null)
            {
                // 已有待处理触发：并入同一次下发；本许可立即释放（与 Signal 合并语义一致）。
                dispatchPermit?.Dispose();
                dispatch = _pendingDispatch.Task;
            }
            else
            {
                _pendingPermit?.Dispose();
                _pendingPermit = dispatchPermit;
                _pendingDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dispatch = _pendingDispatch.Task;
                enqueued = true;
            }
        }
        if (enqueued)
        {
            try { _trigger.Release(); }
            catch (SemaphoreFullException) { /* 与循环消费竞争：许可/完成任务已随信号交付 */ }
        }
        return dispatch;
    }

    public void Wake() => Signal(null);

    /// <summary>R02：信号与许可同槽存储——信号被合并时许可立即释放（许可生命周期归本线程所有）。</summary>
    private void Signal(IDisposable? dispatchPermit = null)
    {
        lock (_permitGate)
        {
            if (_trigger.CurrentCount == 0)
            {
                _pendingPermit?.Dispose();
                _pendingPermit = dispatchPermit;
            }
            else
            {
                dispatchPermit?.Dispose();
                return;
            }
        }
        try { _trigger.Release(); }
        catch (SemaphoreFullException) { /* 与循环消费竞争：许可已随信号交付或被下一个 Signal 合并处理 */ }
    }

    private void DrainTrigger()
    {
        lock (_permitGate)
        {
            while (_trigger.Wait(0)) { }
            _pendingPermit?.Dispose();
            _pendingPermit = null;
            // R01：未消费的触发连同其"下发完成"任务一并取消——等待方得到取消而不是永久挂起
            //（取消 ≠ 下发完成：调用方据此保留动作记录）。
            _pendingDispatch?.TrySetCanceled();
            _pendingDispatch = null;
        }
    }

    /// <summary>取走本次触发的派发许可与"下发完成"任务（由当前迭代持有至下发结束）。</summary>
    private (IDisposable? Permit, TaskCompletionSource? Dispatch) TakePendingTrigger()
    {
        lock (_permitGate)
        {
            var permit = _pendingPermit;
            var dispatch = _pendingDispatch;
            _pendingPermit = null;
            _pendingDispatch = null;
            return (permit, dispatch);
        }
    }

    private void DisposePendingPermit()
    {
        lock (_permitGate)
        {
            _pendingPermit?.Dispose();
            _pendingPermit = null;
            _pendingDispatch?.TrySetCanceled();
            _pendingDispatch = null;
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken, long generation)
    {
        SetStateIfCurrent(generation, CameraAcquisitionState.Running, null);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var settings = _device.Settings.Normalize();
                var hostGatedExternal = settings.TriggerMode == CameraTriggerMode.External && _device.Capabilities.HostSimulatedExternalTrigger;
                // R02：本次迭代的派发许可——在真实下发（触发调用/Grab）结束后释放。
                // R01：同槽取走"下发完成"任务——真实触发调用返回/失败/取消时据此通知等待方。
                IDisposable? dispatchPermit = null;
                TaskCompletionSource? dispatchCompletion = null;
                if (settings.TriggerMode == CameraTriggerMode.Software || hostGatedExternal)
                {
                    SetStateIfCurrent(generation, CameraAcquisitionState.WaitingTrigger, null);
                    await _trigger.WaitAsync(cancellationToken);
                    (dispatchPermit, dispatchCompletion) = TakePendingTrigger();
                    SetStateIfCurrent(generation, CameraAcquisitionState.Running, null);
                    if (hostGatedExternal)
                    {
                        // 主机模拟外触发没有独立的软件触发调用可等待：信号交付即"下发完成"
                        //（随后的 GrabAsync 才是成帧阶段，许可仍覆盖到它结束）。
                        dispatchCompletion?.TrySetResult();
                    }
                }
                else if (settings.TriggerMode == CameraTriggerMode.External)
                {
                    // A real vendor adapter blocks in GrabAsync until the hardware line produces a frame.
                    SetStateIfCurrent(generation, CameraAcquisitionState.WaitingTrigger, null);
                }

                var sw = Stopwatch.StartNew();
                try
                {
                    if (settings.TriggerMode == CameraTriggerMode.Software)
                    {
                        try
                        {
                            await _device.ExecuteSoftwareTriggerAsync(cancellationToken);
                            // R01：驱动软件触发调用已返回——等待方此刻才能判定"下发完成"。
                            dispatchCompletion?.TrySetResult();
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            dispatchCompletion?.TrySetCanceled(cancellationToken);
                            throw;
                        }
                        catch (Exception ex)
                        {
                            dispatchCompletion?.TrySetException(ex);
                            throw;
                        }
                    }

                    using var frame = await _device.GrabAsync(TimeSpan.FromSeconds(2), cancellationToken);
                    // Q03：迟到帧丢弃——若本代次已被作废（停止未确认隔离/新循环接管），
                    // 这把旧帧不得进入帧环、也不得更新统计。
                    if (!TryPublishFrame(generation, frame)) return;
                    VisionStudio.Engine.Diagnostics.ObservabilitySignals.RecordCameraAcquisition(_device.Id, sw.Elapsed.TotalMilliseconds, success: true);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (CameraFrameTimeoutException)
                {
                    // No external/software-triggered frame arrived during this wait. This is not a disconnect.
                    Interlocked.Increment(ref _timeouts);
                    VisionStudio.Engine.Diagnostics.ObservabilitySignals.RecordCameraAcquisition(_device.Id, sw.Elapsed.TotalMilliseconds, success: false);
                    continue;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _errors);
                    VisionStudio.Engine.Diagnostics.ObservabilitySignals.RecordCameraAcquisition(_device.Id, sw.Elapsed.TotalMilliseconds, success: false);
                    SetStateIfCurrent(generation, CameraAcquisitionState.Reconnecting, ex.Message);
                    await ReconnectAsync(generation, cancellationToken);
                    continue;
                }
                finally
                {
                    // R02：许可覆盖整个下发阶段（触发调用 + Grab）——返回/超时/异常后才释放在途计数。
                    dispatchPermit?.Dispose();
                }

                if (settings.TriggerMode == CameraTriggerMode.Continuous)
                {
                    var period = TimeSpan.FromSeconds(1d / settings.TargetFps);
                    var remaining = period - sw.Elapsed;
                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, cancellationToken);
                }
            }
        }
        finally
        {
            // 取消/退出时可能仍有未被消费的触发信号与许可：一并释放，绝不让在途计数泄漏。
            DisposePendingPermit();
            SetStateIfCurrent(generation, CameraAcquisitionState.Stopped, null);
        }
    }

    private async Task ReconnectAsync(long generation, CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            attempt++;
            var delayMs = Math.Min(5000, 250 * (1 << Math.Min(4, attempt - 1)));
            await Task.Delay(delayMs, cancellationToken);
            try
            {
                try { await _device.StopAsync(cancellationToken); } catch { /* 重连前停止旧会话失败：继续尝试关闭并重开 */ }
                try { await _device.CloseAsync(cancellationToken); } catch { /* 重连前关闭旧会话失败：继续重开 */ }
                await _device.OpenAsync(cancellationToken);
                await _device.StartAsync(cancellationToken);
                Interlocked.Increment(ref _reconnects);
                SetStateIfCurrent(generation, CameraAcquisitionState.Running, null);
                return;
            }
            catch (Exception ex)
            {
                SetStateIfCurrent(generation, CameraAcquisitionState.Reconnecting, ex.Message);
            }
        }
    }

    private bool TryPublishFrame(long generation, VisionFrame frame)
    {
        lock (_statsGate)
        {
            // Q03：代次核对与帧发布处于同一临界区；一旦 Stop 作废此代次，迟到帧不能
            // 穿过检查/发布之间的竞态进入共享 FrameHub。
            if (_generation != generation) return false;
            _hub.Publish(frame);
            var sequence = frame.Sequence;
            var timestamp = frame.Timestamp;
            if (_lastFrameAt is { } previous)
            {
                var seconds = (timestamp - previous).TotalSeconds;
                if (seconds > 0)
                {
                    var instant = 1d / seconds;
                    _actualFps = _actualFps <= 0 ? instant : (_actualFps * 0.8 + instant * 0.2);
                }
            }
            _lastFrameAt = timestamp;
            _lastSequence = sequence;
            _runtimeError = null;
            _state = _device.Settings.TriggerMode is CameraTriggerMode.Software or CameraTriggerMode.External
                ? CameraAcquisitionState.WaitingTrigger
                : CameraAcquisitionState.Running;
            Interlocked.Increment(ref _framesPublished);
            return true;
        }
    }

    private long NextGeneration()
    {
        lock (_statsGate) return ++_generation;
    }

    /// <summary>Q03：仅当调用方仍是当前代次时才写入状态——孤儿循环不得覆盖隔离/新循环状态。</summary>
    private void SetStateIfCurrent(long generation, CameraAcquisitionState state, string? error)
    {
        lock (_statsGate)
        {
            if (_generation != generation) return;
            _state = state;
            _runtimeError = error;
        }
    }

    private void SetState(CameraAcquisitionState state, string? error)
    {
        lock (_statsGate)
        {
            _state = state;
            _runtimeError = error;
        }
    }

    /// <summary>Waits without a deadline for an unconfirmed grab to return, then reconciles its stop.</summary>
    internal async Task WaitForStopConfirmationAsync()
    {
        while (_stopUnconfirmed)
        {
            var loop = _loop;
            if (loop is not null)
            {
                try { await loop.ConfigureAwait(false); } catch { /* 采集循环异常已由循环内部报告：此处只等待退出 */ }
            }
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); } catch { /* 释放阶段停止失败：保留未确认状态，资源交由进程回收 */ }
        // Q03：旧采集调用仍未返回（停止未确认）时，释放同步原语会让仍在运行的孤儿循环抛
        // ObjectDisposedException，而底层问题（厂商调用卡死）不会因此消失。保留资源交由进程回收，
        // 绝不制造"已清理"的假象。
        if (_stopUnconfirmed) return;
        _trigger.Dispose();
        _lifecycle.Dispose();
    }
}

/// <summary>
/// R01（2026-10-11 复审）：触发在**入队前**被拒绝——相机未采集/外触发模式无法主机合成。
/// 没有任何动作下发给设备，调用方可安全执行 AbortBeforeIssue（清除意图而不留核对记录）。
/// 继承 InvalidOperationException 保持既有捕获兼容。
/// </summary>
public sealed class CameraTriggerNotIssuedException(string message) : InvalidOperationException(message);
