namespace VisionStudio.AI.Workflow;

public sealed record SampleImageInput(
    string SampleId,
    string ExpectedDisposition,
    byte[]? ImageBytes = null,
    string? FilePath = null,
    bool HasDepthChannel = false);

public interface ISampleImageQualityAnalyzer
{
    Task<ImageQualityReport> AnalyzeAsync(
        IReadOnlyList<SampleImageInput> samples,
        CancellationToken ct = default);
}

/// <summary>
/// 轻量兜底图像质量分析器（无 OpenCV 字节输入时使用）。
/// </summary>
public sealed class NullSampleImageQualityAnalyzer : ISampleImageQualityAnalyzer
{
    public Task<ImageQualityReport> AnalyzeAsync(
        IReadOnlyList<SampleImageInput> samples,
        CancellationToken ct = default)
    {
        return Task.FromResult(new ImageQualityReport(
            AnalyzedCount: samples.Count,
            AverageBrightness: 0,
            AverageContrast: 0,
            AverageSharpness: 0,
            MaxOverexposedRatio: 0,
            MaxUnderexposedRatio: 0,
            QualityGrade: "NotAnalyzed",
            Issues: ["未提供图像字节数据，跳过像素级图像质量分析。"],
            PreprocessingRecommendations: [],
            SampleMetrics: []));
    }
}
