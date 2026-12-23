using OpenCvSharp;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Engine.Tests.Optical;

public sealed class OpticalTuningTests
{
    [Fact]
    public async Task LightControllerManager_AppliesChannels_AndTracksState()
    {
        await using var manager = new LightControllerManager();
        manager.Register(new SimulatedLightController("light-test-1", "Test Light", channelCount: 4));

        await manager.ApplyChannelsAsync("light-test-1", [
            new LightChannelState(1, Enabled: true, Intensity: 200, StrobeDurationUs: 120, TriggerSource: "Software"),
            new LightChannelState(2, Enabled: false, Intensity: 0, StrobeDurationUs: 120, TriggerSource: "Software")
        ]);

        var desc = await manager.GetAsync("light-test-1");
        Assert.True(desc.Connected);
        Assert.Equal(4, desc.ChannelCount);
        Assert.True(desc.Channels[0].Enabled);
        Assert.Equal(200, desc.Channels[0].Intensity);
        Assert.False(desc.Channels[1].Enabled);
    }

    [Fact]
    public async Task SimulatedOpticalActuators_EnforceBounds_AndUpdateState()
    {
        await using var focus = new SimulatedFocusActuatorDevice("f1", "Focus", minPositionMm: 5, maxPositionMm: 30, initialPositionMm: 15);
        await focus.ConnectAsync();
        await focus.MoveToAsync(22.5);
        var fStatus = await focus.GetStatusAsync();
        Assert.Equal(22.5, fStatus.PositionMm);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => focus.MoveToAsync(35));

        await using var pol = new SimulatedPolarizerDevice("p1", "Polarizer");
        await pol.ConnectAsync();
        await pol.SetPolarizationAsync(PolarizerMode.Crossed, 45);
        var pStatus = await pol.GetStatusAsync();
        Assert.Equal(PolarizerMode.Crossed, pStatus.Mode);
        Assert.Equal(90.0, pStatus.AngleDeg);
    }

    [Fact]
    public void OpticalMetricsEvaluator_AndScorer_EvaluateContrastAndProxy()
    {
        using var img = new Mat(120, 120, MatType.CV_8UC1, new Scalar(120));
        Cv2.Rectangle(img, new Rect(20, 20, 30, 30), new Scalar(190), -1);

        var metrics = OpticalMetricsEvaluator.EvaluateImage(
            img,
            cycleTimeMs: 45,
            targetRoi: new OpticalRoi(20, 20, 30, 30),
            backgroundRoi: new OpticalRoi(70, 70, 30, 30));

        Assert.True(metrics.DefectContrast > 0.15);
        Assert.True(metrics.SaturationRatio < 0.01);
        Assert.Equal(45, metrics.CycleTimeMs);

        var proxyResult = OpticalObjectiveScorer.Score(metrics);
        Assert.True(proxyResult.UsedProxyMetrics);
        Assert.True(proxyResult.CompositeScore > 0.5);
        Assert.True(proxyResult.PassesConstraints);

        var labeledResult = OpticalObjectiveScorer.Score(
            metrics,
            defectObservation: new OpticalDefectObservation(DefectRecall: 0.98, FalsePositiveRate: 0.02, UsedProxyMetrics: false));
        Assert.False(labeledResult.UsedProxyMetrics);
        Assert.True(labeledResult.CompositeScore > 0.7);
    }

    [Fact]
    public void OpticalMetricsEvaluator_MergeMultiExposureHdr_ProducesValidMat()
    {
        using var dark = new Mat(64, 64, MatType.CV_8UC3, new Scalar(40, 40, 40));
        using var mid = new Mat(64, 64, MatType.CV_8UC3, new Scalar(120, 120, 120));
        using var bright = new Mat(64, 64, MatType.CV_8UC3, new Scalar(210, 210, 210));

        using var merged = OpticalMetricsEvaluator.MergeMultiExposureHdr([dark, mid, bright]);
        Assert.False(merged.Empty());
        Assert.Equal(64, merged.Rows);
        Assert.Equal(64, merged.Cols);
    }
}
