using JLVisionLib;
using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

internal static partial class ContourThicknessMeasurement
{

    private static bool StaysInside(VisionPoint2D start, VisionPoint2D end, VisionPoint2D[] boundary,
        ref long remainingWork, CancellationToken cancellationToken)
    {
        var dx = end.X - start.X; var dy = end.Y - start.Y;
        var cuts = new List<double> { 0, 1 };
        for (var i = 0; i < boundary.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var a = boundary[i]; var b = boundary[(i + 1) % boundary.Length];
            var sx = b.X - a.X; var sy = b.Y - a.Y;
            var denominator = dx * sy - dy * sx;
            if (Math.Abs(denominator) < 1e-12) continue;
            var wx = a.X - start.X; var wy = a.Y - start.Y;
            var t = (wx * sy - wy * sx) / denominator;
            var u = (wx * dy - wy * dx) / denominator;
            if (t > 0 && t < 1 && u >= -1e-10 && u <= 1 + 1e-10) cuts.Add(t);
        }
        cuts.Sort();
        for (var i = 1; i < cuts.Count; i++)
        {
            if (cuts[i] - cuts[i - 1] <= 1e-10) continue;
            remainingWork -= boundary.Length;
            if (remainingWork < 0) return false;
            var fraction = (cuts[i] + cuts[i - 1]) / 2;
            var point = new VisionPoint2D(start.X + dx * fraction, start.Y + dy * fraction);
            var inside = false; var onBoundary = false;
            // JLVision 的最近点/交点坐标为单精度回传，数值误差可达 1e-5 px；
            // 贴边判定必须覆盖该误差，否则端点附近的微小缝隙会被误判为离开轮廓。
            const double boundaryTolerance = 1e-5;
            for (var j = 0; j < boundary.Length; j++)
            {
                if ((j & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var a = boundary[j]; var b = boundary[(j + 1) % boundary.Length];
                var sx = b.X - a.X; var sy = b.Y - a.Y;
                if (Math.Abs((point.X - a.X) * sy - (point.Y - a.Y) * sx) <= boundaryTolerance * MeasurementMath.Hypot(sx, sy)
                    && point.X >= Math.Min(a.X, b.X) - boundaryTolerance && point.X <= Math.Max(a.X, b.X) + boundaryTolerance
                    && point.Y >= Math.Min(a.Y, b.Y) - boundaryTolerance && point.Y <= Math.Max(a.Y, b.Y) + boundaryTolerance)
                { onBoundary = true; break; }
                if ((a.Y > point.Y) != (b.Y > point.Y) && point.X < a.X + (point.Y - a.Y) * sx / sy) inside = !inside;
            }
            // A grazing contact or a pixel staircase along the boundary is not an exit.
            if (!inside && !onBoundary) return false;
        }
        return true;
    }
}
