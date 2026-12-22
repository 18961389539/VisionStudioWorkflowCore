using OpenCvSharp;
using OpenCvSharp.Aruco;

namespace VisionStudio.Algorithms;

/// <summary>ArUco 检测与位姿解算结果（点/ID/置信度/被拒候选）。</summary>
internal sealed record ArucoDetectionResult(
    Point2f[][] Corners,
    int[] Ids,
    float[] Confidences,
    Point2f[][] Rejected);

/// <summary>
/// ArUco 识别与 ChArUco 标定板的 OpenCV Aruco 细节：字典/检测器构造、PnP 解算、旋转向量转矩阵与重投影。
/// 节点执行层只保留参数解析、过滤策略与输出组装，算法层负责检测和几何计算。
/// </summary>
internal static class ArucoMarkerAlgorithms
{
    public static Dictionary PredefinedDictionary(PredefinedDictionaryType dictionaryType)
        => Cv2.Aruco.GetPredefinedDictionary(dictionaryType);

    public static ArucoDetectionResult DetectMarkers(
        Mat gray, PredefinedDictionaryType dictionaryType, DetectorParameters parameters, CancellationToken cancellationToken)
    {
        using var dictionary = PredefinedDictionary(dictionaryType);
        using var detector = new ArucoDetector(dictionary, parameters, new RefineParameters(10f, 3f, true));
        detector.DetectMarkersWithConfidence(gray, out var corners, out var ids, out var confidences, out var rejected);
        cancellationToken.ThrowIfCancellationRequested();
        return new ArucoDetectionResult(corners ?? [], ids ?? [], confidences ?? [], rejected ?? []);
    }

    /// <summary>标记角点 PnP 位姿解算（迭代法）；无解返回 false，rvec/tvec 单位为与标定一致的相机系。</summary>
    public static bool TrySolvePnP(
        Mat objectMat, Mat imageMat, Mat cameraMat, Mat distMat,
        out double[] rvec, out double[] tvec, out double[,] rotation)
    {
        rvec = [];
        tvec = [];
        rotation = new double[3, 3];
        using var rvecMat = new Mat();
        using var tvecMat = new Mat();
        Cv2.SolvePnP(objectMat, imageMat, cameraMat, distMat, rvecMat, tvecMat, false, SolvePnPMethod.Iterative);
        if (rvecMat.Empty() || tvecMat.Empty()) return false;
        rvecMat.GetArray(out rvec);
        tvecMat.GetArray(out tvec);
        Cv2.Rodrigues(rvec, out rotation, out _);
        return true;
    }

    /// <summary>把 3D 标记角点按解算位姿重投影到图像平面（位姿保真检查）。</summary>
    public static Point2f[] ProjectPoints(
        Point3f[] points, double[] rvec, double[] tvec, double[,] cameraMatrix, double[] distortion)
    {
        Cv2.ProjectPoints(points, rvec, tvec, cameraMatrix, distortion, out Point2f[] reprojected, out _, 0);
        return reprojected;
    }
}
