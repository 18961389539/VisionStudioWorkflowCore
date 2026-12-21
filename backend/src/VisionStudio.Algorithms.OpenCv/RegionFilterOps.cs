using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

/// <summary>region.filter 的辅助统计：逐区域平均灰度（不引入节点内 Cv2 调用）。</summary>
internal static class RegionFilterOps
{
    public static double[] MeasureMeanGray(Mat gray8, VisionRegion region, CancellationToken cancellationToken)
    {
        if (gray8.Empty() || gray8.Type() != MatType.CV_8UC1)
            throw new InvalidOperationException("region.filter meanGray requires an 8-bit single-channel gray image.");
        if (gray8.Width != region.Width || gray8.Height != region.Height)
            throw new InvalidOperationException(
                $"region.filter image size mismatch: region={region.Width}x{region.Height}, image={gray8.Width}x{gray8.Height}.");
        var means = new double[region.Components.Count];
        var row = new byte[gray8.Width];
        for (var index = 0; index < region.Components.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var component = region.Components[index];
            long sum = 0; long count = 0;
            var loadedRow = -1;
            foreach (var run in component.Runs)
            {
                if (run.Row != loadedRow)
                {
                    Marshal.Copy(gray8.Ptr(run.Row), row, 0, gray8.Width);
                    loadedRow = run.Row;
                }
                for (var x = run.StartColumn; x <= run.EndColumn; x++) sum += row[x];
                count += run.EndColumn - run.StartColumn + 1L;
            }
            means[index] = count > 0 ? sum / (double)count : 0d;
        }
        return means;
    }
}
