using OpenCvSharp;
using VisionStudio.AI.Workflow;

namespace VisionStudio.Api.AI;

/// <summary>
/// 基于 OpenCV 的样本图像质量分析器：
/// 评估亮度、对比度、清晰度（Laplacian 方差）、过曝/欠曝比例与噪声水平，
/// 为算法推荐与预处理节点配置提供依据。
/// </summary>
public sealed class OpenCvSampleImageQualityAnalyzer : ISampleImageQualityAnalyzer
{
    public Task<ImageQualityReport> AnalyzeAsync(
        IReadOnlyList<SampleImageInput> samples,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var metrics = new List<SampleImageQualityMetrics>(samples.Count);

        foreach (var sample in samples)
        {
            ct.ThrowIfCancellationRequested();
            using var mat = LoadGrayMat(sample);
            if (mat is null || mat.Empty()) continue;

            Cv2.MeanStdDev(mat, out var meanScalar, out var stdScalar);
            var brightness = meanScalar.Val0;
            var contrast = stdScalar.Val0;

            using var lap = new Mat();
            Cv2.Laplacian(mat, lap, MatType.CV_64F);
            Cv2.MeanStdDev(lap, out _, out var lapStd);
            var sharpness = lapStd.Val0 * lapStd.Val0;

            var totalPixels = Math.Max(1, mat.Rows * mat.Cols);
            using var overMask = new Mat();
            using var underMask = new Mat();
            Cv2.Compare(mat, new Scalar(250), overMask, CmpTypes.GE);
            Cv2.Compare(mat, new Scalar(5), underMask, CmpTypes.LE);
            var overRatio = (double)Cv2.CountNonZero(overMask) / totalPixels;
            var underRatio = (double)Cv2.CountNonZero(underMask) / totalPixels;

            using var blurred = new Mat();
            using var diff = new Mat();
            Cv2.GaussianBlur(mat, blurred, new Size(3, 3), 0);
            Cv2.Absdiff(mat, blurred, diff);
            Cv2.MeanStdDev(diff, out var noiseMean, out _);

            metrics.Add(new SampleImageQualityMetrics(
                SampleId: sample.SampleId,
                Width: mat.Cols,
                Height: mat.Rows,
                MeanBrightness: Math.Round(brightness, 2),
                ContrastStdDev: Math.Round(contrast, 2),
                SharpnessLaplacian: Math.Round(sharpness, 2),
                OverexposedRatio: Math.Round(overRatio, 4),
                UnderexposedRatio: Math.Round(underRatio, 4),
                EstimatedNoise: Math.Round(noiseMean.Val0, 2),
                HasDepthChannel: sample.HasDepthChannel));
        }

        if (metrics.Count == 0)
        {
            return Task.FromResult(new ImageQualityReport(
                AnalyzedCount: 0,
                AverageBrightness: 0,
                AverageContrast: 0,
                AverageSharpness: 0,
                MaxOverexposedRatio: 0,
                MaxUnderexposedRatio: 0,
                QualityGrade: "NotAnalyzed",
                Issues: ["样本未包含可解码的图像文件或字节流。"],
                PreprocessingRecommendations: [],
                SampleMetrics: []));
        }

        var avgBrightness = Math.Round(metrics.Average(m => m.MeanBrightness), 2);
        var avgContrast = Math.Round(metrics.Average(m => m.ContrastStdDev), 2);
        var avgSharpness = Math.Round(metrics.Average(m => m.SharpnessLaplacian), 2);
        var maxOver = Math.Round(metrics.Max(m => m.OverexposedRatio), 4);
        var maxUnder = Math.Round(metrics.Max(m => m.UnderexposedRatio), 4);
        var avgNoise = metrics.Average(m => m.EstimatedNoise);

        var issues = new List<string>();
        var recs = new List<string>();

        if (avgBrightness < 55)
        {
            issues.Add($"平均亮度偏低 ({avgBrightness:0.#}/255)");
            recs.Add("建议增加曝光/光源亮度，或在工作流前置图像增强节点。");
        }
        else if (avgBrightness > 215)
        {
            issues.Add($"平均亮度偏高 ({avgBrightness:0.#}/255)");
            recs.Add("建议降低曝光时间或光源功率，避免细节饱和。");
        }

        if (avgContrast < 22)
        {
            issues.Add($"整体对比度偏低 (StdDev={avgContrast:0.#})");
            recs.Add("建议启用局部对比度增强（CLAHE/直方图均衡）并放宽边缘/二值化梯度阈值。");
        }

        if (avgSharpness < 45)
        {
            issues.Add($"图像清晰度偏低 (Laplacian方差={avgSharpness:0.#})");
            recs.Add("建议核查镜头对焦与运动拖影，可前置轻量锐化或采用鲁棒圆/模板匹配。");
        }

        if (maxOver > 0.08)
        {
            issues.Add($"局部过曝反光占比过高 ({maxOver:P1})");
            recs.Add("塑料/金属高反光区域建议降低光源入射角或使用偏振镜，算法侧避免纯高亮阈值。");
        }

        if (maxUnder > 0.25)
        {
            issues.Add($"欠曝暗区占比过高 ({maxUnder:P1})");
            recs.Add("暗区细节丢失较多，建议补充背光或同轴光。");
        }

        if (avgNoise > 8.0)
        {
            issues.Add($"图像噪声较高 (高频残差={avgNoise:0.#})");
            recs.Add("建议前置高斯/中值滤波降噪（sigma=1.0~1.5）。");
        }

        var grade = issues.Count == 0
            ? "Good"
            : issues.Count <= 2 ? "Fair" : "Poor";

        return Task.FromResult(new ImageQualityReport(
            AnalyzedCount: metrics.Count,
            AverageBrightness: avgBrightness,
            AverageContrast: avgContrast,
            AverageSharpness: avgSharpness,
            MaxOverexposedRatio: maxOver,
            MaxUnderexposedRatio: maxUnder,
            QualityGrade: grade,
            Issues: issues,
            PreprocessingRecommendations: recs,
            SampleMetrics: metrics));
    }

    private static Mat? LoadGrayMat(SampleImageInput sample)
    {
        if (sample.ImageBytes is { Length: > 0 })
            return Cv2.ImDecode(sample.ImageBytes, ImreadModes.Grayscale);
        if (!string.IsNullOrWhiteSpace(sample.FilePath) && File.Exists(sample.FilePath))
            return Cv2.ImRead(sample.FilePath, ImreadModes.Grayscale);
        return null;
    }
}
