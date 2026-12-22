using System.Text.Json;
using OpenCvSharp;
using OpenCvSharp.Aruco;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// ChArUco 标定板检测（calibration.charuco，2026-10-27）。
///
/// `calibration.detectBoard` 只支持整块棋盘/圆点阵，`recognition.aruco` 只识别单个标记；
/// ChArUco 板介于两者之间：用 ArUco 标记定位棋盘格角点，遮挡和部分可见时仍能提供高质量
/// 亚像素角点。本节点把检测到的角点按 id 映射到板坐标系，并追加到与
/// `calibration.cameraIntrinsics` 共用的 calibrationDataJson 视图列表。
///
/// 检测本身使用 OpenCV 5 CharucoDetector；质量门限复用 CalibrationViewQuality，保持与
/// chessboard 检测相同的模糊度/覆盖率语义，避免两条标定入口给出互相矛盾的视图判定。
///
/// 2026-12-17 诊断增强：叠加角点 ID / 被跳过的标记 / 未覆盖板区；输出逐项弱视图失败项
/// （failedChecks 与随视图落库的 Quality）；记录打印板规格与字典内容指纹，并在拼入多视图前
/// 核对累计视图的板元数据一致性。
/// </summary>
public sealed class CharucoBoardNode : IVisionNodeExecutor
{
    public string Type => "calibration.charuco";

    private const int IntrinsicsMinimumCorners = 6;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        if (source.Mat.Empty())
            throw new InvalidOperationException("calibration.charuco requires a non-empty image.");
        if (source.Mat.Channels() is not (1 or 3 or 4))
            throw new InvalidOperationException($"calibration.charuco supports 1, 3, or 4 channel images; received {source.Mat.Channels()}.");
        // ArUco 检测器只接受 8 位图。16 位相机是现场常规输入，先显式转换并说明；
        // 其他位深直接拒绝，而不是让原生检测器给出难以定位的异常。
        if (source.Mat.Depth() != MatType.CV_8U && source.Mat.Depth() != MatType.CV_16U)
            throw new InvalidOperationException(
                $"calibration.charuco.unsupportedDepth: detector requires 8-bit or 16-bit images; received {source.Mat.Depth()}. Convert with image.depthScale first.");

        var squaresX = node.GetInt("squaresX", 5);
        var squaresY = node.GetInt("squaresY", 7);
        if (squaresX is < 2 or > 30 || squaresY is < 2 or > 30)
            throw new InvalidOperationException("calibration.charuco squaresX and squaresY must be within 2..30.");
        var squareLength = node.GetDouble("squareLengthMm", 30);
        var markerLength = node.GetDouble("markerLengthMm", 15);
        if (!double.IsFinite(squareLength) || squareLength is < 0.1 or > 10000 ||
            !double.IsFinite(markerLength) || markerLength is < 0.1 or > 10000 ||
            markerLength >= squareLength)
            throw new InvalidOperationException("calibration.charuco requires squareLengthMm > markerLengthMm >= 0.1 and both within 10000 mm.");
        var dictionaryType = ArucoMarkerNode.ParseDictionary(node.GetString("dictionary", "Dict4X4_50"));
        var legacyPattern = node.GetBool("legacyPattern", false);
        var minCorners = node.GetInt("minCorners", 6);
        if (minCorners is < 3 or > 1000)
            throw new InvalidOperationException("calibration.charuco minCorners must be within 3..1000.");
        var minMarkers = node.GetInt("minMarkers", 1);
        if (minMarkers is < 0 or > 1000)
            throw new InvalidOperationException("calibration.charuco minMarkers must be within 0..1000.");
        var refineMarkers = node.GetBool("refineMarkers", true);
        var minBlur = node.GetDouble("minBlurVariance", 0);
        if (!double.IsFinite(minBlur) || minBlur < 0)
            throw new InvalidOperationException("calibration.charuco minBlurVariance must be finite and non-negative (0 disables).");
        var minCoverage = node.GetDouble("minCoverage", 0);
        if (!double.IsFinite(minCoverage) || minCoverage is < 0 or > 1)
            throw new InvalidOperationException("calibration.charuco minCoverage must be within 0..1 (0 disables).");
        var rejectWeak = node.GetBool("rejectWeakViews", false);

        using var dictionary = ArucoMarkerAlgorithms.PredefinedDictionary(dictionaryType);
        using var board = new CharucoBoard(squaresX, squaresY, (float)squareLength, (float)markerLength, dictionary, null);
        board.LegacyPattern = legacyPattern;
        var boardCorners = board.GetChessboardCorners();
        if (minCorners > boardCorners.Length)
            throw new InvalidOperationException(
                $"calibration.charuco minCorners={minCorners} exceeds the {boardCorners.Length} chessboard corners on a {squaresX}x{squaresY} board.");

        // 打印板规格与字典内容指纹随视图落库：后续视图拼入前先核对，防止同名参数不同
        // 字典内容/版式（或换板）的视图混进同一组内参标定。
        var spec = CharucoBoardAlgorithms.BuildSpec(
            dictionary, dictionaryType.ToString(), squaresX, squaresY, squareLength, markerLength, legacyPattern, boardCorners.Length);
        var boardInfo = new CameraCalibrationBoardInfo(
            "charuco", squaresX, squaresY, squareLength, markerLength, dictionaryType.ToString(), legacyPattern,
            spec.DictionaryFingerprint, spec.BoardFingerprint);

        var request = new CameraCalibrationRequest(source.Width, source.Height, []);
        var legacyBoardMetadata = false;
        var legacyFingerprintViews = 0;
        if (context.TryGetValue("calibrationDataJson", out var previous))
        {
            try
            {
                request = JsonSerializer.Deserialize<CameraCalibrationRequest>(previous.Require<string>("calibrationDataJson"), Json)
                    ?? throw new JsonException("empty request");
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("Invalid calibrationDataJson.", ex);
            }
            if (request.Views is null || request.Views.Count > 100)
                throw new InvalidOperationException("Accumulated ChArUco views must contain at most 100 views.");
            legacyBoardMetadata = CalibrationBoardMetadata.ValidatePrevious(
                request, boardInfo, source.Width, source.Height, Type, out legacyFingerprintViews);
            request = request with { Views = request.Views.ToList() };
        }

        using var gray = RecognitionImageHelpers.ToGray8(source.Mat);
        using var blurGray = gray.Clone();
        var blurVariance = CalibrationViewQuality.LaplacianVariance(blurGray);

        Point2f[] charucoCorners;
        int[] charucoIds;
        Point2f[][] markerCorners;
        int[] markerIds;
        using (var detector = new CharucoDetector(board))
        using (var charucoParameters = detector.GetCharucoParameters())
        {
            charucoParameters.MinMarkers = minMarkers;
            charucoParameters.TryRefineMarkers = refineMarkers;
            charucoParameters.CheckMarkers = true;
            detector.SetCharucoParameters(charucoParameters);
            detector.DetectBoard(gray, out charucoCorners, out charucoIds, out markerCorners, out markerIds);
        }
        cancellationToken.ThrowIfCancellationRequested();

        charucoCorners ??= [];
        charucoIds ??= [];
        markerCorners ??= [];
        markerIds ??= [];

        if (charucoIds.Length != charucoCorners.Length)
            throw new InvalidOperationException("calibration.charuco detector returned mismatched ChArUco corner and id counts.");
        if (charucoIds.Any(id => id < 0 || id >= boardCorners.Length) || charucoIds.Distinct().Count() != charucoIds.Length)
            throw new InvalidOperationException("calibration.charuco detector returned invalid or duplicate ChArUco ids.");

        // 原始 ArUco 检测与板型角点依赖关系用于识别被跳过的标记：ID 超出当前板型、板型几何
        // 不符导致无角点，或未参与任何角点插值的标记都会标红，正是打印板配置排查最需要的线索。
        Point2f[][] rawCorners;
        int[] rawIds;
        using (var rawDetector = new ArucoDetector(dictionary, new DetectorParameters(), new RefineParameters(10f, 3f, true)))
            rawDetector.DetectMarkers(gray, out rawCorners, out rawIds, out _);
        cancellationToken.ThrowIfCancellationRequested();
        var markerUsage = CharucoBoardAlgorithms.FindMarkerUsage(
            board, markerIds, markerCorners, rawIds ?? [], rawCorners ?? [], charucoIds);
        var collinear = AreCollinear(charucoCorners);
        var guide = CharucoBoardAlgorithms.AnalyzeBoard(boardCorners, squaresX, squaresY, squareLength, charucoCorners, charucoIds);

        CameraCalibrationView? candidateView = null;
        string? reason = null;
        CalibrationViewQuality.Report? quality = null;
        if (markerIds.Length < minMarkers)
        {
            reason = "insufficient-markers";
        }
        else if (charucoCorners.Length < minCorners)
        {
            reason = "insufficient-charuco-corners";
        }
        else if (collinear)
        {
            reason = "collinear-charuco-corners";
        }
        else
        {
            var objects = new List<List<double>>(charucoIds.Length);
            var images = new List<List<double>>(charucoCorners.Length);
            for (var index = 0; index < charucoCorners.Length; index++)
            {
                var objectPoint = boardCorners[charucoIds[index]];
                objects.Add([objectPoint.X, objectPoint.Y, objectPoint.Z]);
                images.Add([charucoCorners[index].X, charucoCorners[index].Y]);
            }
            candidateView = new CameraCalibrationView(objects, images, source.Width, source.Height, boardInfo);
            quality = CalibrationViewQuality.Evaluate(images, source.Width, source.Height,
                boardCorners.Length, blurVariance, minBlur, minCoverage);
        }
        quality ??= CalibrationViewQuality.Evaluate(charucoCorners.Select(point => new List<double> { point.X, point.Y }).ToList(),
            source.Width, source.Height, boardCorners.Length, blurVariance, minBlur, minCoverage);

        var checks = CharucoViewChecks.Evaluate(
            markerIds.Length, minMarkers, charucoCorners.Length, minCorners, boardCorners.Length, collinear,
            blurVariance, minBlur, quality.CoverageX, quality.CoverageY, minCoverage, IntrinsicsMinimumCorners);
        var failedChecks = checks.Where(check => check.Status != "pass").ToArray();
        var viewQuality = new CameraCalibrationViewQuality(
            quality.Verdict.ToString(), quality.Reason, quality.Guidance,
            charucoCorners.Length, boardCorners.Length, quality.CoverageX, quality.CoverageY, blurVariance,
            failedChecks.Select(check => new CameraCalibrationViewIssue(
                check.Id, check.Status, check.Reason ?? check.Id, check.Actual, check.Threshold, check.Message)).ToList());

        CameraCalibrationView? acceptedView = null;
        if (candidateView is not null)
        {
            var finalView = candidateView with { Quality = viewQuality };
            candidateView = finalView;
            if (rejectWeak && quality.Verdict == CalibrationViewQuality.Verdict.Fail)
            {
                reason = quality.Reason;
            }
            else
            {
                if (request.Views.Count >= 100)
                    throw new InvalidOperationException("Calibration view budget exceeded (100).");
                request.Views.Add(finalView);
                acceptedView = finalView;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();

        return ValueTask.FromResult(BuildResult(candidateView, acceptedView, reason, quality,
            charucoCorners, charucoIds, markerIds, markerCorners, markerUsage, guide, failedChecks, gray,
            request, blurVariance, spec, dictionaryType, collinear, rejectWeak, legacyBoardMetadata, legacyFingerprintViews,
            cancellationToken));
    }

    private NodeExecutorResult BuildResult(
        CameraCalibrationView? candidate, CameraCalibrationView? accepted, string? failReason, CalibrationViewQuality.Report quality,
        Point2f[] charucoCorners, int[] charucoIds, int[] markerIds, Point2f[][] markerCorners,
        CharucoMarkerUsage markerUsage, CharucoBoardGuide guide, IReadOnlyList<CharucoViewCheck> failedChecks,
        Mat gray, CameraCalibrationRequest request, double blurVariance, CharucoBoardSpec spec,
        PredefinedDictionaryType dictionaryType, bool collinear, bool rejectWeak, bool legacyMetadata,
        int legacyFingerprintViews, CancellationToken cancellationToken)
    {
        // Keep the candidate/viewJson available for diagnostics, but found means a usable
        // view was accepted. A weak-view rejection must not report success to flow consumers.
        var found = accepted is not null;
        // 内参标定至少需要 6 个角点；3..5 点视图可以积累，但不能被当作完整可用的标定视图。
        var acceptedCornerCount = candidate?.ImagePoints.Count ?? charucoCorners.Length;
        var insufficientForIntrinsics = acceptedCornerCount is >= 3 and < IntrinsicsMinimumCorners;
        var skippedIds = markerUsage.Skipped.Select(marker => marker.Id).ToArray();
        var failedCheckPayload = failedChecks.Select(check => new
        {
            id = check.Id,
            severity = check.Status,
            reason = check.Reason,
            actual = check.Actual,
            threshold = check.Threshold,
            message = check.Message
        }).ToArray();
        var boardSpecJson = JsonSerializer.Serialize(new
        {
            kind = spec.Kind,
            squaresX = spec.SquaresX,
            squaresY = spec.SquaresY,
            squareLengthMm = spec.SquareLengthMm,
            markerLengthMm = spec.MarkerLengthMm,
            boardWidthMm = spec.BoardWidthMm,
            boardHeightMm = spec.BoardHeightMm,
            dictionary = spec.Dictionary,
            legacyPattern = spec.LegacyPattern,
            expectedMarkerCount = spec.ExpectedMarkerCount,
            expectedCornerCount = spec.ExpectedCornerCount,
            dictionaryFingerprint = spec.DictionaryFingerprint,
            boardFingerprint = spec.BoardFingerprint
        }, Camel);
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(found),
            ["count"] = VisionValue.Integer(acceptedCornerCount),
            ["intrinsicsReady"] = VisionValue.Boolean(!insufficientForIntrinsics),
            ["charucoCorners"] = VisionValue.String(JsonSerializer.Serialize(charucoCorners.Select(point => new { x = point.X, y = point.Y }))),
            ["charucoIds"] = VisionValue.String(JsonSerializer.Serialize(charucoIds)),
            ["markerCount"] = VisionValue.Integer(markerIds.Length),
            ["calibrationDataJson"] = VisionValue.String(JsonSerializer.Serialize(request)),
            ["blurVariance"] = VisionValue.Double(blurVariance),
            ["coverageX"] = VisionValue.Double(quality.CoverageX),
            ["coverageY"] = VisionValue.Double(quality.CoverageY),
            ["quality"] = VisionValue.String(quality.Verdict.ToString()),
            ["failedChecks"] = VisionValue.String(JsonSerializer.Serialize(failedCheckPayload, Camel)),
            ["skippedMarkerIds"] = VisionValue.String(JsonSerializer.Serialize(skippedIds)),
            ["skippedMarkerCount"] = VisionValue.Integer(skippedIds.Length),
            ["uncoveredCellCount"] = VisionValue.Integer(guide.UncoveredCellCount),
            ["missingCornerIds"] = VisionValue.String(JsonSerializer.Serialize(guide.MissingCornerIds)),
            ["dictionaryFingerprint"] = VisionValue.String(spec.DictionaryFingerprint),
            ["boardFingerprint"] = VisionValue.String(spec.BoardFingerprint),
            ["boardSpec"] = VisionValue.String(boardSpecJson),
            ["diagnostics"] = VisionValue.String(CoordinateValidation.Diagnostics(
                Type,
                ("found", found),
                ("accepted", accepted is not null),
                ("count", candidate?.ImagePoints.Count ?? charucoCorners.Length),
                ("intrinsicsMinimumCorners", IntrinsicsMinimumCorners),
                ("insufficientForIntrinsics", insufficientForIntrinsics),
                ("intrinsicsWarning", insufficientForIntrinsics ? $"only {acceptedCornerCount} corners; intrinsic calibration needs at least {IntrinsicsMinimumCorners}" : null),
                ("markerCount", markerIds.Length),
                ("skippedMarkerCount", skippedIds.Length),
                ("skippedMarkerIds", skippedIds),
                ("views", request.Views.Count),
                ("dictionary", dictionaryType.ToString()),
                ("board", $"{spec.SquaresX}x{spec.SquaresY}"),
                ("blurVariance", blurVariance),
                ("coverageX", quality.CoverageX),
                ("coverageY", quality.CoverageY),
                ("quality", quality.Verdict.ToString()),
                ("qualityReason", quality.Reason),
                ("failedChecks", failedChecks.Select(check => new { id = check.Id, severity = check.Status, reason = check.Reason, actual = check.Actual, threshold = check.Threshold }).ToArray()),
                ("weakView", failedChecks.Count > 0),
                ("uncoveredCellCount", guide.UncoveredCellCount),
                ("partialCellCount", guide.PartialCellCount),
                ("missingCornerIds", guide.MissingCornerIds),
                ("boardProjectionAvailable", guide.ProjectionAvailable),
                ("collinear", collinear),
                ("reason", failReason),
                ("boardWidthMm", spec.BoardWidthMm),
                ("boardHeightMm", spec.BoardHeightMm),
                ("dictionaryFingerprint", spec.DictionaryFingerprint),
                ("boardFingerprint", spec.BoardFingerprint),
                ("legacyBoardMetadata", legacyMetadata),
                ("legacyFingerprintViews", legacyFingerprintViews)))
        };
        if (candidate is not null) outputs["viewJson"] = VisionValue.String(JsonSerializer.Serialize(candidate));

        var legend = new List<string>
        {
            $"ChArUco {spec.SquaresX}x{spec.SquaresY} {dictionaryType}  corners {charucoCorners.Length}/{spec.ExpectedCornerCount}  markers {markerUsage.Active.Count}/{spec.ExpectedMarkerCount}",
            $"skipped {skippedIds.Length}  uncovered {guide.UncoveredCellCount}  partial {guide.PartialCellCount}  quality {quality.Verdict}: {quality.Reason}"
        };
        var overlay = CharucoBoardAlgorithms.RenderOverlay(new CharucoOverlayRequest(
            gray, charucoCorners, charucoIds, markerUsage.Active, markerUsage.Skipped, guide, legend));
        try
        {
            var image = VisionImage.Own(overlay);
            overlay = null;
            outputs["overlay"] = VisionValue.Image(image);
            return NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                return new NodeExecutorResult(outputs, new Dictionary<string, object?>
                {
                    ["found"] = found,
                    ["accepted"] = accepted is not null,
                    ["count"] = candidate?.ImagePoints.Count ?? charucoCorners.Length,
                    ["intrinsicsReady"] = !insufficientForIntrinsics,
                    ["insufficientForIntrinsics"] = insufficientForIntrinsics,
                    ["markerCount"] = markerIds.Length,
                    ["skippedMarkerCount"] = skippedIds.Length,
                    ["uncoveredCellCount"] = guide.UncoveredCellCount,
                    ["failedCheckCount"] = failedChecks.Count,
                    ["failedChecks"] = failedChecks.Select(check => check.Reason ?? check.Id).ToArray(),
                    ["weakView"] = failedChecks.Count > 0,
                    ["views"] = request.Views.Count,
                    ["dictionary"] = dictionaryType.ToString(),
                    ["board"] = $"{spec.SquaresX}x{spec.SquaresY}",
                    ["dictionaryFingerprint"] = spec.DictionaryFingerprint,
                    ["boardFingerprint"] = spec.BoardFingerprint,
                    ["legacyFingerprintViews"] = legacyFingerprintViews,
                    ["reason"] = failReason,
                    ["blurVariance"] = blurVariance,
                    ["coverageX"] = quality.CoverageX,
                    ["coverageY"] = quality.CoverageY,
                    ["quality"] = quality.Verdict.ToString(),
                    ["qualityReason"] = quality.Reason,
                    ["guidance"] = quality.Guidance,
                    ["rejectWeakViews"] = rejectWeak,
                    ["legacyBoardMetadata"] = legacyMetadata,
                    ["algorithmBackend"] = "opencv",
                    ["calibrationBackend"] = "opencv",
                    ["diagnostics"] = outputs["diagnostics"].Require<string>("diagnostics")
                });
            }, cancellationToken);
        }
        finally
        {
            overlay?.Dispose();
        }
    }

    /// <summary>
    /// Managed collinearity gate. CharucoBoard.CheckCharucoCornersCollinear crashed inside
    /// OpenCvSharp5 with a CV_32FC2 Mat in this build, so the node keeps the same safety rule
    /// (all corners must not lie on one line) without calling that native entry point.
    /// </summary>
    private static bool AreCollinear(Point2f[] points)
    {
        if (points.Length < 3) return false;
        var first = points[0];
        var last = points[^1];
        var dx = (double)last.X - first.X;
        var dy = (double)last.Y - first.Y;
        var norm = Math.Sqrt(dx * dx + dy * dy);
        if (norm < 1e-6) return false;
        foreach (var point in points)
        {
            var distance = Math.Abs((point.X - (double)first.X) * dy - (point.Y - (double)first.Y) * dx) / norm;
            if (distance > 0.5) return false;
        }
        return true;
    }
}
