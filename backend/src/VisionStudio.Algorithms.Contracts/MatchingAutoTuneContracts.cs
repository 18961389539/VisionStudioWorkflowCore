namespace VisionStudio.Algorithms;

public enum MatchingAutoTuneProfile
{
    Balanced,
    Speed,
    Accuracy
}

public sealed record MatchingAutoTuneRequest(
    double AngleStartDeg = -180,
    double AngleRangeDeg = 360,
    double ScaleTolerancePercent = 0,
    string Metric = "use_polarity",
    int MinContrast = 5,
    int CurrentNumLevels = 0,
    double CurrentAngleStepDeg = 1,
    MatchingAutoTuneProfile Profile = MatchingAutoTuneProfile.Balanced,
    string? LockedParameters = null,
    string? Parameters = null);

public sealed record MatchingAutoTuneWarning(string Code, string Message);

public sealed record MatchingModelInspect(
    int Levels,
    int ModelPointCount,
    double CoverageRatio,
    double MeanGradient,
    string Quality,
    string? Note,
    IReadOnlyList<MatchingAutoTuneWarning> Warnings);

public sealed record MatchingAutoTuneRecommendation(
    int PyramidLevels,
    double AngleStepDeg,
    int? Contrast,
    int MinContrast,
    string Optimization,
    IReadOnlyDictionary<string, string> Raw,
    IReadOnlyList<string> IgnoredParameters,
    MatchingModelInspect Inspect,
    IReadOnlyList<MatchingAutoTuneWarning> Warnings)
{
    public Dictionary<string, object?> ToNodeParameters() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["parameterSource"] = "auto",
        ["pyramidLevels"] = PyramidLevels,
        ["angleStepDeg"] = Math.Round(AngleStepDeg, 3),
        ["minContrast"] = MinContrast
    };
}

public static class MatchingAutoTuneContract
{
    public const string Version = "auto-v1";
    public const int MinTemplateSize = 16;
}

public interface IMatchingAutoTuneBackend
{
    string NativeLibraryVersion { get; }
    MatchingAutoTuneRecommendation DetermineShape(byte[] templatePngBytes, MatchingAutoTuneRequest request);
    MatchingAutoTuneRecommendation DetermineNcc(byte[] templatePngBytes, MatchingAutoTuneRequest request);
}
