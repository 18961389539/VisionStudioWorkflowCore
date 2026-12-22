using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Measurement;

public static class SkeletonWidthHelpers
{
    public static Mat BuildDistanceMap(byte[] bin, int w, int h)
    {
        using var mat = new Mat(h, w, MatType.CV_8UC1);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                mat.Set(y, x, bin[y * w + x]);
        var dist = new Mat();
        Cv2.DistanceTransform(mat, dist, DistanceTypes.L2, DistanceTransformMasks.Mask5);
        return dist;
    }
}
