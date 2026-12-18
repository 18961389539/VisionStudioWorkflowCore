namespace VisionStudio.Engine.Runtime;

public enum DeviceLinkKind
{
    Camera,
    Plc
}

public enum DeviceLinkEvent
{
    Healthy,
    Disconnected,
    Reconnected,
    TimedOut,
    /// <summary>命令可能已经送到设备，但完成状态未知。这种状态不允许自动重发。</summary>
    CommandUnconfirmed
}

public enum DeviceLinkState
{
    Healthy,
    Unresponsive,
    Recovering,
    Faulted
}

public enum DeviceRecoveryAction
{
    Continue,
    Retry,
    Reconnect,
    Hold
}

public sealed record DeviceRecoveryDecision(
    DeviceLinkKind Kind,
    DeviceLinkState State,
    DeviceRecoveryAction Action,
    int Attempt,
    string Reason);

/// <summary>
/// 相机断线与 PLC 短时无响应的恢复预算。
/// 已经送出、完成与否无法证明的命令一律保持人工核对，不在这里自动重发。
/// </summary>
public sealed class DeviceLinkRecovery
{
    private readonly RealtimeResourcePolicy _policy;
    private int _cameraAttempts;
    private int _plcAttempts;
    private DeviceLinkState _cameraState = DeviceLinkState.Healthy;
    private DeviceLinkState _plcState = DeviceLinkState.Healthy;

    public DeviceLinkRecovery(RealtimeResourcePolicy policy)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _policy.Validate();
    }

    public DeviceLinkState CameraState => _cameraState;
    public DeviceLinkState PlcState => _plcState;

    public DeviceRecoveryDecision Observe(DeviceLinkKind kind, DeviceLinkEvent evt) => kind switch
    {
        DeviceLinkKind.Camera => ObserveCamera(evt),
        DeviceLinkKind.Plc => ObservePlc(evt),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported device link.")
    };

    private DeviceRecoveryDecision ObserveCamera(DeviceLinkEvent evt)
    {
        switch (evt)
        {
            case DeviceLinkEvent.Healthy:
            case DeviceLinkEvent.Reconnected:
                _cameraAttempts = 0;
                _cameraState = DeviceLinkState.Healthy;
                return new(DeviceLinkKind.Camera, _cameraState, DeviceRecoveryAction.Continue, 0,
                    evt == DeviceLinkEvent.Reconnected
                        ? "Camera reconnected. Capture can resume."
                        : "Camera link is healthy.");
            case DeviceLinkEvent.Disconnected:
            case DeviceLinkEvent.TimedOut:
                _cameraAttempts++;
                if (_cameraAttempts <= _policy.CameraReconnectAttempts)
                {
                    _cameraState = DeviceLinkState.Recovering;
                    return new(DeviceLinkKind.Camera, _cameraState, DeviceRecoveryAction.Reconnect, _cameraAttempts,
                        $"Camera link lost (attempt {_cameraAttempts}/{_policy.CameraReconnectAttempts}). Reconnect before the next grab.");
                }

                _cameraState = DeviceLinkState.Faulted;
                return new(DeviceLinkKind.Camera, _cameraState, DeviceRecoveryAction.Hold, _cameraAttempts,
                    "Camera reconnect budget is exhausted. Hold the line until an operator checks the link.");
            case DeviceLinkEvent.CommandUnconfirmed:
                _cameraState = DeviceLinkState.Faulted;
                return new(DeviceLinkKind.Camera, _cameraState, DeviceRecoveryAction.Hold, _cameraAttempts,
                    "Camera command completion is unknown. Do not issue another trigger until it is reconciled.");
            default:
                throw new ArgumentOutOfRangeException(nameof(evt), evt, "Unsupported camera event.");
        }
    }

    private DeviceRecoveryDecision ObservePlc(DeviceLinkEvent evt)
    {
        switch (evt)
        {
            case DeviceLinkEvent.Healthy:
                _plcAttempts = 0;
                _plcState = DeviceLinkState.Healthy;
                return new(DeviceLinkKind.Plc, _plcState, DeviceRecoveryAction.Continue, 0, "PLC link is healthy.");
            case DeviceLinkEvent.CommandUnconfirmed:
                _plcState = DeviceLinkState.Faulted;
                return new(DeviceLinkKind.Plc, _plcState, DeviceRecoveryAction.Hold, _plcAttempts,
                    "PLC command may already have been applied. Automatic retry is refused.");
            case DeviceLinkEvent.TimedOut:
            case DeviceLinkEvent.Disconnected:
                _plcAttempts++;
                if (_plcAttempts <= _policy.PlcRetryAttempts)
                {
                    _plcState = DeviceLinkState.Unresponsive;
                    return new(DeviceLinkKind.Plc, _plcState, DeviceRecoveryAction.Retry, _plcAttempts,
                        $"PLC did not respond (attempt {_plcAttempts}/{_policy.PlcRetryAttempts}). Retry the read; do not assume a write landed.");
                }

                _plcState = DeviceLinkState.Faulted;
                return new(DeviceLinkKind.Plc, _plcState, DeviceRecoveryAction.Hold, _plcAttempts,
                    "PLC stayed unresponsive past the retry budget. Hold the cycle.");
            case DeviceLinkEvent.Reconnected:
                _plcAttempts = 0;
                _plcState = DeviceLinkState.Healthy;
                return new(DeviceLinkKind.Plc, _plcState, DeviceRecoveryAction.Continue, 0, "PLC link recovered.");
            default:
                throw new ArgumentOutOfRangeException(nameof(evt), evt, "Unsupported PLC event.");
        }
    }
}
