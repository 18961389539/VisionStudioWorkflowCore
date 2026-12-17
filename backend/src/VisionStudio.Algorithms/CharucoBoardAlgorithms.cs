using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using OpenCvSharp;
using OpenCvSharp.Aruco;

namespace VisionStudio.Algorithms;

/// <summary>ChArUco 打印板规格与内容指纹（板型 + 字典字节 + 版式）。</summary>
public sealed record CharucoBoardSpec(
    string Kind,
    int SquaresX,
    int SquaresY,
    double SquareLengthMm,
    double MarkerLengthMm,
    double BoardWidthMm,
    double BoardHeightMm,
    string Dictionary,
    bool LegacyPattern,
    int ExpectedMarkerCount,
    int ExpectedCornerCount,
    string DictionaryFingerprint,
    string BoardFingerprint);

/// <summary>检测到的 ArUco 标记四角与 ID（用于叠加与板型使用情况统计）。</summary>
public sealed record CharucoDetectedMarker(int Id, Point2f[] Corners);

/// <summary>当前视图中的标记使用情况：参与板型角点插值的标记（Active）与被跳过的标记（Skipped）。</summary>
public sealed record CharucoMarkerUsage(
    IReadOnlyList<CharucoDetectedMarker> Active,
    IReadOnlyList<CharucoDetectedMarker> Skipped);

/// <summary>板面方格覆盖情况：DetectedCorners == 0 为未覆盖，介于 0 与 TotalCorners 之间为部分覆盖。</summary>
public sealed record CharucoBoardCell(int Column, int Row, int DetectedCorners, int TotalCorners, Point2f[] Quad);

/// <summary>当前视图相对打印板型（板面投影、缺失角点、未覆盖板区）的几何诊断。</summary>
public sealed record CharucoBoardGuide(
    bool ProjectionAvailable,
    Point2f[] BoardOutline,
    IReadOnlyList<CharucoBoardCell> Cells,
    int[] MissingCornerIds,
    int UncoveredCellCount,
    int PartialCellCount);

/// <summary>单项质量检查结果；Status 为 pass / warn / fail。</summary>
public sealed record CharucoViewCheck(
    string Id,
    string Status,
    string? Reason,
    double? Actual,
    double? Threshold,
    string Message);

public sealed record CharucoOverlayRequest(
    Mat Gray,
    Point2f[] CharucoCorners,
    int[] CharucoIds,
    IReadOnlyList<CharucoDetectedMarker> ActiveMarkers,
    IReadOnlyList<CharucoDetectedMarker> SkippedMarkers,
    CharucoBoardGuide Guide,
    IReadOnlyList<string> LegendLines);

/// <summary>
/// ChArUco 标定板诊断算法（2026-12-17）：打印板规格/字典指纹、跳过标记、未覆盖板区投影与叠加渲染。
/// 全部基于 OpenCV 原生类型，放在算法层供 calibration.charuco 执行器调用。
/// </summary>
public static class CharucoBoardAlgorithms
{
    public static CharucoBoardSpec BuildSpec(
        Dictionary dictionary, string dictionaryName, int squaresX, int squaresY,
        double squareLengthMm, double markerLengthMm, bool legacyPattern, int expectedCornerCount)
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        var expectedMarkerCount = squaresX * squaresY / 2;
        var dictionaryFingerprint = DictionaryFingerprint(dictionary);
        var canonical = string.Join('|',
            "charuco",
            FormattableString.Invariant($"{squaresX}x{squaresY}"),
            squareLengthMm.ToString("R", CultureInfo.InvariantCulture),
            markerLengthMm.ToString("R", CultureInfo.InvariantCulture),
            dictionaryName,
            legacyPattern ? "legacy" : "standard",
            dictionaryFingerprint,
            FormattableString.Invariant($"corners={expectedCornerCount};markers={expectedMarkerCount}"));
        var boardFingerprint = HexSha256(Encoding.UTF8.GetBytes(canonical));
        return new CharucoBoardSpec(
            "charuco", squaresX, squaresY, squareLengthMm, markerLengthMm,
            squaresX * squareLengthMm, squaresY * squareLengthMm,
            dictionaryName, legacyPattern, expectedMarkerCount, expectedCornerCount,
            dictionaryFingerprint, boardFingerprint);
    }

    /// <summary>对字典实际标记位图（BytesList）+ 标记尺寸/纠错位数做 SHA-256，避免只凭字典名核对。</summary>
    public static string DictionaryFingerprint(Dictionary dictionary)
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        var bytesList = dictionary.BytesList;
        using var copy = bytesList.Clone();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var count = checked((int)(copy.Total() * copy.ElemSize()));
        var header = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), dictionary.MarkerSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), dictionary.MaxCorrectionBits);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), count);
        hash.AppendData(header);
        if (count > 0)
        {
            var buffer = new byte[count];
            Marshal.Copy(copy.Data, buffer, 0, count);
            hash.AppendData(buffer);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// 把检测到的标记分成“参与板型角点插值的标记”和“被板型跳过的标记”：
    /// 1) 板型检出的角点所依赖的最近标记（CharucoBoard.nearestMarkerIdx）记为 Active；
    /// 2) 其余已检出的标记（ID 超出当前板型、与板型几何不符导致无角点、或未参与任何角点插值）记为 Skipped；
    /// 3) 原始 ArUco 检出中未被 ChArUco 检测器保留的额外标记（未通过 CheckMarkers 或重复 ID）也记为 Skipped。
    /// 板尺寸/字典/版式配错时，操作员能在图上直接看到哪些标记被跳过，而不只是“角点为 0”。
    /// </summary>
    public static CharucoMarkerUsage FindMarkerUsage(
        CharucoBoard board, int[] matchedIds, Point2f[][] matchedCorners,
        int[] rawIds, Point2f[][] rawCorners, int[] charucoIds)
    {
        ArgumentNullException.ThrowIfNull(board);
        var nearest = board.GetNearestMarkerIdx();
        var usedMarkerIds = new HashSet<int>();
        foreach (var cornerId in charucoIds)
        {
            if (cornerId < 0 || cornerId >= nearest.Length) continue;
            foreach (var markerIndex in nearest[cornerId] ?? [])
                usedMarkerIds.Add(markerIndex);
        }

        var active = new List<CharucoDetectedMarker>();
        var skipped = new List<CharucoDetectedMarker>();
        var remainingById = new Dictionary<int, int>();
        var count = Math.Min(matchedIds.Length, matchedCorners.Length);
        for (var index = 0; index < count; index++)
        {
            var marker = new CharucoDetectedMarker(matchedIds[index], matchedCorners[index] ?? []);
            if (usedMarkerIds.Contains(marker.Id)) active.Add(marker);
            else skipped.Add(marker);
            remainingById[marker.Id] = remainingById.GetValueOrDefault(marker.Id) + 1;
        }
        // 原始检测里与已保留标记按 ID 一一配对后剩余的出现（重复 ID 或 CheckMarkers 剔除项）。
        var rawCount = Math.Min(rawIds.Length, rawCorners.Length);
        for (var index = 0; index < rawCount; index++)
        {
            var id = rawIds[index];
            if (remainingById.TryGetValue(id, out var left) && left > 0)
            {
                remainingById[id] = left - 1;
                continue;
            }
            skipped.Add(new CharucoDetectedMarker(id, rawCorners[index] ?? []));
        }
        return new CharucoMarkerUsage(active, skipped);
    }

    /// <summary>
    /// 用已检出角点与板坐标拟合单应，投影整板轮廓并统计未覆盖/部分覆盖板区。
    /// 角点不足 4 个或退化时不做投影，仍返回缺失角点列表（便于弱视图排查）。
    /// </summary>
    public static CharucoBoardGuide AnalyzeBoard(
        Point3f[] boardCorners, int squaresX, int squaresY, double squareLengthMm,
        Point2f[] charucoCorners, int[] charucoIds)
    {
        var expected = boardCorners.Length;
        var detected = new HashSet<int>();
        for (var index = 0; index < charucoIds.Length; index++)
            if (charucoIds[index] >= 0 && charucoIds[index] < expected) detected.Add(charucoIds[index]);
        var missing = Enumerable.Range(0, expected).Where(id => !detected.Contains(id)).ToArray();

        Mat? homography = null;
        try
        {
            var source = new List<Point2d>(charucoCorners.Length);
            var target = new List<Point2d>(charucoCorners.Length);
            var count = Math.Min(charucoIds.Length, charucoCorners.Length);
            for (var index = 0; index < count; index++)
            {
                var id = charucoIds[index];
                if (id < 0 || id >= expected) continue;
                source.Add(new Point2d(boardCorners[id].X, boardCorners[id].Y));
                target.Add(new Point2d(charucoCorners[index].X, charucoCorners[index].Y));
            }
            if (source.Count >= 4)
            {
                using var raw = Cv2.FindHomography(source, target, HomographyMethods.None, 3.0);
                if (raw is not null && !raw.Empty())
                {
                    homography = new Mat();
                    raw.ConvertTo(homography, MatType.CV_64F);
                }
            }

            var cells = new List<CharucoBoardCell>();
            Point2f[] outline = [];
            var projectionAvailable = homography is not null && homography.Size() == new Size(3, 3);
            if (projectionAvailable && homography is not null)
            {
                var width = squaresX * squareLengthMm;
                var height = squaresY * squareLengthMm;
                outline =
                [
                    Project(homography, 0, 0),
                    Project(homography, width, 0),
                    Project(homography, width, height),
                    Project(homography, 0, height)
                ];
                if (outline.Any(point => !float.IsFinite(point.X) || !float.IsFinite(point.Y)))
                {
                    projectionAvailable = false;
                    outline = [];
                }
            }
            if (projectionAvailable && homography is not null)
            {
                var cornerColumns = squaresX - 1;
                for (var row = 0; row < squaresY; row++)
                {
                    for (var column = 0; column < squaresX; column++)
                    {
                        var cornerIds = new List<int>(4);
                        for (var dy = 0; dy <= 1; dy++)
                        {
                            for (var dx = 0; dx <= 1; dx++)
                            {
                                var c = column + dx;
                                var r = row + dy;
                                if (c >= 1 && c <= squaresX - 1 && r >= 1 && r <= squaresY - 1)
                                    cornerIds.Add((r - 1) * cornerColumns + (c - 1));
                            }
                        }
                        var hit = cornerIds.Count(detected.Contains);
                        if (hit >= cornerIds.Count) continue;
                        var x0 = column * squareLengthMm;
                        var y0 = row * squareLengthMm;
                        var x1 = x0 + squareLengthMm;
                        var y1 = y0 + squareLengthMm;
                        var quad = new[]
                        {
                            Project(homography, x0, y0),
                            Project(homography, x1, y0),
                            Project(homography, x1, y1),
                            Project(homography, x0, y1)
                        };
                        if (quad.Any(point => !float.IsFinite(point.X) || !float.IsFinite(point.Y))) continue;
                        cells.Add(new CharucoBoardCell(column, row, hit, cornerIds.Count, quad));
                    }
                }
            }
            return new CharucoBoardGuide(
                projectionAvailable, outline, cells, missing,
                cells.Count(cell => cell.DetectedCorners == 0),
                cells.Count(cell => cell.DetectedCorners > 0));
        }
        finally
        {
            homography?.Dispose();
        }
    }

    public static Mat RenderOverlay(CharucoOverlayRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var overlay = new Mat();
        try
        {
            Cv2.CvtColor(request.Gray, overlay, ColorConversionCodes.GRAY2BGR);

            // 1) 未覆盖/部分覆盖板区：半透明填充 + 边框；整板轮廓用细线标出期望范围。
            if (request.Guide.ProjectionAvailable && request.Guide.Cells.Count > 0)
            {
                using var tint = new Mat(overlay.Size(), MatType.CV_8UC3, Scalar.All(0));
                using var mask = new Mat(overlay.Size(), MatType.CV_8UC1, Scalar.All(0));
                foreach (var cell in request.Guide.Cells)
                {
                    if (cell.Quad.Length < 3) continue;
                    var points = cell.Quad.Select(ToPoint).ToArray();
                    var color = cell.DetectedCorners == 0 ? new Scalar(0, 0, 220) : new Scalar(0, 140, 255);
                    Cv2.FillConvexPoly(tint, points, color);
                    Cv2.FillConvexPoly(mask, points, Scalar.All(255));
                }
                using var blended = new Mat();
                Cv2.AddWeighted(overlay, 0.68, tint, 0.32, 0, blended);
                blended.CopyTo(overlay, mask);
                foreach (var cell in request.Guide.Cells)
                {
                    if (cell.Quad.Length < 3) continue;
                    var color = cell.DetectedCorners == 0 ? new Scalar(0, 0, 255) : new Scalar(0, 140, 255);
                    Cv2.Polylines(overlay, [cell.Quad.Select(ToPoint).ToArray()], true, color, 1);
                }
            }
            if (request.Guide.ProjectionAvailable && request.Guide.BoardOutline.Length >= 3)
                Cv2.Polylines(overlay, [request.Guide.BoardOutline.Select(ToPoint).ToArray()], true, new Scalar(255, 160, 0), 1);

            // 2) 被 ChArUco 板跳过的标记（红/橙，标签 SKIP M{id}）与板采用的标记（绿）。
            foreach (var skipped in request.SkippedMarkers)
            {
                DrawMarker(overlay, skipped.Corners, skipped.Id, new Scalar(0, 0, 255), "SKIP M", 2);
                if (skipped.Corners.Length >= 3)
                {
                    var points = skipped.Corners.Select(ToPoint).ToArray();
                    Cv2.Line(overlay, points[0], points[2], new Scalar(0, 0, 255), 1);
                    if (points.Length >= 4) Cv2.Line(overlay, points[1], points[3], new Scalar(0, 0, 255), 1);
                }
            }
            for (var index = 0; index < request.ActiveMarkers.Count; index++)
            {
                var marker = request.ActiveMarkers[index];
                DrawMarker(overlay, marker.Corners, marker.Id, Scalar.LimeGreen, "M", 2);
            }

            // 3) ChArUco 角点与 ID：黑描边 + 黄字，保证浅色板面也能读清编号。
            for (var index = 0; index < request.CharucoCorners.Length; index++)
            {
                var point = request.CharucoCorners[index];
                var center = ToPoint(point);
                Cv2.Circle(overlay, center, 4, Scalar.Yellow, -1);
                Cv2.Circle(overlay, center, 5, Scalar.Black, 1);
                if (index >= request.CharucoIds.Length) continue;
                var label = request.CharucoIds[index].ToString(CultureInfo.InvariantCulture);
                var origin = new Point(center.X + 5, Math.Max(10, center.Y - 6));
                Cv2.PutText(overlay, label, origin, HersheyFonts.HersheySimplex, 0.45, Scalar.Black, 3);
                Cv2.PutText(overlay, label, origin, HersheyFonts.HersheySimplex, 0.45, Scalar.Yellow, 1);
            }

            // 4) 顶部图例：板规格 + 角点/标记覆盖率 + 质量结论。
            if (request.LegendLines.Count > 0)
                DrawLegend(overlay, request.LegendLines);
            return overlay;
        }
        catch
        {
            overlay.Dispose();
            throw;
        }
    }

    private static void DrawMarker(Mat overlay, Point2f[] corners, int id, Scalar color, string prefix, int thickness)
    {
        if (corners.Length == 0) return;
        var points = corners.Select(ToPoint).ToArray();
        if (points.Length >= 2) Cv2.Polylines(overlay, [points], true, color, thickness);
        var label = prefix + id.ToString(CultureInfo.InvariantCulture);
        var x = Math.Max(0, points.Min(point => point.X));
        var y = points.Min(point => point.Y) - 5;
        if (y < 10) y = points.Max(point => point.Y) + 12;
        var origin = new Point(x, y);
        Cv2.PutText(overlay, label, origin, HersheyFonts.HersheySimplex, 0.45, Scalar.Black, 3);
        Cv2.PutText(overlay, label, origin, HersheyFonts.HersheySimplex, 0.45, color, 1);
    }

    private static void DrawLegend(Mat overlay, IReadOnlyList<string> lines)
    {
        const double fontScale = 0.45;
        const int fontSize = 1;
        var maxWidth = 0;
        var lineHeight = 0;
        foreach (var line in lines)
        {
            var size = Cv2.GetTextSize(line, HersheyFonts.HersheySimplex, fontScale, fontSize, out var baseline);
            maxWidth = Math.Max(maxWidth, size.Width);
            lineHeight = Math.Max(lineHeight, size.Height + baseline + 2);
        }
        var width = Math.Min(overlay.Width, maxWidth + 14);
        var height = Math.Min(overlay.Height, lineHeight * lines.Count + 8);
        Cv2.Rectangle(overlay, new Rect(0, 0, width, height), new Scalar(24, 24, 24), -1);
        Cv2.Rectangle(overlay, new Rect(0, 0, width - 1, height - 1), new Scalar(90, 90, 90), 1);
        var y = 4;
        foreach (var line in lines)
        {
            var size = Cv2.GetTextSize(line, HersheyFonts.HersheySimplex, fontScale, fontSize, out var baseline);
            y += size.Height + 1;
            Cv2.PutText(overlay, line, new Point(7, y), HersheyFonts.HersheySimplex, fontScale, new Scalar(235, 235, 235), fontSize);
            y += baseline + 1;
        }
    }

    private static Point ToPoint(Point2f point) => new((int)Math.Round(point.X), (int)Math.Round(point.Y));

    private static Point2f Project(Mat homography, double x, double y)
    {
        var w = homography.At<double>(2, 0) * x + homography.At<double>(2, 1) * y + homography.At<double>(2, 2);
        if (Math.Abs(w) < 1e-12) return new Point2f(float.NaN, float.NaN);
        var px = (homography.At<double>(0, 0) * x + homography.At<double>(0, 1) * y + homography.At<double>(0, 2)) / w;
        var py = (homography.At<double>(1, 0) * x + homography.At<double>(1, 1) * y + homography.At<double>(1, 2)) / w;
        return new Point2f((float)px, (float)py);
    }

    private static string HexSha256(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}

/// <summary>
/// ChArUco 视图质量检查：把原先只报一个 qualityReason 的门限拆成可逐项展示的失败项清单。
/// 判定语义与 CalibrationViewQuality 保持一致，弱视图可同时得到覆盖不足、模糊、角点数不够等多项。
/// </summary>
public static class CharucoViewChecks
{
    public static IReadOnlyList<CharucoViewCheck> Evaluate(
        int markerCount, int minMarkers, int cornerCount, int minCorners, int expectedCorners, bool collinear,
        double blurVariance, double minBlurVariance, double coverageX, double coverageY, double minCoverage,
        int intrinsicsMinimumCorners)
    {
        var checks = new List<CharucoViewCheck>();

        if (markerCount < minMarkers)
            checks.Add(new("markers", "fail", "insufficient-markers", markerCount, minMarkers,
                $"Detected {markerCount} board marker(s), below minMarkers={minMarkers}. Check the printed dictionary and board layout."));
        else
            checks.Add(new("markers", "pass", null, markerCount, minMarkers, "Marker count passes."));

        if (cornerCount < minCorners)
            checks.Add(new("cornerCount", "fail", "insufficient-charuco-corners", cornerCount, minCorners,
                $"Detected {cornerCount} ChArUco corner(s), below minCorners={minCorners}. Show more of the board or lower minCorners."));
        else
            checks.Add(new("cornerCount", "pass", null, cornerCount, minCorners, "ChArUco corner count passes."));

        if (collinear)
            checks.Add(new("collinear", "fail", "collinear-charuco-corners", null, null,
                "Detected ChArUco corners are collinear and cannot define a board plane."));
        else
            checks.Add(new("collinear", "pass", null, null, null, "Corners define a board plane."));

        if (cornerCount == 0)
            checks.Add(new("completeness", "fail", "board-not-found", 0, expectedCorners,
                "Move the board fully into view, improve lighting contrast, and keep the plane mostly flat to the camera."));
        else if (cornerCount != expectedCorners)
            checks.Add(new("completeness", "fail", "incomplete-grid", cornerCount, expectedCorners,
                $"Detected {cornerCount}/{expectedCorners} corners. Fill the frame with a complete isolated board and avoid clutter."));
        else
            checks.Add(new("completeness", "pass", null, cornerCount, expectedCorners, "All board corners detected."));

        if (minBlurVariance > 0 && blurVariance < minBlurVariance)
            checks.Add(new("blur", "fail", "too-blurry", blurVariance, minBlurVariance,
                "Sharpen focus or reduce motion blur; Laplacian variance is below the configured gate."));
        else if (blurVariance < 80)
            checks.Add(new("blur", "warn", "soft-focus", blurVariance, 80,
                "Accepted with a warning: image looks soft. Prefer sharper views for lower RMS."));
        else
            checks.Add(new("blur", "pass", null, blurVariance, minBlurVariance > 0 ? minBlurVariance : 80, "Sharpness passes."));

        var minimumCoverage = Math.Min(coverageX, coverageY);
        if (minCoverage > 0 && (coverageX < minCoverage || coverageY < minCoverage))
            checks.Add(new("coverage", "fail", "low-coverage", minimumCoverage, minCoverage,
                "Move the board closer or tilt so corners cover more of the image; avoid tiny distant boards."));
        else if (minimumCoverage < 0.35)
            checks.Add(new("coverage", "warn", "marginal-coverage", minimumCoverage, 0.35,
                "Accepted with a warning: board covers little of the FOV. Capture additional views near the edges and corners."));
        else
            checks.Add(new("coverage", "pass", null, minimumCoverage, minCoverage > 0 ? minCoverage : 0.35, "Coverage passes."));

        if (cornerCount >= 3 && cornerCount < intrinsicsMinimumCorners)
            checks.Add(new("intrinsicsCorners", "warn", "intrinsics-minimum-corners", cornerCount, intrinsicsMinimumCorners,
                $"only {cornerCount} corners; intrinsic calibration needs at least {intrinsicsMinimumCorners}"));
        else
            checks.Add(new("intrinsicsCorners", "pass", null, cornerCount, intrinsicsMinimumCorners, "Enough corners for intrinsic calibration."));

        return checks;
    }
}
