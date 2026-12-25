namespace VisionStudio.Algorithms.Contracts;

public interface IOpenCvAlgorithmBackend
{
    string GetVersionString();
}

public interface IJlVisionRuntimeBackend
{
    string GetSystemVersion();
    void ClearModelCache();
}

public interface IJlVisionImageOps
{
    void CvtColor(object sourceMat, object targetMat, int conversionCode);
    double Threshold(object sourceMat, object targetMat, double threshold, double maxValue, int thresholdType);
    void BitwiseNot(object sourceMat, object targetMat);
    void GaussianBlur(object sourceMat, object targetMat, int kernelWidth, int kernelHeight, double sigmaX, double sigmaY);
    void MedianBlur(object sourceMat, object targetMat, int kernel);
    void WarpAffine(object sourceMat, object targetMat, object matrix, int width, int height, int interpolation, int borderMode);
    float[] ApplyGainOffset(float[] values, int width, int height, double gain, double offset, CancellationToken ct);
    (double CenterX, double CenterY, double Width, double Height, double AngleDeg) FitEllipse(IReadOnlyList<(float X, float Y)> points);
}

public sealed record OnnxTensorMetadata(bool IsTensor, Type? ElementType, int[] Dimensions);

public sealed record OnnxModelMetadataInfo(
    string? GraphName,
    string? ProducerName,
    long Version,
    string? Description,
    IReadOnlyDictionary<string, string> CustomMetadataMap);

public interface IOnnxSessionHandle : IDisposable
{
    string ModelPath { get; }
    string ModelSha256 { get; }
    long ModelSizeBytes { get; }
    DateTime ModelLastWriteUtc { get; }
    string ExecutionProvider { get; }
    string? ProviderFallbackReason { get; }
    IReadOnlyDictionary<string, OnnxTensorMetadata> InputMetadata { get; }
    IReadOnlyDictionary<string, OnnxTensorMetadata> OutputMetadata { get; }
    OnnxModelMetadataInfo ModelMetadata { get; }
}

public sealed record OnnxPreparedTensor(float[] Values, int[] Dimensions, string InputName) : IDisposable
{
    public void Dispose() { }
}

public sealed record OnnxOutputTensorData(float[] Values, int[] Dimensions, string Name) : IDisposable
{
    public void Dispose() { }
}

public interface IOnnxInferenceBackend
{
    string GetVersionString();
    IOnnxSessionHandle LoadSession(string modelPath, string executionProvider);
    OnnxOutputTensorData[] RunInference(
        IOnnxSessionHandle session,
        OnnxPreparedTensor input,
        IReadOnlyList<string>? outputNames,
        string modelPath,
        CancellationToken cancellationToken);
}

public sealed record OcrRecognitionRequest(
    byte[] EncodedPngBytes,
    int ProcessedWidth,
    int ProcessedHeight,
    double Scale,
    double OffsetX,
    double OffsetY,
    string DataPath,
    string Language,
    string PsmMode,
    string OemMode,
    string Whitelist,
    string Blacklist,
    int Dpi);

public sealed record OcrRecognitionResult(
    string RawText,
    string TsvText,
    string BoxText,
    double MeanConfidence,
    bool EngineReused,
    IReadOnlyList<OcrTextParsing.OcrChar> LayoutChars,
    IReadOnlyList<string> Warnings);

public interface IOcrRecognitionBackend
{
    string GetVersionString();
    OcrRecognitionResult Recognize(OcrRecognitionRequest request, CancellationToken cancellationToken);
}

public sealed record HandEye3DSampleInput(double[] RobotToBase, double[] TargetToCamera);

public sealed record HandEye3DRejectionStep(int Round, int RejectedIndex, double BeforeRms, double AfterRms, double ImprovementRatio);

public sealed record HandEye3DSolveResult(
    double[] CameraToRobotMatrix,
    IReadOnlyList<int> KeptIndices,
    IReadOnlyList<int> RejectedIndices,
    IReadOnlyList<HandEye3DRejectionStep> RejectionHistory,
    string RejectionStopReason,
    int SolverCalls,
    double InitialRms,
    double FinalRms,
    double[] CrossCheckMatrix);

public sealed record StereoCalibrateInput(
    IReadOnlyList<double[][]> ObjectPointsPerPair,
    IReadOnlyList<double[][]> ImagePointsAPerPair,
    IReadOnlyList<double[][]> ImagePointsBPerPair,
    double[] CameraMatrixA,
    double[] DistCoeffsA,
    double[] CameraMatrixB,
    double[] DistCoeffsB,
    int ImageWidth,
    int ImageHeight);

public sealed record StereoCalibrateOutput(double[] MatrixAToB, double RmsError);

public sealed record DualCamPnPOutput(double[] TargetToCameraMatrix, double ReprojectionRmsPx);

public sealed record TriangulateReprojOutput(double MeanReprojectionPx, double MaxReprojectionPx, double ScaleDeviation);

public sealed record PointCloudCompare3DRequest(
    string PointCloudData,
    string PointCloudFormat,
    string ReferenceData,
    string ReferenceFormat,
    bool EnableRegistration,
    string RegistrationMode,
    double VoxelSize,
    int MaxIcpIterations,
    double InlierThreshold,
    double MinInlierRatio,
    double MinRegistrationQualityScore,
    double Tolerance,
    string Unit,
    double OcclusionRadius,
    double MinDensityRatio,
    int MaxHeatmapPoints,
    string ColorScale,
    int RandomSeed,
    double SensorNoiseSigma,
    double CalibrationTranslationRms,
    double CalibrationRotationRmsDeg,
    double LeverArm,
    double CoverageFactor,
    string CameraFrame = "Camera",
    string WorkpieceFrame = "Workpiece",
    string RobotFrame = "RobotBase",
    string? CalibrationId = null,
    string? CalibrationVersion = null,
    string? CadVersion = null,
    double MaxMissingPointRatio = 1.0,
    double MaxOutlierRatio = 1.0,
    string HeightMapMode = "cadNormalDeviation",
    double HeightMapGridResolution = 0.0,
    string HeightMapVoidFill = "none");

public sealed record PointCloudCompare3DResponse(
    bool Found,
    bool Passed,
    string? FailureCategory,
    string ReasonCode,
    string Reason,
    int SourcePointCount,
    int ReferencePointCount,
    double RegistrationQualityScore,
    double RegistrationRmse,
    double RegistrationInlierRatio,
    int RegistrationInlierCount,
    bool RegistrationConverged,
    int RegistrationIterations,
    double[] RegistrationTransform4x4,
    double MaxDeviation,
    double MeanDeviation,
    double MeanAbsDeviation,
    double StdDeviation,
    double PassRate,
    int OutOfToleranceCount,
    double OcclusionCoverageRatio,
    bool IsDensityAdequate,
    double MeanNearestNeighborSpacing,
    double LowDensityRatio,
    int OcclusionRegionCount,
    int AnomalyRegionCount,
    double CombinedStandardUncertainty,
    double ExpandedUncertainty,
    string UncertaintyKind,
    string DensityReportJson,
    string OcclusionRegionsJson,
    string AnomalyRegionsJson,
    string HeatmapJson,
    string UncertaintyReportJson,
    int InvalidPointCount = 0,
    double ValidPointRatio = 1.0,
    double MissingPointRatio = 0.0,
    double OutlierRatio = 0.0,
    int OutlierCount = 0,
    double PointCloudQualityScore = 0.0,
    double RegistrationMeanError = 0.0,
    double RegistrationMaxError = 0.0,
    double MaxPositiveDeviation = 0.0,
    double MaxNegativeDeviation = 0.0,
    double RmsDeviation = 0.0,
    double MedianAbsDeviation = 0.0,
    double P95AbsDeviation = 0.0,
    int WithinToleranceCount = 0,
    string CoordinateSystemJson = "{}",
    string HeightMapJson = "{}",
    string? CalibrationId = null,
    string? CalibrationVersion = null,
    string? CadVersion = null);

public sealed record CalibrationQualityReport3DInput(
    double TranslationRms,
    double RotationRmsDeg,
    double MaxTranslationError,
    double MaxRotationErrorDeg,
    double RobotTranslationSpan,
    int UsedSampleCount,
    int RejectedSampleCount,
    double? CrossCheckTranslationDelta,
    double? CrossCheckAngleDeltaDeg,
    string? UnitWarning);

public sealed record CalibrationQualityReport3DResult(
    double QualityScore,
    string Grade,
    bool IsProductionReady,
    string ReportJson);

public interface IThreeDAlgorithmBackend
{
    string GetVersionString();
    double[] SolveHandEye3DSubset(IReadOnlyList<HandEye3DSampleInput> samples, IReadOnlyList<int> indices, bool eyeInHand, string methodName);
    double[] SolveStereoCalibrate(
        IReadOnlyList<double[][]> objectPointsPerPair,
        IReadOnlyList<double[][]> imagePointsAPerPair,
        IReadOnlyList<double[][]> imagePointsBPerPair,
        double[] cameraMatrixA,
        double[] distCoeffsA,
        double[] cameraMatrixB,
        double[] distCoeffsB,
        int imageWidth,
        int imageHeight,
        CancellationToken ct);
    double[] SolvePnPMatrix(double[][] objectPoints, double[][] imagePoints, double[] cameraMatrix, double[] distCoeffs, int pairIndex, string camera);
    double ProjectRms(double[][] objectPoints, double[][] observedImagePoints, double[] pose4x4, double[] cameraMatrix3x3, double[] distortion);
    double TriangulatedScaleDeviation(
        double[][] objectPoints,
        double[][] imagePointsA,
        double[][] imagePointsB,
        double[] aToB4x4,
        double[] cameraMatrixA,
        double[] distCoeffsA,
        double[] cameraMatrixB,
        double[] distCoeffsB);
    PointCloudCompare3DResponse ComparePointCloud3D(PointCloudCompare3DRequest request, CancellationToken ct);
    CalibrationQualityReport3DResult BuildHandEyeQualityReport(CalibrationQualityReport3DInput input);
}
