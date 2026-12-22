using OpenCvSharp;

namespace VisionStudio.Api.Devices;

public sealed record FocusFrameInput(
    double? FocusPosition,
    Mat? Image = null,
    double? PrecomputedSharpness = null,
    double? NoiseSigma = null,
    double? SaturationRatio = null);

public sealed record FocusCurvePoint(
    double Position,
    double Sharpness,
    double NoiseSigma,
    double SaturationRatio);

public sealed record FocusSearchResult(
    double BestPosition,
    double PeakSharpness,
    double PeakWidth,
    double SecondaryPeakMargin,
    double Confidence,
    string Decision,
    string Reason,
    int DeviceCallCount,
    IReadOnlyList<FocusCurvePoint> Curve);

public interface IFocusActuatorSimulator
{
    bool IsInterlockHealthy { get; }
    FocusFrameInput CaptureAt(double position);
}

public sealed class FocusSearchService
{
    public FocusSearchResult AnalyzeOfflineSequence(
        IReadOnlyList<FocusFrameInput> frames,
        Rect? roi = null,
        double minFlatContrast = 1e-3,
        double minSecondaryMarginRatio = 0.15)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count < 3)
            return ReviewResult("insufficient-frames", 0, []);

        if (frames.Any(f => !f.FocusPosition.HasValue || !double.IsFinite(f.FocusPosition.Value)))
            return ReviewResult("missing-focus-position", 0, []);

        var curve = new List<FocusCurvePoint>(frames.Count);
        foreach (var f in frames.OrderBy(f => f.FocusPosition!.Value))
        {
            var (sharp, noise, sat) = EvaluateFrame(f, roi);
            curve.Add(new FocusCurvePoint(f.FocusPosition!.Value, sharp, noise, sat));
        }

        return EvaluateCurve(curve, deviceCallCount: 0, minFlatContrast, minSecondaryMarginRatio);
    }

    public FocusSearchResult RunSimulatorScan(
        IReadOnlyList<double> coarsePositions,
        IFocusActuatorSimulator simulator,
        Rect? roi = null,
        double minFlatContrast = 1e-3,
        double minSecondaryMarginRatio = 0.15,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(coarsePositions);
        ArgumentNullException.ThrowIfNull(simulator);

        var curve = new List<FocusCurvePoint>();
        var deviceCalls = 0;

        foreach (var pos in coarsePositions.OrderBy(p => p))
        {
            if (cancellationToken.IsCancellationRequested || !simulator.IsInterlockHealthy)
            {
                return ReviewResult(
                    cancellationToken.IsCancellationRequested ? "scan-cancelled" : "interlock-tripped",
                    deviceCalls,
                    curve);
            }

            var frame = simulator.CaptureAt(pos);
            deviceCalls++;
            var (sharp, noise, sat) = EvaluateFrame(frame, roi);
            curve.Add(new FocusCurvePoint(pos, sharp, noise, sat));
        }

        return EvaluateCurve(curve, deviceCalls, minFlatContrast, minSecondaryMarginRatio);
    }

    private static FocusSearchResult EvaluateCurve(
        List<FocusCurvePoint> curve,
        int deviceCallCount,
        double minFlatContrast,
        double minSecondaryMarginRatio)
    {
        var maxSharp = curve.Max(p => p.Sharpness);
        var minSharp = curve.Min(p => p.Sharpness);
        if (maxSharp < minFlatContrast || (maxSharp - minSharp) < minFlatContrast * 0.5)
            return ReviewResult("flat-or-constant-image", deviceCallCount, curve);

        var bestIdx = 0;
        for (var i = 1; i < curve.Count; i++)
        {
            if (curve[i].Sharpness > curve[bestIdx].Sharpness) bestIdx = i;
        }

        // Detect local peaks for bimodal ambiguity check
        var localPeaks = new List<int>();
        for (var i = 0; i < curve.Count; i++)
        {
            var leftOk = i == 0 || curve[i].Sharpness >= curve[i - 1].Sharpness;
            var rightOk = i == curve.Count - 1 || curve[i].Sharpness >= curve[i + 1].Sharpness;
            if (leftOk && rightOk && curve[i].Sharpness > minSharp + (maxSharp - minSharp) * 0.25)
                localPeaks.Add(i);
        }

        var secondaryMargin = 1.0;
        if (localPeaks.Count > 1)
        {
            var sortedPeaks = localPeaks.Select(idx => curve[idx].Sharpness).OrderByDescending(s => s).ToArray();
            secondaryMargin = (sortedPeaks[0] - sortedPeaks[1]) / Math.Max(1e-9, sortedPeaks[0]);
            if (secondaryMargin < minSecondaryMarginRatio)
            {
                return new FocusSearchResult(
                    BestPosition: curve[bestIdx].Position,
                    PeakSharpness: maxSharp,
                    PeakWidth: EstimateFwhm(curve, bestIdx),
                    SecondaryPeakMargin: secondaryMargin,
                    Confidence: secondaryMargin,
                    Decision: "REVIEW",
                    Reason: "bimodal-ambiguous-peaks",
                    DeviceCallCount: deviceCallCount,
                    Curve: curve);
            }
        }

        var fwhm = EstimateFwhm(curve, bestIdx);
        return new FocusSearchResult(
            BestPosition: curve[bestIdx].Position,
            PeakSharpness: maxSharp,
            PeakWidth: fwhm,
            SecondaryPeakMargin: secondaryMargin,
            Confidence: Math.Clamp(secondaryMargin, 0.0, 1.0),
            Decision: "OK",
            Reason: "ok",
            DeviceCallCount: deviceCallCount,
            Curve: curve);
    }

    private static double EstimateFwhm(List<FocusCurvePoint> curve, int peakIdx)
    {
        var halfMax = curve[peakIdx].Sharpness * 0.5;
        var leftPos = curve[0].Position;
        for (var i = peakIdx; i >= 0; i--)
        {
            if (curve[i].Sharpness <= halfMax) { leftPos = curve[i].Position; break; }
        }
        var rightPos = curve[^1].Position;
        for (var i = peakIdx; i < curve.Count; i++)
        {
            if (curve[i].Sharpness <= halfMax) { rightPos = curve[i].Position; break; }
        }
        return Math.Max(0.0, rightPos - leftPos);
    }

    private static (double Sharpness, double NoiseSigma, double SaturationRatio) EvaluateFrame(FocusFrameInput f, Rect? roi)
    {
        if (f.PrecomputedSharpness.HasValue)
            return (f.PrecomputedSharpness.Value, f.NoiseSigma ?? 0.0, f.SaturationRatio ?? 0.0);

        if (f.Image is null || f.Image.Empty())
            return (0.0, 0.0, 0.0);

        using var cropped = roi.HasValue ? new Mat(f.Image, roi.Value) : f.Image.Clone();
        using var gray = new Mat();
        if (cropped.Channels() == 1) cropped.CopyTo(gray);
        else Cv2.CvtColor(cropped, gray, ColorConversionCodes.BGR2GRAY);

        using var lap = new Mat();
        Cv2.Laplacian(gray, lap, MatType.CV_64F);
        Cv2.MeanStdDev(lap, out _, out var lapStd);
        var sharpness = lapStd.Val0 * lapStd.Val0;

        using var satMask = new Mat();
        Cv2.Compare(gray, new Scalar(250), satMask, CmpTypes.GE);
        var satRatio = (double)Cv2.CountNonZero(satMask) / Math.Max(1, gray.Rows * gray.Cols);

        return (sharpness, f.NoiseSigma ?? 1.0, satRatio);
    }

    private static FocusSearchResult ReviewResult(string reason, int deviceCalls, IReadOnlyList<FocusCurvePoint> curve) =>
        new(0, 0, 0, 0, 0, "REVIEW", reason, deviceCalls, curve);
}
