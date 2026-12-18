using OpenCvSharp;

namespace VisionStudio.Algorithms.ThreeD;

public sealed class ThreeDAlgorithmPackage : IVisionAlgorithmPackage, IThreeDAlgorithmBackend
{
    public AlgorithmPackageDescriptor Descriptor { get; } = new(
        Id: AlgorithmPackageIds.ThreeD,
        DisplayName: "VisionStudio 3D & Stereo Calibration",
        Version: "0.63.0",
        Tier: AlgorithmLicenseTier.Commercial,
        RequiresCommercialLicense: true,
        SupportedPlatforms: ["*"],
        Description: "Commercial 3D hand-eye calibration, dual-camera stereo extrinsics, PnP, triangulation and scale verification.");

    public void RegisterBackends(AlgorithmPackageRegistry registry) =>
        registry.SetBackend<IThreeDAlgorithmBackend>(AlgorithmPackageIds.ThreeD, this);

    public string ProbeNativeRuntime() => GetVersionString();

    public string GetVersionString() =>
        Cv2.GetVersionString() ?? throw new InvalidOperationException("OpenCV returned no native version for 3D backend.");

    public double[] SolveHandEye3DSubset(
        IReadOnlyList<HandEye3DSampleInput> samples,
        IReadOnlyList<int> indices,
        bool eyeInHand,
        string methodName)
    {
        var method = methodName.Trim().ToUpperInvariant() switch
        {
            "TSAI" => HandEyeCalibrationMethod.TSAI,
            "PARK" => HandEyeCalibrationMethod.PARK,
            "HORAUD" => HandEyeCalibrationMethod.HORAUD,
            "ANDREFF" => HandEyeCalibrationMethod.ANDREFF,
            "DANIILIDIS" => HandEyeCalibrationMethod.DANIILIDIS,
            _ => throw new InvalidOperationException("method must be TSAI, PARK, HORAUD, ANDREFF, or DANIILIDIS.")
        };

        var mats = new List<Mat>(indices.Count * 4);
        try
        {
            var robotRotations = new List<Mat>(indices.Count);
            var robotTranslations = new List<Mat>(indices.Count);
            var targetRotations = new List<Mat>(indices.Count);
            var targetTranslations = new List<Mat>(indices.Count);
            foreach (var index in indices)
            {
                var sample = samples[index];
                var robot = eyeInHand ? sample.RobotToBase : Inverse(sample.RobotToBase);
                var robotR = ToRotationMat(robot);
                var robotT = ToTranslationMat(robot);
                var targetR = ToRotationMat(sample.TargetToCamera);
                var targetT = ToTranslationMat(sample.TargetToCamera);
                robotRotations.Add(robotR);
                robotTranslations.Add(robotT);
                targetRotations.Add(targetR);
                targetTranslations.Add(targetT);
                mats.AddRange([robotR, robotT, targetR, targetT]);
            }

            using var outputRotation = new Mat();
            using var outputTranslation = new Mat();
            Cv2.CalibrateHandEye(robotRotations, robotTranslations, targetRotations, targetTranslations,
                outputRotation, outputTranslation, method);
            if (outputRotation.Empty() || outputTranslation.Empty())
                throw new InvalidOperationException("OpenCV returned an empty 3D hand-eye solution; collect more varied poses.");

            var cameraToRobot = Identity();
            for (var row = 0; row < 3; row++)
            for (var col = 0; col < 3; col++)
                cameraToRobot[row * 4 + col] = outputRotation.At<double>(row, col);
            cameraToRobot[3] = outputTranslation.At<double>(0, 0);
            cameraToRobot[7] = outputTranslation.Rows == 3 ? outputTranslation.At<double>(1, 0) : outputTranslation.At<double>(0, 1);
            cameraToRobot[11] = outputTranslation.Rows == 3 ? outputTranslation.At<double>(2, 0) : outputTranslation.At<double>(0, 2);
            return cameraToRobot;
        }
        finally
        {
            foreach (var mat in mats) mat.Dispose();
        }
    }

    public double[] SolveStereoCalibrate(
        IReadOnlyList<double[][]> objectPointsPerPair,
        IReadOnlyList<double[][]> imagePointsAPerPair,
        IReadOnlyList<double[][]> imagePointsBPerPair,
        double[] cameraMatrixA,
        double[] distCoeffsA,
        double[] cameraMatrixB,
        double[] distCoeffsB,
        int imageWidth,
        int imageHeight,
        CancellationToken ct)
    {
        var objectPoints = new List<Mat>();
        var imagePointsA = new List<Mat>();
        var imagePointsB = new List<Mat>();
        try
        {
            for (var i = 0; i < objectPointsPerPair.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                objectPoints.Add(MatOfPoint3f(objectPointsPerPair[i]));
                imagePointsA.Add(MatOfPoint2f(imagePointsAPerPair[i]));
                imagePointsB.Add(MatOfPoint2f(imagePointsBPerPair[i]));
            }

            using var camMatA = MatFrom3x3(cameraMatrixA);
            using var camMatB = MatFrom3x3(cameraMatrixB);
            using var distMatA = MatFromDist(distCoeffsA);
            using var distMatB = MatFromDist(distCoeffsB);
            using var r = new Mat();
            using var t = new Mat();
            using var e = new Mat();
            using var f = new Mat();
            Cv2.StereoCalibrate(
                objectPoints, imagePointsA, imagePointsB,
                camMatA, distMatA, camMatB, distMatB,
                new Size(imageWidth, imageHeight),
                r, t, e, f,
                CalibrationFlags.FixIntrinsic);

            ct.ThrowIfCancellationRequested();
            if (r.Empty() || t.Empty())
                throw new InvalidOperationException("OpenCV StereoCalibrate returned an empty solution; check board coverage and pair count.");

            var matrix = Identity();
            for (var row = 0; row < 3; row++)
            for (var col = 0; col < 3; col++)
                matrix[row * 4 + col] = r.At<double>(row, col);
            matrix[3] = t.At<double>(0, 0);
            matrix[7] = t.Rows == 3 ? t.At<double>(1, 0) : t.At<double>(0, 1);
            matrix[11] = t.Rows == 3 ? t.At<double>(2, 0) : t.At<double>(0, 2);
            return matrix;
        }
        finally
        {
            foreach (var mat in objectPoints.Concat(imagePointsA).Concat(imagePointsB)) mat.Dispose();
        }
    }

    public double[] SolvePnPMatrix(double[][] objectPoints, double[][] imagePoints, double[] cameraMatrix, double[] distCoeffs, int pairIndex, string camera)
    {
        using var cameraMat = MatFrom3x3(cameraMatrix);
        using var distMat = MatFromDist(distCoeffs);
        using var rvec = new Mat();
        using var tvec = new Mat();
        using var objectMat = MatOfPoint3f(objectPoints);
        using var imageMat = MatOfPoint2f(imagePoints);
        try
        {
            Cv2.SolvePnP(objectMat, imageMat, cameraMat, distMat, rvec, tvec);
        }
        catch (OpenCVException ex)
        {
            throw new InvalidOperationException($"SolvePnP failed for pair {pairIndex} camera {camera}: {ex.Message}", ex);
        }
        if (rvec.Empty() || tvec.Empty())
            throw new InvalidOperationException($"SolvePnP failed for pair {pairIndex} camera {camera}; check points and intrinsics.");

        using var rotation = new Mat();
        Cv2.Rodrigues(rvec, rotation);
        var matrix = Identity();
        for (var row = 0; row < 3; row++)
        for (var col = 0; col < 3; col++)
            matrix[row * 4 + col] = rotation.At<double>(row, col);
        matrix[3] = tvec.At<double>(0, 0);
        matrix[7] = tvec.At<double>(1, 0);
        matrix[11] = tvec.At<double>(2, 0);
        return matrix;
    }

    public double ProjectRms(double[][] objectPoints, double[][] observedImagePoints, double[] pose4x4, double[] cameraMatrix3x3, double[] distortion)
    {
        var objects = objectPoints.Select(p => new Point3f((float)p[0], (float)p[1], (float)p[2])).ToArray();
        var observed = observedImagePoints.Select(p => new Point2f((float)p[0], (float)p[1])).ToArray();
        var rvec = RodriguesOf(pose4x4);
        var tvec = new[] { pose4x4[3], pose4x4[7], pose4x4[11] };
        var matrix = new double[3, 3];
        for (var row = 0; row < 3; row++)
        for (var col = 0; col < 3; col++)
            matrix[row, col] = cameraMatrix3x3[row * 3 + col];

        Cv2.ProjectPoints(objects, rvec, tvec, matrix, distortion, out Point2f[] projected, out _, 0);
        double sum = 0;
        for (var i = 0; i < observed.Length; i++)
        {
            var dx = projected[i].X - observed[i].X;
            var dy = projected[i].Y - observed[i].Y;
            sum += dx * dx + dy * dy;
        }
        return Math.Sqrt(sum / observed.Length);
    }

    public double TriangulatedScaleDeviation(
        double[][] objectPoints,
        double[][] imagePointsA,
        double[][] imagePointsB,
        double[] aToB4x4,
        double[] cameraMatrixA,
        double[] distCoeffsA,
        double[] cameraMatrixB,
        double[] distCoeffsB)
    {
        var objects = objectPoints.Select(p => new Point3f((float)p[0], (float)p[1], (float)p[2])).ToArray();
        var imageA = imagePointsA.Select(p => new Point2f((float)p[0], (float)p[1])).ToArray();
        var imageB = imagePointsB.Select(p => new Point2f((float)p[0], (float)p[1])).ToArray();

        var normalizedA = Normalize(imageA, cameraMatrixA, distCoeffsA);
        var normalizedB = Normalize(imageB, cameraMatrixB, distCoeffsB);
        using var pointsA = new Mat(2, objects.Length, MatType.CV_64FC1);
        using var pointsB = new Mat(2, objects.Length, MatType.CV_64FC1);
        for (var i = 0; i < objects.Length; i++)
        {
            pointsA.Set(0, i, normalizedA[i].X);
            pointsA.Set(1, i, normalizedA[i].Y);
            pointsB.Set(0, i, normalizedB[i].X);
            pointsB.Set(1, i, normalizedB[i].Y);
        }
        using var projectionA = new Mat(3, 4, MatType.CV_64FC1, Scalar.All(0));
        projectionA.Set(0, 0, 1.0);
        projectionA.Set(1, 1, 1.0);
        projectionA.Set(2, 2, 1.0);
        using var projectionB = new Mat(3, 4, MatType.CV_64FC1);
        for (var row = 0; row < 3; row++)
        {
            for (var col = 0; col < 3; col++) projectionB.Set(row, col, aToB4x4[row * 4 + col]);
            projectionB.Set(row, 3, aToB4x4[row * 4 + 3]);
        }
        using var points4d = new Mat();
        Cv2.TriangulatePoints(projectionA, projectionB, pointsA, pointsB, points4d);
        var reconstructed = new Point3d[objects.Length];
        var rowsAreHomogeneous = points4d.Rows == 4;
        for (var i = 0; i < objects.Length; i++)
        {
            double x, y, z, w;
            if (rowsAreHomogeneous)
            {
                x = points4d.At<double>(0, i);
                y = points4d.At<double>(1, i);
                z = points4d.At<double>(2, i);
                w = points4d.At<double>(3, i);
            }
            else
            {
                x = points4d.At<double>(i, 0);
                y = points4d.At<double>(i, 1);
                z = points4d.At<double>(i, 2);
                w = points4d.At<double>(i, 3);
            }
            if (Math.Abs(w) < 1e-12) throw new InvalidOperationException("Triangulation returned a point at infinity.");
            reconstructed[i] = new Point3d(x / w, y / w, z / w);
        }

        var step = Math.Max(1, objects.Length / 12);
        var selected = new List<int>();
        for (var i = 0; i < objects.Length && selected.Count < 12; i += step) selected.Add(i);
        if (selected[^1] != objects.Length - 1) selected.Add(objects.Length - 1);

        double sum = 0;
        var samples = 0;
        for (var i = 0; i < selected.Count; i++)
        for (var j = i + 1; j < selected.Count; j++)
        {
            var left = selected[i];
            var right = selected[j];
            var objectDistance = Distance(objects[left], objects[right]);
            if (objectDistance < 1e-6) continue;
            var reconstructedDistance = Distance(reconstructed[left], reconstructed[right]);
            if (!double.IsFinite(reconstructedDistance)) continue;
            var relative = reconstructedDistance / objectDistance - 1;
            sum += relative * relative;
            samples++;
        }
        if (samples == 0) throw new InvalidOperationException("No finite point pairs were available for the scale check.");
        return Math.Sqrt(sum / samples);
    }

    private static double[] RodriguesOf(double[] pose)
    {
        using var rotation = new Mat(3, 3, MatType.CV_64FC1);
        for (var row = 0; row < 3; row++)
        for (var col = 0; col < 3; col++)
            rotation.Set(row, col, pose[row * 4 + col]);
        using var rvec = new Mat();
        Cv2.Rodrigues(rotation, rvec);
        return rvec.Rows == 3
            ? [rvec.At<double>(0, 0), rvec.At<double>(1, 0), rvec.At<double>(2, 0)]
            : [rvec.At<double>(0, 0), rvec.At<double>(0, 1), rvec.At<double>(0, 2)];
    }

    private static Point2d[] Normalize(Point2f[] points, double[] camera, double[] distortion)
    {
        using var source = new Mat(points.Length, 1, MatType.CV_64FC2);
        for (var i = 0; i < points.Length; i++) source.Set(i, 0, new Vec2d(points[i].X, points[i].Y));
        using var destination = new Mat();
        using var cameraMat = MatFrom3x3(camera);
        using var distortionMat = MatFromDist(distortion);
        Cv2.UndistortPoints(source, destination, cameraMat, distortionMat);
        var normalized = new Point2d[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var point = destination.At<Vec2d>(i, 0);
            normalized[i] = new Point2d(point.Item0, point.Item1);
        }
        return normalized;
    }

    private static Mat MatOfPoint3f(double[][] points)
    {
        var mat = new Mat(points.Length, 1, MatType.CV_32FC3);
        for (var i = 0; i < points.Length; i++)
            mat.Set(i, 0, new Vec3f((float)points[i][0], (float)points[i][1], (float)points[i][2]));
        return mat;
    }

    private static Mat MatOfPoint2f(double[][] points)
    {
        var mat = new Mat(points.Length, 1, MatType.CV_32FC2);
        for (var i = 0; i < points.Length; i++)
            mat.Set(i, 0, new Vec2f((float)points[i][0], (float)points[i][1]));
        return mat;
    }

    private static Mat MatFrom3x3(double[] values)
    {
        var mat = new Mat(3, 3, MatType.CV_64FC1);
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
            mat.Set(r, c, values[r * 3 + c]);
        return mat;
    }

    private static Mat MatFromDist(double[] values)
    {
        var mat = new Mat(1, values.Length, MatType.CV_64FC1);
        for (var i = 0; i < values.Length; i++) mat.Set(0, i, values[i]);
        return mat;
    }

    private static Mat ToRotationMat(double[] t)
    {
        var mat = new Mat(3, 3, MatType.CV_64FC1);
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
            mat.Set(r, c, t[r * 4 + c]);
        return mat;
    }

    private static Mat ToTranslationMat(double[] t)
    {
        var mat = new Mat(3, 1, MatType.CV_64FC1);
        mat.Set(0, 0, t[3]);
        mat.Set(1, 0, t[7]);
        mat.Set(2, 0, t[11]);
        return mat;
    }

    private static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    private static double[] Inverse(double[] t)
    {
        var result = Identity();
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
            result[r * 4 + c] = t[c * 4 + r];
        for (var r = 0; r < 3; r++)
            result[r * 4 + 3] = -(result[r * 4] * t[3] + result[r * 4 + 1] * t[7] + result[r * 4 + 2] * t[11]);
        return result;
    }

    private static double Distance(Point3f left, Point3f right) =>
        Math.Sqrt((left.X - right.X) * (left.X - right.X) + (left.Y - right.Y) * (left.Y - right.Y) + (left.Z - right.Z) * (left.Z - right.Z));

    private static double Distance(Point3d left, Point3d right) =>
        Math.Sqrt((left.X - right.X) * (left.X - right.X) + (left.Y - right.Y) * (left.Y - right.Y) + (left.Z - right.Z) * (left.Z - right.Z));
}
