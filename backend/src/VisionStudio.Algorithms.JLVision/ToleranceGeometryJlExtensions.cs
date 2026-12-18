using JLVisionLib;

namespace VisionStudio.Algorithms;

internal static class ToleranceGeometryJl
{
    public static JlXLDCont Curve(IReadOnlyList<VisionPoint2D> points, bool closed)
    {
        var data = closed && points.Count > 1 && points[^1] != points[0]
            ? points.Append(points[0]).ToArray()
            : points.ToArray();
        using var rows = new JlTuple(data.Select(p => p.Y).ToArray());
        using var cols = new JlTuple(data.Select(p => p.X).ToArray());
        var curve = new JlXLDCont();
        try
        {
            curve.GenContourPolygonXld(rows, cols);
            return curve;
        }
        catch
        {
            curve.Dispose();
            throw;
        }
    }
}
