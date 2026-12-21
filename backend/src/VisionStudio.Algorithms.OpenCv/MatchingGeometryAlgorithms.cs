using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class MatchingGeometryAlgorithms
{
    internal sealed record HomographyResult(
        double[] Matrix, int InlierCount, double Rms, double MaxError,
        double AllRms, double AllMaxError,
        double ScaleX, double ScaleY, double RotationDeg, double SkewDeg, VisionPoint2D[] Corners,
        byte[] InlierMask, double[] PointErrors);

    internal sealed record PoseResult(
        double[] Matrix, double[] Rvec, double Rx, double Ry, double Rz, double Rms, double MaxError,
        IReadOnlyList<double> PointErrors, byte[] InlierMask, double InlierRms, double InlierMaxError,
        int InlierCount, VisionPoint2D[] Reprojected, bool UsedRansac, double AllRms, double AllMaxError);

    internal sealed record PlanarAmbiguityResult(
        int AlternativeSolutionCount, double SecondBestRms, double AmbiguityRatio,
        double RotationDifferenceDeg, double TranslationDifference, bool Ambiguous);

    internal sealed record PoseUncertaintyResult(
        double[] TranslationStd, double[] RotationStdRad, double TranslationUncertainty,
        double RotationUncertaintyDeg, double ReprojStdPx, int InlierCount, int Dof);

    internal static HomographyResult? Homography(
        IReadOnlyList<VisionPoint2D> sourcePoints, IReadOnlyList<VisionPoint2D> targetPoints,
        HomographyMethods method, double threshold, int maxIterations, double confidence, int minInliers,
        bool normalizeDlt, CancellationToken cancellationToken, out string failureReason)
    {
        failureReason = string.Empty;
        if (sourcePoints.Count < 4 || sourcePoints.Count != targetPoints.Count)
        {
            failureReason = $"homography needs at least 4 one-to-one correspondences, got source={sourcePoints.Count}, target={targetPoints.Count}";
            return null;
        }

        double[]? h;
        var mask = new byte[sourcePoints.Count];
        if (method == HomographyMethods.None)
        {
            var all = Enumerable.Range(0, sourcePoints.Count).ToArray();
            h = NormalizedDlt(sourcePoints, targetPoints, all, normalizeDlt);
            if (h is null)
            {
                failureReason = "normalized DLT failed (degenerate or collinear correspondences)";
                return null;
            }
            Array.Fill(mask, (byte)1);
        }
        else
        {
            var source = sourcePoints.Select(point => new Point2f((float)point.X, (float)point.Y)).ToArray();
            var target = targetPoints.Select(point => new Point2f((float)point.X, (float)point.Y)).ToArray();
            using var sourceMat = Mat.FromArray(source);
            using var targetMat = Mat.FromArray(target);
            using var openCvMask = new Mat();
            using var homography = Cv2.FindHomography(sourceMat, targetMat, method, threshold, openCvMask, maxIterations, confidence);
            cancellationToken.ThrowIfCancellationRequested();
            if (homography is null || homography.Empty() || homography.Rows != 3 || homography.Cols != 3)
            {
                failureReason = "homography solver returned no model (degenerate or collinear correspondences)";
                return null;
            }
            h = ReadMatrix(homography);
            if (!NormalizeMatrix(h, requireH22: true))
            {
                failureReason = "homography is degenerate (h22 is zero), the correspondences map a line to infinity";
                return null;
            }

            var initialInliers = new List<int>();
            openCvMask.GetArray(out byte[] openCvMaskData);
            if (!openCvMask.Empty() && openCvMaskData.Length >= sourcePoints.Count)
            {
                for (var index = 0; index < sourcePoints.Count; index++)
                    if (openCvMaskData[index] != 0) initialInliers.Add(index);
            }
            else
            {
                for (var index = 0; index < sourcePoints.Count; index++) initialInliers.Add(index);
            }
            if (initialInliers.Count == 0)
            {
                failureReason = "homography solver found no inliers";
                return null;
            }

            // 使用内点做 Hartley 归一化 DLT 精化，避免 OpenCV 内部数值尺度受像素量级影响。
            if (initialInliers.Count >= 4)
            {
                var refined = NormalizedDlt(sourcePoints, targetPoints, initialInliers, normalizeDlt);
                if (refined is not null && NormalizeMatrix(refined, requireH22: true)) h = refined;
            }

            if (method == HomographyMethods.LMedS)
            {
                // LMedS 不按阈值定义内点，沿用求解器掩膜；其余鲁棒方法按配置阈值重算。
                foreach (var index in initialInliers) mask[index] = 1;
            }
            else
            {
                for (var index = 0; index < sourcePoints.Count; index++)
                {
                    if (!TryProject(h, sourcePoints[index], out var projected))
                    {
                        failureReason = "homography maps a correspondence point to infinity";
                        return null;
                    }
                    var dx = projected.X - targetPoints[index].X;
                    var dy = projected.Y - targetPoints[index].Y;
                    var error = Math.Sqrt(dx * dx + dy * dy);
                    if (error <= threshold + 1e-9) mask[index] = 1;
                }
            }
        }

        if (!NormalizeMatrix(h, requireH22: true))
        {
            failureReason = "homography is degenerate (h22 is zero), the correspondences map a line to infinity";
            return null;
        }

        var pointErrors = new double[sourcePoints.Count];
        var inlierCount = 0;
        double sumSquares = 0;
        var maxError = 0d;
        double inlierSumSquares = 0;
        var inlierMaxError = 0d;
        for (var index = 0; index < sourcePoints.Count; index++)
        {
            if (!TryProject(h, sourcePoints[index], out var projected))
            {
                failureReason = "homography maps a correspondence point to infinity";
                return null;
            }
            var dx = projected.X - targetPoints[index].X;
            var dy = projected.Y - targetPoints[index].Y;
            var error = Math.Sqrt(dx * dx + dy * dy);
            pointErrors[index] = error;
            sumSquares += error * error;
            if (error > maxError) maxError = error;
            // 大外点不能污染内点统计：掩膜为 0 的对应点只进入“全部点”口径。
            if (mask[index] != 0)
            {
                inlierCount++;
                inlierSumSquares += error * error;
                if (error > inlierMaxError) inlierMaxError = error;
            }
        }
        var rms = Math.Sqrt(sumSquares / sourcePoints.Count);
        var inlierRms = inlierCount > 0 ? Math.Sqrt(inlierSumSquares / inlierCount) : 0;
        var (scaleX, scaleY, rotationDeg, skewDeg) = Decompose(h, sourcePoints);
        var minX = sourcePoints.Min(point => point.X); var maxX = sourcePoints.Max(point => point.X);
        var minY = sourcePoints.Min(point => point.Y); var maxY = sourcePoints.Max(point => point.Y);
        var sourceCorners = new[]
        {
            new VisionPoint2D(minX, minY), new VisionPoint2D(maxX, minY),
            new VisionPoint2D(maxX, maxY), new VisionPoint2D(minX, maxY)
        };
        var corners = new VisionPoint2D[4];
        for (var index = 0; index < 4; index++)
        {
            if (!TryProject(h, sourceCorners[index], out corners[index]))
            {
                failureReason = "homography maps the source region to infinity";
                return null;
            }
        }
        failureReason = string.Empty;
        return new HomographyResult(h, inlierCount, inlierRms, inlierMaxError, rms, maxError,
            scaleX, scaleY, rotationDeg, skewDeg, corners, mask, pointErrors);
    }

    private static double[] ReadMatrix(Mat homography)
    {
        var h = new double[9];
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                h[row * 3 + column] = homography.At<double>(row, column);
        return h;
    }

    private static bool NormalizeMatrix(double[] h, bool requireH22)
    {
        if (h.Any(value => !double.IsFinite(value))) return false;
        if (requireH22)
        {
            if (Math.Abs(h[8]) < 1e-12) return false;
            for (var index = 0; index < 9; index++) h[index] /= h[8];
        }
        else
        {
            var max = h.Max(value => Math.Abs(value));
            if (!double.IsFinite(max) || max < 1e-12) return false;
            for (var index = 0; index < 9; index++) h[index] /= max;
        }
        return true;
    }

    private static double[]? NormalizedDlt(
        IReadOnlyList<VisionPoint2D> sourcePoints, IReadOnlyList<VisionPoint2D> targetPoints,
        IReadOnlyList<int> indices, bool normalize)
    {
        if (indices.Count < 4) return null;
        var sourceNormalized = new double[indices.Count * 2];
        var targetNormalized = new double[indices.Count * 2];
        if (!BuildNormalization(sourcePoints, indices, normalize, sourceNormalized, out var sourceTransform, out _))
            return null;
        if (!BuildNormalization(targetPoints, indices, normalize, targetNormalized, out _, out var targetInverse))
            return null;

        // 归一化后构造 2n×8 的线性方程组（固定 h33=1），最小二乘解 8 个未知量。
        var normal = new double[8, 8];
        var rhs = new double[8];
        for (var k = 0; k < indices.Count; k++)
        {
            var x = sourceNormalized[k * 2];
            var y = sourceNormalized[k * 2 + 1];
            var u = targetNormalized[k * 2];
            var v = targetNormalized[k * 2 + 1];
            var row1 = new[] { -x, -y, -1d, 0, 0, 0, u * x, u * y };
            var row2 = new[] { 0, 0, 0, -x, -y, -1d, v * x, v * y };
            var b1 = -u;
            var b2 = -v;
            for (var row = 0; row < 8; row++)
            {
                rhs[row] += row1[row] * b1 + row2[row] * b2;
                for (var column = 0; column < 8; column++)
                    normal[row, column] += row1[row] * row1[column] + row2[row] * row2[column];
            }
        }
        var solution = SolveLinear8(normal, rhs);
        if (solution is null) return null;
        var hn = new[] { solution[0], solution[1], solution[2], solution[3], solution[4], solution[5], solution[6], solution[7], 1d };
        var h = Multiply3x3(targetInverse, Multiply3x3(hn, sourceTransform));
        if (!NormalizeMatrix(h, requireH22: true)) return null;
        return h;
    }

    private static double[]? SolveLinear8(double[,] matrix, double[] rhs)
    {
        const int size = 8;
        var augmented = new double[size, size + 1];
        for (var row = 0; row < size; row++)
        {
            for (var column = 0; column < size; column++) augmented[row, column] = matrix[row, column];
            augmented[row, size] = rhs[row];
        }
        for (var column = 0; column < size; column++)
        {
            var pivotRow = column;
            var pivotValue = Math.Abs(augmented[column, column]);
            for (var row = column + 1; row < size; row++)
            {
                var candidate = Math.Abs(augmented[row, column]);
                if (candidate > pivotValue) { pivotValue = candidate; pivotRow = row; }
            }
            if (!double.IsFinite(pivotValue) || pivotValue < 1e-14) return null;
            if (pivotRow != column)
            {
                for (var k = 0; k <= size; k++)
                    (augmented[column, k], augmented[pivotRow, k]) = (augmented[pivotRow, k], augmented[column, k]);
            }
            var pivot = augmented[column, column];
            for (var k = column; k <= size; k++) augmented[column, k] /= pivot;
            for (var row = 0; row < size; row++)
            {
                if (row == column) continue;
                var factor = augmented[row, column];
                if (Math.Abs(factor) < 1e-18) continue;
                for (var k = column; k <= size; k++) augmented[row, k] -= factor * augmented[column, k];
            }
        }
        var solution = new double[size];
        for (var row = 0; row < size; row++)
        {
            solution[row] = augmented[row, size];
            if (!double.IsFinite(solution[row])) return null;
        }
        return solution;
    }

    private static bool BuildNormalization(
        IReadOnlyList<VisionPoint2D> points, IReadOnlyList<int> indices, bool normalize,
        double[] normalized, out double[] transform, out double[] inverse)
    {
        if (!normalize)
        {
            for (var k = 0; k < indices.Count; k++)
            {
                var point = points[indices[k]];
                normalized[k * 2] = point.X;
                normalized[k * 2 + 1] = point.Y;
            }
            transform = [1, 0, 0, 0, 1, 0, 0, 0, 1];
            inverse = [1, 0, 0, 0, 1, 0, 0, 0, 1];
            return true;
        }

        double cx = 0, cy = 0;
        foreach (var index in indices) { cx += points[index].X; cy += points[index].Y; }
        cx /= indices.Count; cy /= indices.Count;
        var meanDistance = 0d;
        foreach (var index in indices)
        {
            var dx = points[index].X - cx;
            var dy = points[index].Y - cy;
            meanDistance += Math.Sqrt(dx * dx + dy * dy);
        }
        meanDistance /= indices.Count;
        if (!double.IsFinite(meanDistance) || meanDistance < 1e-12)
        {
            transform = [];
            inverse = [];
            return false;
        }
        var scale = Math.Sqrt(2.0) / meanDistance;
        for (var k = 0; k < indices.Count; k++)
        {
            var point = points[indices[k]];
            normalized[k * 2] = (point.X - cx) * scale;
            normalized[k * 2 + 1] = (point.Y - cy) * scale;
        }
        transform =
        [
            scale, 0, -scale * cx,
            0, scale, -scale * cy,
            0, 0, 1
        ];
        inverse =
        [
            1 / scale, 0, cx,
            0, 1 / scale, cy,
            0, 0, 1
        ];
        return true;
    }

    private static double[] Multiply3x3(double[] a, double[] b)
    {
        var result = new double[9];
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                result[row * 3 + column] =
                    a[row * 3] * b[column] + a[row * 3 + 1] * b[3 + column] + a[row * 3 + 2] * b[6 + column];
        return result;
    }

    internal static Mat Warp(Mat source, double[] homography, int width, int height)
    {
        using var matrix = new Mat(3, 3, MatType.CV_64F);
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                matrix.Set(row, column, homography[row * 3 + column]);
        var warped = new Mat();
        try { Cv2.WarpPerspective(source, warped, matrix, new Size(width, height)); return warped; }
        catch { warped.Dispose(); throw; }
    }

    internal static PoseResult? Pose(
        Point3f[] objects, IReadOnlyList<VisionPoint2D> imagePoints, double[] camera, double[] distortion,
        SolvePnPMethod solver, bool useGuess, double[] guessRvec, double[] guessTvec,
        bool useRansac = false, SolvePnPMethod ransacMethod = SolvePnPMethod.EPNP,
        int ransacIterations = 1000, double ransacThresholdPx = 4.0, double ransacConfidence = 0.99)
    {
        using var cameraMat = new Mat(3, 3, MatType.CV_64F);
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                cameraMat.Set(row, column, camera[row * 3 + column]);
        using var distortionMat = distortion.Length == 0 ? new Mat() : new Mat(1, distortion.Length, MatType.CV_64F);
        for (var index = 0; index < distortion.Length; index++) distortionMat.Set(0, index, distortion[index]);
        using var rvec = new Mat(3, 1, MatType.CV_64F, Scalar.All(0));
        using var tvec = new Mat(3, 1, MatType.CV_64F, Scalar.All(0));
        if (useGuess)
        {
            for (var index = 0; index < 3; index++)
            {
                rvec.Set(index, 0, guessRvec[index]);
                tvec.Set(index, 0, guessTvec[index]);
            }
        }
        try
        {
            using var objectMat = Mat.FromArray(objects);
            using var imageMat = Mat.FromArray(imagePoints.Select(point => new Point2f((float)point.X, (float)point.Y)).ToArray());
            if (useRansac)
            {
                using var inliers = new Mat();
                Cv2.SolvePnPRansac(objectMat, imageMat, cameraMat, distortionMat, rvec, tvec,
                    useGuess, ransacIterations, (float)ransacThresholdPx, ransacConfidence, inliers, ransacMethod);
                var inlierIndices = ReadRansacInlierIndices(inliers, objects.Length);
                if (inlierIndices.Count >= 4)
                {
                    var subsetObjects = inlierIndices.Select(index => objects[index]).ToArray();
                    var subsetImages = inlierIndices.Select(index => new Point2f((float)imagePoints[index].X, (float)imagePoints[index].Y)).ToArray();
                    using var subsetObjectMat = Mat.FromArray(subsetObjects);
                    using var subsetImageMat = Mat.FromArray(subsetImages);
                    try
                    {
                        Cv2.SolvePnPRefineLM(subsetObjectMat, subsetImageMat, cameraMat, distortionMat, rvec, tvec);
                    }
                    catch (OpenCVException)
                    {
                        // 精化失败时保留 RANSAC 的原始解，后续仍按阈值重新分类内点。
                    }
                }
            }
            else
            {
                Cv2.SolvePnP(objectMat, imageMat, cameraMat, distortionMat, rvec, tvec, useGuess, solver);
            }
        }
        catch (OpenCVException exception)
        {
            throw new InvalidOperationException($"match.pose3d PnP failed: {exception.Message}", exception);
        }
        if (!IsFiniteVector(rvec) || !IsFiniteVector(tvec)) return null;

        using var rotationMat = new Mat();
        using var jacobian = new Mat();
        Cv2.Rodrigues(rvec, rotationMat, jacobian);
        var rvecValues = new[] { rvec.At<double>(0, 0), rvec.At<double>(1, 0), rvec.At<double>(2, 0) };
        var tvecValues = new[] { tvec.At<double>(0, 0), tvec.At<double>(1, 0), tvec.At<double>(2, 0) };
        var rotationMatrix = new double[3, 3];
        var matrix = new double[16];
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
            {
                rotationMatrix[row, column] = rotationMat.At<double>(row, column);
                matrix[row * 4 + column] = rotationMatrix[row, column];
            }
            matrix[row * 4 + 3] = tvecValues[row];
        }
        matrix[15] = 1;
        var reprojected = ProjectPoints(objects, camera, distortion, rvecValues, tvecValues);
        double sumSquares = 0;
        var maxError = 0d;
        var pointErrors = new double[objects.Length];
        var inlierMask = new byte[objects.Length];
        double inlierSumSquares = 0;
        var inlierMaxError = 0d;
        var inlierCount = 0;
        for (var index = 0; index < objects.Length; index++)
        {
            var dx = reprojected[index].X - imagePoints[index].X;
            var dy = reprojected[index].Y - imagePoints[index].Y;
            var error = Math.Sqrt(dx * dx + dy * dy);
            pointErrors[index] = error;
            sumSquares += error * error;
            if (error > maxError) maxError = error;
            if (!useRansac || error <= ransacThresholdPx + 1e-6)
            {
                inlierMask[index] = 1;
                inlierCount++;
                inlierSumSquares += error * error;
                if (error > inlierMaxError) inlierMaxError = error;
            }
        }
        var allRms = Math.Sqrt(sumSquares / objects.Length);
        var inlierRms = inlierCount > 0 ? Math.Sqrt(inlierSumSquares / inlierCount) : 0;
        var (rx, ry, rz) = EulerZyx(rotationMatrix);
        return new PoseResult(matrix, rvecValues, rx, ry, rz,
            useRansac ? inlierRms : allRms, useRansac ? inlierMaxError : maxError,
            pointErrors, inlierMask, inlierRms, inlierMaxError, inlierCount, reprojected, useRansac, allRms, maxError);
    }

    private static List<int> ReadRansacInlierIndices(Mat inliers, int pointCount)
    {
        var result = new List<int>();
        if (inliers.Empty()) return result;
        if (inliers.Type() == MatType.CV_32S)
        {
            for (var row = 0; row < inliers.Rows; row++)
            {
                var index = inliers.At<int>(row, 0);
                if (index >= 0 && index < pointCount) result.Add(index);
            }
        }
        else if (inliers.Type() == MatType.CV_8U || inliers.Type() == MatType.CV_8UC1)
        {
            for (var index = 0; index < Math.Min(pointCount, inliers.Rows * inliers.Cols); index++)
            {
                if (inliers.At<byte>(index / inliers.Cols, index % inliers.Cols) != 0) result.Add(index);
            }
        }
        else
        {
            inliers.GetArray(out int[] indices);
            foreach (var index in indices)
                if (index >= 0 && index < pointCount) result.Add(index);
        }
        return result.Distinct().OrderBy(index => index).ToList();
    }

    internal static VisionPoint2D[] ProjectPoints(
        Point3f[] objects, double[] camera, double[] distortion, double[] rvec, double[] tvec)
    {
        var cameraArray = new double[3, 3];
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                cameraArray[row, column] = camera[row * 3 + column];
        Cv2.ProjectPoints(objects, rvec, tvec, cameraArray, distortion, out Point2f[] reprojected, out _, 0);
        return reprojected.Select(point => new VisionPoint2D(point.X, point.Y)).ToArray();
    }

    internal static PlanarAmbiguityResult EvaluatePlanarAmbiguity(
        Point3f[] objects, IReadOnlyList<VisionPoint2D> imagePoints, double[] camera, double[] distortion,
        double[] chosenRvec, double[] chosenTvec, double chosenRms)
    {
        using var cameraMat = new Mat(3, 3, MatType.CV_64F);
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                cameraMat.Set(row, column, camera[row * 3 + column]);
        using var distortionMat = distortion.Length == 0 ? new Mat() : new Mat(1, distortion.Length, MatType.CV_64F);
        for (var index = 0; index < distortion.Length; index++) distortionMat.Set(0, index, distortion[index]);
        using var objectMat = Mat.FromArray(objects);
        using var imageMat = Mat.FromArray(imagePoints.Select(point => new Point2f((float)point.X, (float)point.Y)).ToArray());
        Mat[] rvecs;
        Mat[] tvecs;
        using var emptyIn1 = new Mat();
        using var emptyIn2 = new Mat();
        using var emptyOut = new Mat();
        try
        {
            Cv2.SolvePnPGeneric(objectMat, imageMat, cameraMat, distortionMat, out rvecs, out tvecs,
                false, SolvePnPMethod.IPPE, emptyIn1, emptyIn2, emptyOut);
        }
        catch (OpenCVException)
        {
            return new PlanarAmbiguityResult(0, 0, 0, 0, 0, false);
        }
        if (rvecs is null || tvecs is null || rvecs.Length == 0)
            return new PlanarAmbiguityResult(0, 0, 0, 0, 0, false);

        using var chosenRotationMat = new Mat();
        using var chosenRvecMat = new Mat(3, 1, MatType.CV_64F);
        for (var index = 0; index < 3; index++) chosenRvecMat.Set(index, 0, chosenRvec[index]);
        Cv2.Rodrigues(chosenRvecMat, chosenRotationMat);
        var chosenRotation = ReadRotation(chosenRotationMat);
        var chosenTranslationNorm = Math.Sqrt(chosenTvec[0] * chosenTvec[0] + chosenTvec[1] * chosenTvec[1] + chosenTvec[2] * chosenTvec[2]);
        var alternatives = new List<(double Rms, double RotationDiffDeg, double TranslationDiff)>();
        for (var candidateIndex = 0; candidateIndex < rvecs.Length; candidateIndex++)
        {
            var rvecMat = rvecs[candidateIndex];
            var tvecMat = tvecs[candidateIndex];
            if (rvecMat is null || tvecMat is null || rvecMat.Empty() || tvecMat.Empty()) continue;
            var candidateRvec = new[] { rvecMat.At<double>(0, 0), rvecMat.At<double>(1, 0), rvecMat.At<double>(2, 0) };
            var candidateTvec = new[] { tvecMat.At<double>(0, 0), tvecMat.At<double>(1, 0), tvecMat.At<double>(2, 0) };
            if (candidateRvec.Any(value => !double.IsFinite(value)) || candidateTvec.Any(value => !double.IsFinite(value))) continue;
            using var candidateRvecMat = new Mat(3, 1, MatType.CV_64F);
            for (var index = 0; index < 3; index++) candidateRvecMat.Set(index, 0, candidateRvec[index]);
            using var candidateRotationMat = new Mat();
            Cv2.Rodrigues(candidateRvecMat, candidateRotationMat);
            var candidateRotation = ReadRotation(candidateRotationMat);
            if (RotationDeterminant(candidateRotation) <= 1e-9) continue;
            var depthsOk = objects.All(point =>
            {
                var x = candidateRotation[0] * point.X + candidateRotation[1] * point.Y + candidateRotation[2] * point.Z + candidateTvec[0];
                var y = candidateRotation[3] * point.X + candidateRotation[4] * point.Y + candidateRotation[5] * point.Z + candidateTvec[1];
                var z = candidateRotation[6] * point.X + candidateRotation[7] * point.Y + candidateRotation[8] * point.Z + candidateTvec[2];
                return double.IsFinite(z) && z > 0;
            });
            if (!depthsOk) continue;
            var projected = ProjectPoints(objects, camera, distortion, candidateRvec, candidateTvec);
            var sumSquares = 0d;
            for (var index = 0; index < objects.Length; index++)
            {
                var dx = projected[index].X - imagePoints[index].X;
                var dy = projected[index].Y - imagePoints[index].Y;
                sumSquares += dx * dx + dy * dy;
            }
            var candidateRms = Math.Sqrt(sumSquares / objects.Length);
            var rotationDiffDeg = RotationDifferenceDeg(chosenRotation, candidateRotation);
            var translationDiff = Math.Sqrt(
                Math.Pow(candidateTvec[0] - chosenTvec[0], 2) +
                Math.Pow(candidateTvec[1] - chosenTvec[1], 2) +
                Math.Pow(candidateTvec[2] - chosenTvec[2], 2));
            var translationScale = Math.Max(1.0, chosenTranslationNorm);
            if (rotationDiffDeg < 5.0 && translationDiff < translationScale * 1e-3) continue;
            alternatives.Add((candidateRms, rotationDiffDeg, translationDiff));
        }
        if (alternatives.Count == 0)
            return new PlanarAmbiguityResult(0, 0, 0, 0, 0, false);
        alternatives.Sort((left, right) => left.Rms.CompareTo(right.Rms));
        var best = alternatives[0];
        var ratio = best.Rms / Math.Max(chosenRms, 1e-6);
        var ambiguous = best.Rms <= Math.Max(chosenRms * 2.0, chosenRms + 5.0);
        return new PlanarAmbiguityResult(alternatives.Count, best.Rms, ratio, best.RotationDiffDeg, best.TranslationDiff, ambiguous);
    }

    internal static PoseUncertaintyResult EstimatePoseUncertainty(
        Point3f[] objects, IReadOnlyList<VisionPoint2D> imagePoints, double[] camera, double[] distortion,
        double[] rvecValues, double[] tvecValues, byte[] inlierMask)
    {
        var inlierIndices = new List<int>();
        for (var index = 0; index < objects.Length; index++)
            if (inlierMask[index] != 0) inlierIndices.Add(index);
        var translationStd = new double[3];
        var rotationStd = new double[3];
        var n = inlierIndices.Count;
        var dof = Math.Max(0, 2 * n - 6);
        if (n < 4 || dof <= 0)
            return new PoseUncertaintyResult(translationStd, rotationStd, 0, 0, 0, n, dof);
        var baseProjected = ProjectPoints(objects, camera, distortion, rvecValues, tvecValues);
        var ssr = 0d;
        foreach (var index in inlierIndices)
        {
            var dx = baseProjected[index].X - imagePoints[index].X;
            var dy = baseProjected[index].Y - imagePoints[index].Y;
            ssr += dx * dx + dy * dy;
        }
        var sigma2 = ssr / dof;
        var jacobian = new double[n * 2, 6];
        var translationScale = Math.Max(1.0, Math.Sqrt(tvecValues[0] * tvecValues[0] + tvecValues[1] * tvecValues[1] + tvecValues[2] * tvecValues[2]));
        for (var parameter = 0; parameter < 6; parameter++)
        {
            var perturbedRvec = (double[])rvecValues.Clone();
            var perturbedTvec = (double[])tvecValues.Clone();
            double epsilon;
            if (parameter < 3)
            {
                epsilon = 1e-6;
                perturbedRvec[parameter] += epsilon;
            }
            else
            {
                epsilon = 1e-5 * translationScale;
                perturbedTvec[parameter - 3] += epsilon;
            }
            var perturbed = ProjectPoints(objects, camera, distortion, perturbedRvec, perturbedTvec);
            for (var row = 0; row < n; row++)
            {
                var index = inlierIndices[row];
                jacobian[row * 2, parameter] = (perturbed[index].X - baseProjected[index].X) / epsilon;
                jacobian[row * 2 + 1, parameter] = (perturbed[index].Y - baseProjected[index].Y) / epsilon;
            }
        }
        var normal = new double[6, 6];
        for (var row = 0; row < n * 2; row++)
            for (var left = 0; left < 6; left++)
                for (var right = 0; right < 6; right++)
                    normal[left, right] += jacobian[row, left] * jacobian[row, right];
        var inverse = Invert6(normal);
        if (inverse is null)
            return new PoseUncertaintyResult(translationStd, rotationStd, 0, 0, Math.Sqrt(Math.Max(0, sigma2)), n, dof);
        var translationVariance = 0d;
        var rotationVariance = 0d;
        for (var index = 0; index < 3; index++)
        {
            rotationStd[index] = SafeStd(sigma2 * inverse[index, index]);
            translationStd[index] = SafeStd(sigma2 * inverse[index + 3, index + 3]);
            rotationVariance += Math.Pow(rotationStd[index], 2);
            translationVariance += Math.Pow(translationStd[index], 2);
        }
        return new PoseUncertaintyResult(
            translationStd, rotationStd, Math.Sqrt(Math.Max(0, translationVariance)),
            Math.Sqrt(Math.Max(0, rotationVariance)) * 180.0 / Math.PI,
            Math.Sqrt(Math.Max(0, sigma2)), n, dof);
    }

    private static double[] ReadRotation(Mat rotationMat)
    {
        var rotation = new double[9];
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                rotation[row * 3 + column] = rotationMat.At<double>(row, column);
        return rotation;
    }

    private static double RotationDeterminant(double[] rotation)
        => rotation[0] * (rotation[4] * rotation[8] - rotation[5] * rotation[7])
         - rotation[1] * (rotation[3] * rotation[8] - rotation[5] * rotation[6])
         + rotation[2] * (rotation[3] * rotation[7] - rotation[4] * rotation[6]);

    private static double RotationDifferenceDeg(double[] left, double[] right)
    {
        var trace = 0d;
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 3; column++)
                trace += left[row * 3 + column] * right[row * 3 + column];
        var cosine = Math.Clamp((trace - 1) / 2, -1, 1);
        return Math.Acos(cosine) * 180.0 / Math.PI;
    }

    private static double[,]? Invert6(double[,] matrix)
    {
        const int size = 6;
        var augmented = new double[size, size * 2];
        for (var row = 0; row < size; row++)
        {
            for (var column = 0; column < size; column++) augmented[row, column] = matrix[row, column];
            augmented[row, size + row] = 1;
        }
        for (var column = 0; column < size; column++)
        {
            var pivotRow = column;
            var pivotValue = Math.Abs(augmented[column, column]);
            for (var row = column + 1; row < size; row++)
            {
                var candidate = Math.Abs(augmented[row, column]);
                if (candidate > pivotValue) { pivotValue = candidate; pivotRow = row; }
            }
            if (!double.IsFinite(pivotValue) || pivotValue < 1e-14) return null;
            if (pivotRow != column)
            {
                for (var k = 0; k < size * 2; k++)
                    (augmented[column, k], augmented[pivotRow, k]) = (augmented[pivotRow, k], augmented[column, k]);
            }
            var pivot = augmented[column, column];
            for (var k = 0; k < size * 2; k++) augmented[column, k] /= pivot;
            for (var row = 0; row < size; row++)
            {
                if (row == column) continue;
                var factor = augmented[row, column];
                if (Math.Abs(factor) < 1e-18) continue;
                for (var k = 0; k < size * 2; k++) augmented[row, k] -= factor * augmented[column, k];
            }
        }
        var inverse = new double[size, size];
        for (var row = 0; row < size; row++)
            for (var column = 0; column < size; column++)
                inverse[row, column] = augmented[row, size + column];
        return inverse;
    }

    private static double SafeStd(double variance)
    {
        if (!double.IsFinite(variance) || variance <= 0) return 0;
        return Math.Min(Math.Sqrt(variance), 1e12);
    }

    private static bool TryProject(double[] h, VisionPoint2D point, out VisionPoint2D projected)
    {
        var denominator = h[6] * point.X + h[7] * point.Y + h[8];
        if (!double.IsFinite(denominator) || Math.Abs(denominator) < 1e-12)
        {
            projected = default;
            return false;
        }
        var x = (h[0] * point.X + h[1] * point.Y + h[2]) / denominator;
        var y = (h[3] * point.X + h[4] * point.Y + h[5]) / denominator;
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            projected = default;
            return false;
        }
        projected = new VisionPoint2D(x, y);
        return true;
    }

    private static (double ScaleX, double ScaleY, double RotationDeg, double SkewDeg) Decompose(
        double[] h, IReadOnlyList<VisionPoint2D> points)
    {
        double cx = 0, cy = 0;
        foreach (var point in points) { cx += point.X; cy += point.Y; }
        cx /= points.Count; cy /= points.Count;
        var w = h[6] * cx + h[7] * cy + h[8];
        if (Math.Abs(w) < 1e-12) return (0, 0, 0, 0);
        var numeratorX = h[0] * cx + h[1] * cy + h[2];
        var numeratorY = h[3] * cx + h[4] * cy + h[5];
        var denominator2 = w * w;
        var duDx = (h[0] * w - numeratorX * h[6]) / denominator2;
        var dvDx = (h[3] * w - numeratorY * h[6]) / denominator2;
        var duDy = (h[1] * w - numeratorX * h[7]) / denominator2;
        var dvDy = (h[4] * w - numeratorY * h[7]) / denominator2;
        var scaleX = Math.Sqrt(duDx * duDx + dvDx * dvDx);
        var scaleY = Math.Sqrt(duDy * duDy + dvDy * dvDy);
        var rotation = Math.Atan2(dvDx, duDx) * 180.0 / Math.PI;
        var dot = duDx * duDy + dvDx * dvDy;
        var cosine = scaleX > 1e-12 && scaleY > 1e-12 ? dot / (scaleX * scaleY) : 0;
        var angle = Math.Acos(Math.Clamp(cosine, -1, 1)) * 180.0 / Math.PI;
        return (scaleX, scaleY, rotation, 90.0 - angle);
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

    private static bool IsFiniteVector(Mat column)
    {
        var rows = column.Rows;
        for (var row = 0; row < rows; row++)
            if (!double.IsFinite(column.At<double>(row, 0))) return false;
        return true;
    }
}
