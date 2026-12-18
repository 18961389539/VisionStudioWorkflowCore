using System.Text.Json;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>Sensor coverage cell entry for one view/aggregate heatmap.</summary>
public sealed record CoverageBlindCell(int Column, int Row, double X0, double Y0, double X1, double Y1, bool Edge);
public sealed record ViewCoverageStat(
    int Index, int PointCount, int[][] Heatmap, int CoveredCells, int EdgeCoveredCells,
    int BlindCellCount, int EdgeBlindCellCount, double CoveredRatio, double EdgeCoverageRatio,
    double MinU, double MinV, double MaxU, double MaxV);
public sealed record SensorCoverageReport(
    int ImageWidth, int ImageHeight, int GridColumns, int GridRows, double CellWidth, double CellHeight,
    int TotalCells, int EdgeCells, int CoveredCells, int CoveredEdgeCells, double CoveredRatio, double EdgeCoverageRatio,
    int[][] Heatmap, CoverageBlindCell[] BlindCells, CoverageBlindCell[] EdgeBlindCells, ViewCoverageStat[] Views);

/// <summary>Center/edge zone residual split for a view (or pooled across views).</summary>
public sealed record ZoneResidual(
    double? CenterRms, double? CenterMax, int CenterCount,
    double? EdgeRms, double? EdgeMax, int EdgeCount,
    double OverallRms, double OverallMax);

public sealed record ViewZoneEvaluation(int Index, string Method, int PointCount, ZoneResidual Zones);

/// <summary>
/// Reporting-only insights for camera intrinsics: per-view corner coverage heatmaps with edge
/// blind zones, center/edge zone residuals (including held-out views) and candidate model
/// comparison. Nothing here mutates or replaces the operator's selected camera model.
/// </summary>
public static class CameraIntrinsicsInsights
{
    public static SensorCoverageReport BuildCoverageReport(CameraCalibrationRequest request, int gridColumns = 12, int gridRows = 9)
    {
        if (gridColumns is < 2 or > 128 || gridRows is < 2 or > 128)
            throw new InvalidOperationException("Coverage grid columns/rows must be between 2 and 128.");
        var cols = gridColumns; var rows = gridRows;
        var width = Math.Max(1, request.ImageWidth); var height = Math.Max(1, request.ImageHeight);
        var edgeCells = 2 * cols + 2 * (rows - 2);
        var aggregate = new int[rows][];
        for (var r = 0; r < rows; r++) aggregate[r] = new int[cols];
        var views = new List<ViewCoverageStat>(request.Views.Count);
        foreach (var (view, index) in request.Views.Select((v, i) => (v, i)))
        {
            var grid = new int[rows][];
            for (var r = 0; r < rows; r++) grid[r] = new int[cols];
            double minU = double.PositiveInfinity, minV = double.PositiveInfinity, maxU = double.NegativeInfinity, maxV = double.NegativeInfinity;
            foreach (var point in view.ImagePoints)
            {
                var u = point[0]; var v = point[1];
                var col = Math.Clamp((int)(u / width * cols), 0, cols - 1);
                var row = Math.Clamp((int)(v / height * rows), 0, rows - 1);
                grid[row][col]++;
                aggregate[row][col]++;
                if (u < minU) minU = u; if (v < minV) minV = v; if (u > maxU) maxU = u; if (v > maxV) maxV = v;
            }
            var covered = 0; var edgeCovered = 0;
            for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
            {
                if (grid[r][c] <= 0) continue;
                covered++;
                if (IsEdgeCell(c, r, cols, rows)) edgeCovered++;
            }
            var total = cols * rows;
            views.Add(new ViewCoverageStat(index, view.ImagePoints.Count, grid, covered, edgeCovered,
                total - covered, edgeCells - edgeCovered,
                Math.Round(covered / (double)total, 4), Math.Round(edgeCovered / (double)Math.Max(1, edgeCells), 4),
                Math.Round(minU, 2), Math.Round(minV, 2), Math.Round(maxU, 2), Math.Round(maxV, 2)));
        }
        var blind = new List<CoverageBlindCell>();
        var coveredCells = 0; var coveredEdgeCells = 0;
        for (var r = 0; r < rows; r++)
        for (var c = 0; c < cols; c++)
        {
            var edge = IsEdgeCell(c, r, cols, rows);
            if (aggregate[r][c] > 0)
            {
                coveredCells++;
                if (edge) coveredEdgeCells++;
                continue;
            }
            blind.Add(new CoverageBlindCell(c, r,
                Math.Round(c * (double)width / cols, 2), Math.Round(r * (double)height / rows, 2),
                Math.Round((c + 1) * (double)width / cols, 2), Math.Round((r + 1) * (double)height / rows, 2), edge));
        }
        var totalCells = cols * rows;
        return new SensorCoverageReport(width, height, cols, rows,
            Math.Round(width / (double)cols, 2), Math.Round(height / (double)rows, 2),
            totalCells, edgeCells, coveredCells, coveredEdgeCells,
            Math.Round(coveredCells / (double)totalCells, 4), Math.Round(coveredEdgeCells / (double)Math.Max(1, edgeCells), 4),
            aggregate, blind.ToArray(), blind.Where(cell => cell.Edge).ToArray(), views.ToArray());
    }

    private static bool IsEdgeCell(int column, int row, int columns, int rows)
        => column == 0 || row == 0 || column == columns - 1 || row == rows - 1;

    public static ZoneResidual SplitZones(IReadOnlyList<IReadOnlyList<double>> imagePoints, double[] errors, int imageWidth, int imageHeight, double edgeRatio)
    {
        if (imagePoints.Count != errors.Length) throw new InvalidOperationException("Zone split requires matching point and error counts.");
        var ratio = double.IsFinite(edgeRatio) ? Math.Clamp(edgeRatio, 0.05, 1.0) : 0.6;
        var cx = imageWidth / 2.0; var cy = imageHeight / 2.0;
        var centerSumSq = 0d; var centerMax = 0d; var centerCount = 0;
        var edgeSumSq = 0d; var edgeMax = 0d; var edgeCount = 0;
        for (var i = 0; i < errors.Length; i++)
        {
            var nx = Math.Abs(imagePoints[i][0] - cx) / Math.Max(1e-9, cx);
            var ny = Math.Abs(imagePoints[i][1] - cy) / Math.Max(1e-9, cy);
            var normalizedRadius = Math.Max(nx, ny);
            var error = errors[i];
            if (normalizedRadius >= ratio)
            {
                edgeCount++; edgeSumSq += error * error; if (error > edgeMax) edgeMax = error;
            }
            else
            {
                centerCount++; centerSumSq += error * error; if (error > centerMax) centerMax = error;
            }
        }
        var allSumSq = centerSumSq + edgeSumSq;
        var overallCount = centerCount + edgeCount;
        return new ZoneResidual(
            centerCount > 0 ? Math.Sqrt(centerSumSq / centerCount) : null,
            centerCount > 0 ? centerMax : null, centerCount,
            edgeCount > 0 ? Math.Sqrt(edgeSumSq / edgeCount) : null,
            edgeCount > 0 ? edgeMax : null, edgeCount,
            overallCount > 0 ? Math.Sqrt(allSumSq / overallCount) : 0,
            errors.Length > 0 ? errors.Max() : 0);
    }

    public static ZoneResidual CombineZones(IReadOnlyList<ZoneResidual> items)
    {
        double centerSumSq = 0, centerMax = 0, edgeSumSq = 0, edgeMax = 0, overallSumSq = 0, overallMax = 0;
        int centerCount = 0, edgeCount = 0, overallCount = 0;
        foreach (var item in items)
        {
            if (item.CenterCount > 0 && item.CenterRms is { } cr)
            {
                centerCount += item.CenterCount; centerSumSq += cr * cr * item.CenterCount;
                centerMax = Math.Max(centerMax, item.CenterMax ?? 0);
            }
            if (item.EdgeCount > 0 && item.EdgeRms is { } er)
            {
                edgeCount += item.EdgeCount; edgeSumSq += er * er * item.EdgeCount;
                edgeMax = Math.Max(edgeMax, item.EdgeMax ?? 0);
            }
            overallCount += item.CenterCount + item.EdgeCount;
            overallSumSq += item.OverallRms * item.OverallRms * (item.CenterCount + item.EdgeCount);
            overallMax = Math.Max(overallMax, item.OverallMax);
        }
        return new ZoneResidual(
            centerCount > 0 ? Math.Sqrt(centerSumSq / centerCount) : null,
            centerCount > 0 ? centerMax : null, centerCount,
            edgeCount > 0 ? Math.Sqrt(edgeSumSq / edgeCount) : null,
            edgeCount > 0 ? edgeMax : null, edgeCount,
            overallCount > 0 ? Math.Sqrt(overallSumSq / overallCount) : 0, overallMax);
    }

    public static int[] ParseHeldOutViewIndices(string? raw, int viewCount)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return [];
        var indices = new List<int>();
        if (text.StartsWith('['))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<int[]>(text) ?? throw new JsonException("empty array");
                indices.AddRange(parsed);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"heldOutViewIndices is not a valid JSON integer array: {ex.Message}", ex);
            }
        }
        else
        {
            foreach (var part in text.Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(part, out var value))
                    throw new InvalidOperationException($"heldOutViewIndices contains non-integer value '{part}'. Use a JSON array or comma-separated view indexes.");
                indices.Add(value);
            }
        }
        var distinct = indices.Distinct().ToArray();
        if (distinct.Length != indices.Count)
            throw new InvalidOperationException("heldOutViewIndices contains duplicate view indexes.");
        foreach (var index in distinct)
        {
            if (index < 0 || index >= viewCount)
                throw new InvalidOperationException($"heldOutViewIndices index {index} is outside the view range 0..{viewCount - 1}.");
        }
        if (viewCount - distinct.Length < 3)
            throw new InvalidOperationException($"Held-out validation needs at least three training views; {distinct.Length} held out from {viewCount} leaves {viewCount - distinct.Length}.");
        return distinct.OrderBy(i => i).ToArray();
    }

    /// <summary>Per-point fisheye reprojection errors through the fitted OpenCV fisheye model:
    /// undistort observations, solve the planar pose with fixed intrinsics, then project back
    /// through the full Kannala-Brandt model so errors are measured in original pixels.</summary>
    public static double[]? FisheyeReprojectionErrors(CameraCalibrationView view, CameraCalibrationModel model)
    {
        if (model.LensModel != "opencv_fisheye" || model.DistCoeffs is not { Length: 4 } || view.ImagePoints.Count < 4) return null;
        using var objectMat = new Mat(view.ObjectPoints.Count, 1, MatType.CV_32FC3);
        using var imageMat = new Mat(view.ImagePoints.Count, 1, MatType.CV_32FC2);
        using var kMat = new Mat(3, 3, MatType.CV_64F);
        using var dMat = new Mat(1, 4, MatType.CV_64F);
        for (var i = 0; i < view.ObjectPoints.Count; i++)
        {
            var p = view.ObjectPoints[i];
            objectMat.Set(i, 0, new Point3f((float)(p[0] * 0.001), (float)(p[1] * 0.001), (float)(p[2] * 0.001)));
            var q = view.ImagePoints[i];
            imageMat.Set(i, 0, new Point2f((float)q[0], (float)q[1]));
        }
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
            kMat.Set(r, c, model.CameraMatrix[r][c]);
        for (var i = 0; i < 4; i++) dMat.Set(0, i, model.DistCoeffs[i]);
        try
        {
            using var undistorted = new Mat();
            using var emptyRotation = new Mat();
            Cv2.FishEye.UndistortPoints(imageMat, undistorted, kMat, dMat, emptyRotation, kMat);
            using var rvec = new Mat();
            using var tvec = new Mat();
            using var noDistortion = new Mat();
            Cv2.SolvePnP(objectMat, undistorted, kMat, noDistortion, rvec, tvec, false, SolvePnPMethod.Iterative);
            if (rvec.Empty() || tvec.Empty()) return null;
            using var projected = new Mat();
            using var jacobian = new Mat();
            Cv2.FishEye.ProjectPoints(objectMat, projected, rvec, tvec, kMat, dMat, 0, jacobian);
            if (projected.Rows != view.ImagePoints.Count) return null;
            var errors = new double[view.ImagePoints.Count];
            for (var i = 0; i < errors.Length; i++)
            {
                var estimate = projected.At<Point2f>(i, 0);
                var dx = estimate.X - view.ImagePoints[i][0];
                var dy = estimate.Y - view.ImagePoints[i][1];
                var error = Math.Sqrt(dx * dx + dy * dy);
                if (!double.IsFinite(error)) return null;
                errors[i] = error;
            }
            return errors;
        }
        catch (OpenCVException)
        {
            return null;
        }
    }

    public static ViewZoneEvaluation? EvaluateViewZones(CameraCalibrationView view, CameraCalibrationModel model, int viewIndex, double edgeRatio)
    {
        double[]? errors; string method;
        if (model.LensModel == "opencv_fisheye")
        {
            errors = FisheyeReprojectionErrors(view, model); method = "fisheyeFittedModel";
        }
        else if (CameraWorkingProfileRules.IsTelecentricModel(model) || CameraWorkingProfileRules.IsNativePolynomialDistortionActive(model))
        {
            errors = CalibrationViewAnalysis.TryHomographyErrors(view.ObjectPoints, view.ImagePoints); method = "planarHomography";
        }
        else
        {
            errors = CalibrationViewAnalysis.ReprojectionErrorsWithCamera(view.ObjectPoints, view.ImagePoints,
                model.CameraMatrix[0][0], model.CameraMatrix[1][1], model.CameraMatrix[0][2], model.CameraMatrix[1][2], model.DistCoeffs);
            method = "pinholeFittedModel";
            if (errors is null)
            {
                errors = CalibrationViewAnalysis.TryHomographyErrors(view.ObjectPoints, view.ImagePoints);
                method = "planarHomography";
            }
        }
        if (errors is null) return null;
        return new ViewZoneEvaluation(viewIndex, method, errors.Length,
            SplitZones(view.ImagePoints, errors, model.ImageWidth, model.ImageHeight, edgeRatio));
    }

    /// <summary>Fraction of a sensor grid where the fitted lens model has a finite inverse
    /// projection (pixel -> normalized ray). For native JLVision polynomial models without
    /// managed coefficients the sensor is treated as fully covered.</summary>
    public static double EstimateFovCoverage(CameraCalibrationModel model, int gridColumns = 16, int gridRows = 12)
    {
        var cols = Math.Clamp(gridColumns, 2, 128); var rows = Math.Clamp(gridRows, 2, 128);
        var total = cols * rows;
        if (model.LensModel == "opencv_fisheye" && model.DistCoeffs is { Length: 4 })
        {
            using var points = new Mat(total, 1, MatType.CV_32FC2);
            using var kMat = new Mat(3, 3, MatType.CV_64F);
            using var dMat = new Mat(1, 4, MatType.CV_64F);
            for (var r = 0; r < 3; r++)
            for (var c = 0; c < 3; c++)
                kMat.Set(r, c, model.CameraMatrix[r][c]);
            for (var i = 0; i < 4; i++) dMat.Set(0, i, model.DistCoeffs[i]);
            var index = 0;
            for (var row = 0; row < rows; row++)
            for (var col = 0; col < cols; col++)
            {
                var u = (col + 0.5) * model.ImageWidth / cols;
                var v = (row + 0.5) * model.ImageHeight / rows;
                points.Set(index++, 0, new Point2f((float)u, (float)v));
            }
            try
            {
                using var undistorted = new Mat();
                using var emptyRotation = new Mat();
                Cv2.FishEye.UndistortPoints(points, undistorted, kMat, dMat, emptyRotation, kMat);
                var valid = 0;
                for (var i = 0; i < total; i++)
                {
                    var p = undistorted.At<Point2f>(i, 0);
                    if (float.IsFinite(p.X) && float.IsFinite(p.Y) && Math.Abs(p.X) < 1e6 && Math.Abs(p.Y) < 1e6) valid++;
                }
                return Math.Round(valid / (double)total, 4);
            }
            catch (OpenCVException)
            {
                return 0;
            }
        }
        if (model.DistCoeffs is { Length: >= 4 } && model.DistCoeffs.Any(value => Math.Abs(value) > 1e-12) && model.NativeCameraType is null)
        {
            var fx = model.CameraMatrix[0][0]; var fy = model.CameraMatrix[1][1];
            var cx = model.CameraMatrix[0][2]; var cy = model.CameraMatrix[1][2];
            if (!(fx > 0) || !(fy > 0)) return 0;
            var valid = 0;
            for (var row = 0; row < rows; row++)
            for (var col = 0; col < cols; col++)
            {
                var u = (col + 0.5) * model.ImageWidth / cols;
                var v = (row + 0.5) * model.ImageHeight / rows;
                if (TryInvertBrownConrady(u, v, fx, fy, cx, cy, model.DistCoeffs, out _, out _)) valid++;
            }
            return Math.Round(valid / (double)total, 4);
        }
        return 1.0;
    }

    private static bool TryInvertBrownConrady(double u, double v, double fx, double fy, double cx, double cy, double[] d, out double xn, out double yn)
    {
        var k1 = d[0]; var k2 = d[1]; var p1 = d[2]; var p2 = d[3];
        var k3 = d.Length >= 5 ? d[4] : 0d;
        var xd = (u - cx) / fx; var yd = (v - cy) / fy;
        xn = xd; yn = yd;
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var rr2 = xn * xn + yn * yn; var rr4 = rr2 * rr2; var rr6 = rr4 * rr2;
            var radial = 1 + k1 * rr2 + k2 * rr4 + k3 * rr6;
            if (d.Length >= 8) radial /= 1 + d[5] * rr2 + d[6] * rr4 + d[7] * rr6;
            if (Math.Abs(radial) < 1e-12) return false;
            var nx = (xd - (2 * p1 * xn * yn + p2 * (rr2 + 2 * xn * xn))) / radial;
            var ny = (yd - (p1 * (rr2 + 2 * yn * yn) + 2 * p2 * xn * yn)) / radial;
            var delta = Math.Abs(nx - xn) + Math.Abs(ny - yn);
            xn = nx; yn = ny;
            if (delta < 1e-10) return double.IsFinite(xn) && double.IsFinite(yn);
        }
        // Check the fixed point actually maps back close to the observed pixel.
        var r2 = xn * xn + yn * yn; var r4 = r2 * r2; var r6 = r4 * r2;
        var rad = 1 + k1 * r2 + k2 * r4 + k3 * r6;
        if (d.Length >= 8) rad /= 1 + d[5] * r2 + d[6] * r4 + d[7] * r6;
        var px = xn * rad + 2 * p1 * xn * yn + p2 * (r2 + 2 * xn * xn);
        var py = yn * rad + p1 * (r2 + 2 * yn * yn) + 2 * p2 * xn * yn;
        return double.IsFinite(xn) && double.IsFinite(yn) && Math.Abs(px - xd) < 1e-3 && Math.Abs(py - yd) < 1e-3;
    }
}
