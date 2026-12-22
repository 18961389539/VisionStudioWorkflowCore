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
}
