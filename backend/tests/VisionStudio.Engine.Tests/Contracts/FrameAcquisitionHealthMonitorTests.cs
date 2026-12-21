using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Tests;

public sealed class FrameAcquisitionHealthMonitorTests
{
    private static VisionFrame Frame(long sequence, DateTimeOffset timestamp)
        => new("cam", sequence, timestamp, null!, "Mono8");

    [Fact]
    public void DetectsGapsDuplicatesAndOutOfOrder()
    {
        var monitor = new FrameContinuityMonitor();
        var t = DateTimeOffset.UnixEpoch;

        Assert.Equal(FrameDisposition.Accept, monitor.Observe(Frame(1, t), t).Disposition);
        Assert.Equal(FrameDisposition.Accept, monitor.Observe(Frame(2, t), t.AddMilliseconds(10)).Disposition);

        var gap = monitor.Observe(Frame(4, t), t.AddMilliseconds(20));
        Assert.Equal(1, gap.DroppedSincePrevious);
        Assert.Equal(FrameDisposition.Accept, gap.Disposition);

        var duplicate = monitor.Observe(Frame(4, t), t.AddMilliseconds(30));
        Assert.True(duplicate.IsDuplicate);
        Assert.Equal(FrameDisposition.DropDuplicate, duplicate.Disposition);

        var outOfOrder = monitor.Observe(Frame(3, t), t.AddMilliseconds(40));
        Assert.True(outOfOrder.IsOutOfOrder);
        Assert.Equal(FrameDisposition.DropOutOfOrder, outOfOrder.Disposition);

        Assert.Equal(1, monitor.DroppedFrames);
        Assert.Equal(1, monitor.DuplicateFrames);
        Assert.Equal(1, monitor.OutOfOrderFrames);
    }

    [Fact]
    public void StaleFrameIsDropped()
    {
        var monitor = new FrameContinuityMonitor(new FrameContinuityOptions(MaxFrameAgeMs: 100));
        var t = DateTimeOffset.UnixEpoch;
        var observation = monitor.Observe(Frame(1, t), t.AddMilliseconds(250));
        Assert.True(observation.IsStale);
        Assert.Equal(FrameDisposition.DropStale, observation.Disposition);
        Assert.Equal(1, monitor.StaleFrames);
    }

    [Fact]
    public void TriggerTimeoutIsDetectedOnLateArrival()
    {
        var monitor = new FrameContinuityMonitor(new FrameContinuityOptions(ExpectedTriggerIntervalMs: 100));
        var t = DateTimeOffset.UnixEpoch;
        var first = monitor.Observe(Frame(1, t), t);
        Assert.False(first.TriggerTimedOut);
        var late = monitor.Observe(Frame(2, t.AddMilliseconds(300)), t.AddMilliseconds(300));
        Assert.True(late.TriggerTimedOut);
        Assert.Equal(1, monitor.TriggerTimeouts);
    }

    [Fact]
    public void ParameterMonitorDetectsExposureAndGainDrift()
    {
        var monitor = new CameraParameterMonitor();
        monitor.CaptureBaseline(new CameraParameterSnapshot(ExposureUs: 1000, Gain: 1.0, PixelFormat: "Mono8", Width: 640, Height: 480));

        Assert.False(monitor.Detect(new CameraParameterSnapshot(1000, 1.0, "Mono8", 640, 480)).HasDrift);

        var drift = monitor.Detect(new CameraParameterSnapshot(ExposureUs: 1500, Gain: 2.5, PixelFormat: "Mono8", Width: 640, Height: 480));
        Assert.True(drift.HasDrift);
        Assert.Contains("exposureUs", drift.ChangedFields);
        Assert.Contains("gain", drift.ChangedFields);
        Assert.DoesNotContain("width", drift.ChangedFields);
    }
}