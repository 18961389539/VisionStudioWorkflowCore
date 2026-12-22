using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// image.warpAffine 的 OpenCV 仿射重采样算法层（支持分块与边界模式）。
/// 节点执行器只负责参数校验、变换求逆、有效区域与输出装配。
/// </summary>
internal static class AlignmentRegionNodeAlgorithms
{
    internal sealed record WarpAffineResult(Mat Image, int TileCount);

    internal static WarpAffineResult WarpAffineOpenCv(
        Mat source,
        VisionTransform2D transform,
        int width,
        int height,
        string interpolation,
        BorderTypes borderType,
        double borderValue,
        int tileSize,
        CancellationToken cancellationToken)
    {
        var cvInter = interpolation switch
        {
            "nearest" => InterpolationFlags.Nearest,
            "cubic" => InterpolationFlags.Cubic,
            "lanczos" => InterpolationFlags.Lanczos4,
            _ => InterpolationFlags.Linear
        };
        var warpedMat = new Mat(height, width, source.Type(), Scalar.All(borderValue));
        var tileCount = 1;
        try
        {
            if (tileSize > 0 && (width > tileSize || height > tileSize))
            {
                tileCount = 0;
                for (var ty = 0; ty < height; ty += tileSize)
                {
                    var th = Math.Min(tileSize, height - ty);
                    for (var tx = 0; tx < width; tx += tileSize)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var tw = Math.Min(tileSize, width - tx);
                        using var tileMat = new Mat(2, 3, MatType.CV_64FC1);
                        tileMat.Set(0, 0, transform.H00); tileMat.Set(0, 1, transform.H01); tileMat.Set(0, 2, transform.H02 - tx);
                        tileMat.Set(1, 0, transform.H10); tileMat.Set(1, 1, transform.H11); tileMat.Set(1, 2, transform.H12 - ty);
                        using var dstView = new Mat(warpedMat, new Rect(tx, ty, tw, th));
                        Cv2.WarpAffine(source, dstView, tileMat, new Size(tw, th), cvInter, borderType, Scalar.All(borderValue));
                        tileCount++;
                    }
                }
            }
            else
            {
                using var m = new Mat(2, 3, MatType.CV_64FC1);
                m.Set(0, 0, transform.H00); m.Set(0, 1, transform.H01); m.Set(0, 2, transform.H02);
                m.Set(1, 0, transform.H10); m.Set(1, 1, transform.H11); m.Set(1, 2, transform.H12);
                Cv2.WarpAffine(source, warpedMat, m, new Size(width, height), cvInter, borderType, Scalar.All(borderValue));
            }
            return new WarpAffineResult(warpedMat, tileCount);
        }
        catch
        {
            warpedMat.Dispose();
            throw;
        }
    }
}
