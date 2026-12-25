using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static partial class MatchingGeometryAlgorithms
{

    private static bool IsFiniteVector(Mat column)
    {
        var rows = column.Rows;
        for (var row = 0; row < rows; row++)
            if (!double.IsFinite(column.At<double>(row, 0))) return false;
        return true;
    }

    private static (double Rx, double Ry, double Rz) EulerZyx(double[,] rotation)
    {
        double R(int row, int column) => rotation[row, column];
        var sy = Math.Sqrt(R(0, 0) * R(0, 0) + R(1, 0) * R(1, 0));
        double rx, ry, rz;
        if (sy > 1e-6)
        {
            rx = Math.Atan2(R(2, 1), R(2, 2));
            ry = Math.Atan2(-R(2, 0), sy);
            rz = Math.Atan2(R(1, 0), R(0, 0));
        }
        else
        {
            rx = Math.Atan2(-R(1, 2), R(1, 1));
            ry = Math.Atan2(-R(2, 0), sy);
            rz = 0;
        }
        const double toDegrees = 180.0 / Math.PI;
        return (rx * toDegrees, ry * toDegrees, rz * toDegrees);
    }
}
