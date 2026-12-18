using JLVisionLib;
using OpenCvSharp;

namespace VisionStudio.Algorithms.JLVision;

public sealed class JlVisionAlgorithmPackage : IVisionAlgorithmPackage, IJlVisionRuntimeBackend, IJlVisionImageOps, IMatchingAutoTuneBackend
{
    public AlgorithmPackageDescriptor Descriptor { get; } = new(
        Id: AlgorithmPackageIds.JlVision,
        DisplayName: "VisionStudio JLVision Commercial Algorithms",
        Version: "0.63.0",
        Tier: AlgorithmLicenseTier.Commercial,
        RequiresCommercialLicense: true,
        SupportedPlatforms: ["win-x64"],
        Description: "Commercial Windows x64 JLVision native operators, subpixel metrology, shape matching and world-plane calibration.");

    public void RegisterBackends(AlgorithmPackageRegistry registry)
    {
        registry.SetBackend<IJlVisionRuntimeBackend>(AlgorithmPackageIds.JlVision, this);
        registry.SetBackend<IJlVisionImageOps>(AlgorithmPackageIds.JlVision, this);
        registry.SetBackend<IMatchingAutoTuneBackend>(AlgorithmPackageIds.JlVision, this);
    }

    public string NativeLibraryVersion => MatchingAutoTune.NativeLibraryVersion;

    public MatchingAutoTuneRecommendation DetermineShape(byte[] templatePngBytes, MatchingAutoTuneRequest request)
    {
        using var mat = Cv2.ImDecode(templatePngBytes, ImreadModes.Grayscale);
        if (mat.Empty()) throw new InvalidOperationException("Template bytes could not be decoded as grayscale image.");
        return MatchingAutoTune.DetermineShape(mat, request);
    }

    public MatchingAutoTuneRecommendation DetermineNcc(byte[] templatePngBytes, MatchingAutoTuneRequest request)
    {
        using var mat = Cv2.ImDecode(templatePngBytes, ImreadModes.Grayscale);
        if (mat.Empty()) throw new InvalidOperationException("Template bytes could not be decoded as grayscale image.");
        return MatchingAutoTune.DetermineNcc(mat, request);
    }

    public string ProbeNativeRuntime() => GetSystemVersion();

    public string GetSystemVersion()
    {
        using var version = JLVisionExtendedOperators.Tuples(317, "get_system", 1, new JlTuple("version"))[0];
        return version[0].S;
    }

    public void ClearModelCache() => JLVisionModelCache.Clear();

    public void CvtColor(object sourceMat, object targetMat, int conversionCode) =>
        JLVisionOperators.CvtColor((Mat)sourceMat, (Mat)targetMat, (ColorConversionCodes)conversionCode);

    public double Threshold(object sourceMat, object targetMat, double threshold, double maxValue, int thresholdType) =>
        JLVisionOperators.Threshold((Mat)sourceMat, (Mat)targetMat, threshold, maxValue, (ThresholdTypes)thresholdType);

    public void BitwiseNot(object sourceMat, object targetMat) =>
        JLVisionOperators.BitwiseNot((Mat)sourceMat, (Mat)targetMat);

    public void GaussianBlur(object sourceMat, object targetMat, int kernelWidth, int kernelHeight, double sigmaX, double sigmaY) =>
        JLVisionOperators.GaussianBlur((Mat)sourceMat, (Mat)targetMat, new Size(kernelWidth, kernelHeight), sigmaX, sigmaY);

    public void MedianBlur(object sourceMat, object targetMat, int kernel) =>
        JLVisionOperators.MedianBlur((Mat)sourceMat, (Mat)targetMat, kernel);

    public void WarpAffine(object sourceMat, object targetMat, object matrix, int width, int height, int interpolation, int borderMode) =>
        JLVisionOperators.WarpAffine((Mat)sourceMat, (Mat)targetMat, (Mat)matrix, new Size(width, height), (InterpolationFlags)interpolation, (BorderTypes)borderMode, Scalar.All(0));

    public float[] ApplyGainOffset(float[] values, int width, int height, double gain, double offset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var mat = new Mat(height, width, MatType.CV_32FC1);
        mat.SetArray(values);
        using var image = JLVisionImages.FromMat(mat);
        using var scaled = image.ScaleImage(gain, offset);
        using var outMat = JLVisionImages.ToMat(scaled);
        outMat.GetArray(out float[] result);
        return result;
    }

    public (double CenterX, double CenterY, double Width, double Height, double AngleDeg) FitEllipse(IReadOnlyList<(float X, float Y)> points)
    {
        var rect = JLVisionOperators.FitEllipse(points.Select(p => new Point2f(p.X, p.Y)));
        return (rect.Center.X, rect.Center.Y, rect.Size.Width, rect.Size.Height, rect.Angle);
    }
}
