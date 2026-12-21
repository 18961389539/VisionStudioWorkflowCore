// 2026-11-25 从 Engine/Nodes/ContourNodes.cs 的 ContourNodesHelper 抽到算法层。
//
// 为什么单独成类：模板匹配（JLVisionMatching.Orchestration / .Training）与轮廓族节点
// 都要把掩膜/模板二值化，语义完全一致（auto=Otsu、fixed=固定阈值、direct=非零即前景）。
// 此前它挂在 ContourNodesHelper 上，使算法实现为了一个 30 行函数反向依赖节点目录。

using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class BinarizationOps
{
    /// <summary>
    /// 二值化：auto/otsu（前景=亮，invert 时取反）、fixed（固定阈值）、direct（非零像素即前景）。
    /// 返回调用方负责释放的 Mat；autoGray 记录是否发生了颜色→灰度转换（供 summary）。
    /// </summary>
    public static Mat Binarize(
        Mat source,
        string mode,
        double threshold,
        bool invert,
        out bool autoGray,
        out string effectiveMode,
        CancellationToken cancellationToken = default,
        int adaptiveBlockSize = 15,
        double adaptiveC = 5)
    {
        cancellationToken.ThrowIfCancellationRequested();
        mode = mode.Trim().ToLowerInvariant();
        if (mode is not ("auto" or "otsu" or "fixed" or "adaptive" or "direct"))
            throw new InvalidOperationException("Contour binarization must be auto, fixed, adaptive or direct.");
        if (mode == "fixed" && (!double.IsFinite(threshold) || threshold is < 0 or > 255))
            throw new InvalidOperationException("Fixed contour threshold must be finite in 0..255.");
        if (mode == "adaptive")
        {
            if (adaptiveBlockSize < 3 || adaptiveBlockSize > 255 || (adaptiveBlockSize & 1) == 0)
                throw new InvalidOperationException("Adaptive threshold block size must be an odd integer in 3..255.");
            if (!double.IsFinite(adaptiveC))
                throw new InvalidOperationException("Adaptive threshold constant C must be finite.");
        }
        effectiveMode = mode is "auto" or "otsu" ? "otsu" : mode;
        var gray = PreprocessImageHelpers.ToGray8(source, out autoGray, out var owned);
        try
        {
            return ImageTransformOutput.Create(binary =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mode is "auto" or "otsu")
                {
                    if (AlgorithmPackageRegistry.Default.TryGetBackend<IJlVisionImageOps>(AlgorithmPackageIds.JlVision, out var jl))
                    {
                        jl!.Threshold(gray, binary, 0, 255, (int)(ThresholdTypes.Binary | ThresholdTypes.Otsu));
                        if (invert) jl.BitwiseNot(binary, binary);
                    }
                    else
                    {
                        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                        if (invert) Cv2.BitwiseNot(binary, binary);
                    }
                }
                else if (mode == "adaptive")
                {
                    Cv2.AdaptiveThreshold(
                        gray,
                        binary,
                        255,
                        AdaptiveThresholdTypes.GaussianC,
                        invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary,
                        adaptiveBlockSize,
                        adaptiveC);
                }
                else
                {
                    var tType = (int)(invert ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary);
                    if (AlgorithmPackageRegistry.Default.TryGetBackend<IJlVisionImageOps>(AlgorithmPackageIds.JlVision, out var jl))
                        jl!.Threshold(gray, binary, mode == "fixed" ? threshold : 0, 255, tType);
                    else
                        Cv2.Threshold(gray, binary, mode == "fixed" ? threshold : 0, 255, (ThresholdTypes)tType);
                }
                cancellationToken.ThrowIfCancellationRequested();
            });
        }
        finally
        {
            owned?.Dispose();
        }
    }
}
