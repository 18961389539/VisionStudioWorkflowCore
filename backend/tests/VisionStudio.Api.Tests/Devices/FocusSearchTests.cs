using OpenCvSharp;
using VisionStudio.Api.Devices;

namespace VisionStudio.Api.Tests.Devices;

public sealed class FocusSearchTests
{
    [Fact]
    public void J01_11LevelBlurSequence_SelectionErrorAtMost1Step()
    {
        var baseImg = new Mat(128, 128, MatType.CV_8UC1);
        for (var y = 0; y < 128; y++)
            for (var x = 0; x < 128; x++)
                baseImg.Set(y, x, (byte)(128 + 90 * Math.Sin(x * 0.6) * Math.Cos(y * 0.6)));

        var frames = new List<FocusFrameInput>();
        const int bestLevel = 5;
        try
        {
            for (var i = 0; i < 11; i++)
            {
                var dist = Math.Abs(i - bestLevel);
                var img = new Mat();
                if (dist == 0) baseImg.CopyTo(img);
                else Cv2.GaussianBlur(baseImg, img, new Size(dist * 2 + 1, dist * 2 + 1), dist * 1.2);
                frames.Add(new FocusFrameInput(i * 1.0, img));
            }

            var res = new FocusSearchService().AnalyzeOfflineSequence(frames);
            Assert.Equal("OK", res.Decision);
            Assert.True(Math.Abs(res.BestPosition - bestLevel) <= 1.0, $"BestPosition={res.BestPosition}");
            Assert.Equal(0, res.DeviceCallCount);
        }
        finally
        {
            baseImg.Dispose();
            foreach (var f in frames) f.Image?.Dispose();
        }
    }

    [Fact]
    public void J02_FlatBimodalAndMissingPosition_ReturnReview()
    {
        var svc = new FocusSearchService();

        // 1. Flat constant image
        using var flat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(100));
        var flatRes = svc.AnalyzeOfflineSequence([
            new FocusFrameInput(0, flat), new FocusFrameInput(1, flat), new FocusFrameInput(2, flat)
        ]);
        Assert.Equal("REVIEW", flatRes.Decision);

        // 2. Bimodal peaks
        var bimodal = svc.AnalyzeOfflineSequence([
            new FocusFrameInput(0, PrecomputedSharpness: 10),
            new FocusFrameInput(1, PrecomputedSharpness: 100),
            new FocusFrameInput(2, PrecomputedSharpness: 20),
            new FocusFrameInput(3, PrecomputedSharpness: 98),
            new FocusFrameInput(4, PrecomputedSharpness: 10)
        ]);
        Assert.Equal("REVIEW", bimodal.Decision);

        // 3. Missing position
        var missing = svc.AnalyzeOfflineSequence([
            new FocusFrameInput(0, PrecomputedSharpness: 10),
            new FocusFrameInput(null, PrecomputedSharpness: 100),
            new FocusFrameInput(2, PrecomputedSharpness: 10)
        ]);
        Assert.Equal("REVIEW", missing.Decision);
    }

    [Fact]
    public void J03_J04_OfflineZeroDeviceCalls_SimulatorInterlockStopsScan()
    {
        var svc = new FocusSearchService();
        var offline = svc.AnalyzeOfflineSequence([
            new FocusFrameInput(0, PrecomputedSharpness: 10),
            new FocusFrameInput(1, PrecomputedSharpness: 80),
            new FocusFrameInput(2, PrecomputedSharpness: 15)
        ]);
        Assert.Equal(0, offline.DeviceCallCount);
        Assert.Equal("OK", offline.Decision);

        var sim = new FakeFocusSimulator(tripAfterCalls: 2);
        var scan = svc.RunSimulatorScan([0, 1, 2, 3, 4], sim);
        Assert.Equal("REVIEW", scan.Decision);
        Assert.Equal("interlock-tripped", scan.Reason);
        Assert.Equal(2, scan.DeviceCallCount);
        Assert.Equal(2, sim.CallsMade);
    }

    private sealed class FakeFocusSimulator(int tripAfterCalls) : IFocusActuatorSimulator
    {
        public int CallsMade { get; private set; }
        public bool IsInterlockHealthy => CallsMade < tripAfterCalls;

        public FocusFrameInput CaptureAt(double position)
        {
            CallsMade++;
            return new FocusFrameInput(position, PrecomputedSharpness: 100 - Math.Abs(position - 2) * 20);
        }
    }
}
