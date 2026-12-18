using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv;

public sealed class OpenCvAlgorithmPackage : IVisionAlgorithmPackage, IOpenCvAlgorithmBackend
{
    public AlgorithmPackageDescriptor Descriptor { get; } = new(
        Id: AlgorithmPackageIds.OpenCv,
        DisplayName: "VisionStudio OpenCV Algorithms",
        Version: "0.63.0",
        Tier: AlgorithmLicenseTier.OpenSource,
        RequiresCommercialLicense: false,
        SupportedPlatforms: ["*"],
        Description: "Cross-platform OpenCV traditional vision, geometry fitting, metrology, defect and calibration algorithms.");

    public void RegisterBackends(AlgorithmPackageRegistry registry) =>
        registry.SetBackend<IOpenCvAlgorithmBackend>(AlgorithmPackageIds.OpenCv, this);

    public string ProbeNativeRuntime() => GetVersionString();

    public string GetVersionString() =>
        Cv2.GetVersionString() ?? throw new InvalidOperationException("OpenCV returned no native version.");
}
