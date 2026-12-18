using System.Text.Json.Serialization;

namespace VisionStudio.Algorithms.Contracts;

public static class AlgorithmPackageIds
{
    public const string OpenCv = "opencv";
    public const string JlVision = "jlvision";
    public const string Onnx = "onnx";
    public const string Ocr = "ocr";
    public const string ThreeD = "threed";
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlgorithmLicenseTier
{
    OpenSource = 0,
    Standard = 1,
    Commercial = 2,
    Enterprise = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlgorithmPackageState
{
    Loaded = 0,
    DisabledByConfig = 1,
    Unlicensed = 2,
    PlatformUnsupported = 3,
    MissingAssembly = 4,
    NativeLoadFailed = 5
}

public sealed record AlgorithmPackageDescriptor(
    string Id,
    string DisplayName,
    string Version,
    AlgorithmLicenseTier Tier,
    bool RequiresCommercialLicense,
    IReadOnlyList<string> SupportedPlatforms,
    string Description);

public sealed record AlgorithmPackageStatus(
    string Id,
    string DisplayName,
    string Version,
    AlgorithmLicenseTier Tier,
    bool RequiresCommercialLicense,
    AlgorithmPackageState State,
    bool Licensed,
    string? LicenseError,
    string? NativeVersion,
    string? LoadError,
    string? AssemblyPath);

public interface IVisionAlgorithmPackage
{
    AlgorithmPackageDescriptor Descriptor { get; }
    void RegisterBackends(AlgorithmPackageRegistry registry);
    string ProbeNativeRuntime();
}

public sealed class AlgorithmPackageOptions
{
    public bool EnforceCommercialLicense { get; set; }
    public string? LicenseFilePath { get; set; }
    public string? TrustedLicenseThumbprint { get; set; }
    public string? AlgorithmsRoot { get; set; }
    public HashSet<string> DisabledPackages { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RequiredPackages { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
