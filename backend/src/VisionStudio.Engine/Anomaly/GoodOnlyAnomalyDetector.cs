namespace VisionStudio.Engine.Anomaly;

public sealed record AnomalyDetectorOptions(
    int PatchSize = 8,
    int Stride = 8,
    int MaxMemoryDescriptors = 20000,
    double ThresholdFactor = 1.5d);

/// <summary>单张图像异常检测结果：整图异常分、逐像素热力图、越阈值 patch 数。</summary>
public sealed record AnomalyScoreResult(
    int Width,
    int Height,
    double Score,
    double Threshold,
    double[] Heatmap,
    int AnomalousPatchCount);

/// <summary>
/// 只用良品图建模的异常检测基线（PatchCore 风格）：
/// - Fit：把每张良品图切成 patch，提取轻量描述子（灰度均值/标准差/横向·纵向·总梯度），建立“正常 patch 记忆库”；
/// - Score：对检测图每个 patch 求到记忆库的最近邻距离，作为该区域异常度，聚合为整图分数与热力图。
///
/// 说明：这里是 **CPU + 手工特征** 基线，接口与 PatchCore/EfficientAD/PaDiM/FastFlow 一致；
/// 深度学习版本只需把 <see cref="Describe"/> 换成 ONNX 主干特征输出（ResNet 等）即可对齐论文精度，
/// 无需改动训练/打分/热力图逻辑。无需 GPU，适合缺少不良样本的小型自动化产线先跑通。
/// </summary>
public sealed class GoodOnlyAnomalyDetector
{
    private readonly AnomalyDetectorOptions _options;
    private readonly List<float[]> _memory = new();
    private double _threshold;

    public GoodOnlyAnomalyDetector(AnomalyDetectorOptions? options = null)
    {
        _options = options ?? new AnomalyDetectorOptions();
        if (_options.PatchSize < 2) throw new ArgumentOutOfRangeException(nameof(options), "PatchSize must be >= 2.");
        if (_options.Stride < 1) throw new ArgumentOutOfRangeException(nameof(options), "Stride must be >= 1.");
        if (_options.MaxMemoryDescriptors < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxMemoryDescriptors must be >= 1.");
    }

    public int MemoryDescriptorCount => _memory.Count;

    public double Threshold => _threshold;

    public bool IsFitted => _memory.Count > 0;

    /// <summary>用一组良品图（灰度 float[]，取值 0..255）建立正常 patch 记忆库并校准阈值。</summary>
    public void Fit(IReadOnlyList<(float[] Pixels, int Width, int Height)> goodImages)
    {
        ArgumentNullException.ThrowIfNull(goodImages);
        if (goodImages.Count == 0) throw new InvalidOperationException("At least one good image is required.");
        _memory.Clear();

        foreach (var image in goodImages)
            foreach (var (_, descriptor) in EnumeratePatches(image.Pixels, image.Width, image.Height))
                _memory.Add(descriptor);

        if (_memory.Count == 0)
            throw new InvalidOperationException("No patches could be extracted; images may be smaller than the patch size.");

        if (_memory.Count > _options.MaxMemoryDescriptors)
        {
            var step = (int)Math.Ceiling(_memory.Count / (double)_options.MaxMemoryDescriptors);
            var reduced = new List<float[]>(_options.MaxMemoryDescriptors);
            for (var i = 0; i < _memory.Count; i += step) reduced.Add(_memory[i]);
            _memory.Clear();
            _memory.AddRange(reduced);
        }

        // 用良品自身打分（留一近似）得到一个“正常最大异常度”，作为阈值基线。
        var calibration = 0d;
        foreach (var image in goodImages)
            calibration = Math.Max(calibration, ScoreInternal(image.Pixels, image.Width, image.Height, double.PositiveInfinity).Score);
        _threshold = Math.Max(0.05d, calibration * _options.ThresholdFactor);
    }

    /// <summary>对一张检测图打分；阈值来自 Fit 校准，可用 <paramref name="threshold"/> 覆盖。</summary>
    public AnomalyScoreResult Score(float[] pixels, int width, int height, double? threshold = null)
    {
        if (!IsFitted) throw new InvalidOperationException("Detector is not fitted; call Fit with good images first.");
        return ScoreInternal(pixels, width, height, threshold ?? _threshold);
    }

    private AnomalyScoreResult ScoreInternal(float[] pixels, int width, int height, double threshold)
    {
        var heatmap = new double[width * height];
        var maxScore = 0d;
        var anomalyPatches = 0;
        foreach (var (rect, descriptor) in EnumeratePatches(pixels, width, height))
        {
            var distance = NearestDistance(descriptor);
            if (distance > threshold) anomalyPatches++;
            if (distance > maxScore) maxScore = distance;
            for (var y = rect.Y; y < rect.Y + rect.Patch; y++)
            for (var x = rect.X; x < rect.X + rect.Patch; x++)
            {
                var index = y * width + x;
                if (distance > heatmap[index]) heatmap[index] = distance;
            }
        }
        return new AnomalyScoreResult(width, height, Math.Round(maxScore, 6), Math.Round(threshold, 6), heatmap, anomalyPatches);
    }

    private double NearestDistance(float[] descriptor)
    {
        var best = double.PositiveInfinity;
        foreach (var candidate in _memory)
        {
            double sum = 0;
            for (var i = 0; i < descriptor.Length; i++)
            {
                var diff = descriptor[i] - candidate[i];
                sum += diff * diff;
            }
            if (sum < best) best = sum;
            if (best <= 0) return 0;
        }
        return Math.Sqrt(best);
    }

    private IEnumerable<(PatchRect Rect, float[] Descriptor)> EnumeratePatches(float[] pixels, int width, int height)
    {
        var patch = _options.PatchSize;
        var stride = _options.Stride;
        if (width < patch || height < patch) yield break;
        for (var y = 0; y + patch <= height; y += stride)
        for (var x = 0; x + patch <= width; x += stride)
            yield return (new PatchRect(x, y, patch), Describe(pixels, width, height, x, y, patch));
    }

    /// <summary>轻量 patch 描述子：均值、标准差、横向/纵向/总梯度（均归一化到 0..1 量级）。</summary>
    private static float[] Describe(float[] pixels, int width, int height, int originX, int originY, int patch)
    {
        double sum = 0, sumSq = 0, gx = 0, gy = 0, gmag = 0;
        for (var dy = 0; dy < patch; dy++)
        for (var dx = 0; dx < patch; dx++)
        {
            var x = originX + dx;
            var y = originY + dy;
            var value = pixels[y * width + x];
            sum += value;
            sumSq += value * value;
            var right = pixels[y * width + Math.Min(width - 1, x + 1)];
            var down = pixels[Math.Min(height - 1, y + 1) * width + x];
            var ddx = Math.Abs(right - value);
            var ddy = Math.Abs(down - value);
            gx += ddx;
            gy += ddy;
            gmag += Math.Sqrt(ddx * ddx + ddy * ddy);
        }
        var count = patch * patch;
        var mean = sum / count;
        var variance = Math.Max(0, sumSq / count - mean * mean);
        var std = Math.Sqrt(variance);
        return
        [
            (float)(mean / 255d),
            (float)(std / 255d),
            (float)(gx / count / 255d),
            (float)(gy / count / 255d),
            (float)(gmag / count / 255d)
        ];
    }

    private readonly record struct PatchRect(int X, int Y, int Patch);
}