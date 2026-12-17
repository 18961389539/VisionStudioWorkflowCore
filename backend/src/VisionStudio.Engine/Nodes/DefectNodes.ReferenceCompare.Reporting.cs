using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed partial class ReferenceCompareNode
{
    private sealed record DefectRecord(
        int Index, long Area, int X, int Y, int Width, int Height, string Grade, string Type,
        double CenterX, double CenterY, IReadOnlyList<VisionPoint2D> Contour,
        double MeanDifference, double MaxDifference, double SignedMeanDifference,
        double MeanSource, double MeanReference, double Confidence, double Score, string Status,
        bool TouchEdge, double Elongation, double Circularity, double FillRatio, string SourceRegion, bool InCriticalRegion);

    private sealed class DefectReport
    {
        public List<DefectRecord> Defects { get; } = [];
        public double MaxDefectArea { get; set; }
        public double TotalDefectArea { get; set; }
        public double MaxDefectScore { get; set; }
        public int WorstDefectId { get; set; } = -1;
        public string Grade { get; set; } = "none";
        public Dictionary<string, int> ClassCounts { get; } = new()
        {
            ["missing"] = 0, ["extra"] = 0, ["shifted"] = 0, ["scratch"] = 0, ["stain"] = 0,
            ["discoloration"] = 0, ["surfaceTexture"] = 0, ["registrationArtifact"] = 0, ["unknown"] = 0
        };
    }

    private static DefectReport BuildDefectReport(VisionRegion region, float[] differenceMap,
        float[] sourceValues, float[] referenceValues, Settings settings, byte[]? criticalMask,
        double maxValue, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var report = new DefectReport();
        var strong = settings.StrongThreshold > 0 ? settings.StrongThreshold : settings.Threshold;
        var guard = settings.GuardBandRatio;
        var index = 0;
        foreach (var component in region.Components)
        {
            token.ThrowIfCancellationRequested();
            long area = 0; int x = int.MaxValue, y = int.MaxValue, maxX = 0, maxY = 0;
            double sumX = 0, sumY = 0;
            foreach (var run in component.Runs)
            {
                var runLength = run.EndColumn - run.StartColumn + 1;
                area += runLength;
                x = Math.Min(x, run.StartColumn); maxX = Math.Max(maxX, run.EndColumn);
                y = Math.Min(y, run.Row); maxY = Math.Max(maxY, run.Row);
                sumX += (run.StartColumn + run.EndColumn) / 2.0 * runLength;
                sumY += run.Row * (double)runLength;
            }
            if (area <= 0) continue;
            var width = maxX - x + 1; var height = maxY - y + 1;
            var centerX = sumX / area; var centerY = sumY / area;

            double sumDiff = 0, maxDiff = 0, minDiff = double.MaxValue, sumSource = 0, sumReference = 0;
            double sumSigned = 0, minSigned = double.MaxValue, maxSigned = double.MinValue;
            long criticalHits = 0;
            foreach (var run in component.Runs)
            {
                for (var column = run.StartColumn; column <= run.EndColumn; column++)
                {
                    if (((column + run.Row) & 0x3FF) == 0) token.ThrowIfCancellationRequested();
                    var pixel = run.Row * region.Width + column;
                    var diff = differenceMap[pixel];
                    sumDiff += diff; if (diff > maxDiff) maxDiff = diff; if (diff < minDiff) minDiff = diff;
                    var src = sourceValues[pixel]; var rf = referenceValues[pixel];
                    sumSource += src; sumReference += rf;
                    var signed = src - rf; sumSigned += signed;
                    if (signed < minSigned) minSigned = signed; if (signed > maxSigned) maxSigned = signed;
                    if (criticalMask is not null && criticalMask[pixel] != 0) criticalHits++;
                }
            }
            var meanDiff = sumDiff / area; var meanSource = sumSource / area; var meanReference = sumReference / area;
            var signedMean = sumSigned / area;
            var inCritical = criticalMask is not null && criticalHits >= area * 0.5;

            var contour = ExtractComponentContour(component, x, y, width, height, region.Width, region.Height);
            double perimeter;
            if (contour.Count >= 2)
            {
                var contourPoints = contour.Select(point => new Point((int)Math.Round(point.X), (int)Math.Round(point.Y))).ToArray();
                perimeter = Cv2.ArcLength(contourPoints, true);
            }
            else perimeter = 2.0 * (width + height);
            var circularity = perimeter > 1e-9 ? Math.Clamp(4 * Math.PI * area / (perimeter * perimeter), 0, 1) : 0;
            var elongation = Math.Max(width, height) / (double)Math.Max(1, Math.Min(width, height));
            var fillRatio = Math.Clamp(area / (double)(width * height), 0, 1);
            var touchEdge = x <= 0 || y <= 0 || x + width >= region.Width || y + height >= region.Height;
            var aspect = elongation;
            var type = ClassifyDefect(touchEdge, aspect, fillRatio, circularity, area, meanDiff, strong,
                minSigned, maxSigned, signedMean, settings.MinArea);
            var grade = area >= settings.CriticalArea ? "critical" : area >= settings.MajorArea ? "major" : "minor";
            var contrastScore = Math.Clamp(meanDiff / Math.Max(1, strong * 3), 0, 1);
            var confidence = Math.Clamp(0.5 + 0.3 * contrastScore + 0.2 * Math.Min(1, area / Math.Max(1, settings.MinArea + 1)), 0, 1);
            var score = (area / Math.Max(1, settings.CriticalArea) * 0.7 + contrastScore * 0.3);
            if (inCritical) score *= settings.CriticalRegionWeight;
            score = Math.Clamp(score, 0, 10);
            var nearThreshold = maxDiff <= strong * (1 + guard)
                || meanDiff <= strong * (1 + guard)
                || settings.MinArea > 0 && area <= settings.MinArea * (1 + guard)
                || settings.MaxArea > 0 && area >= settings.MaxArea * (1 - guard)
                || Math.Abs(area - settings.MajorArea) <= settings.MajorArea * guard
                || Math.Abs(area - settings.CriticalArea) <= settings.CriticalArea * guard;
            var status = nearThreshold ? "uncertain" : "fail";
            var record = new DefectRecord(index, area, x, y, width, height, grade, type, centerX, centerY, contour,
                meanDiff, maxDiff, signedMean, meanSource, meanReference, confidence, score, status,
                touchEdge, elongation, circularity, fillRatio, inCritical ? "critical" : "domain", inCritical);
            report.Defects.Add(record);
            if (report.ClassCounts.ContainsKey(type)) report.ClassCounts[type]++; else report.ClassCounts[type] = 1;
            report.MaxDefectArea = Math.Max(report.MaxDefectArea, area);
            report.TotalDefectArea += area;
            if (score > report.MaxDefectScore || report.WorstDefectId < 0)
            {
                report.MaxDefectScore = score; report.WorstDefectId = index;
            }
            index++;
        }
        report.Grade = report.Defects.Count == 0 ? "none"
            : report.Defects.Any(item => item.Grade == "critical") ? "critical"
            : report.Defects.Any(item => item.Grade == "major") ? "major" : "minor";
        return report;
    }

    private static string ClassifyDefect(bool touchEdge, double aspect, double fillRatio, double circularity,
        long area, double meanDiff, double strong, double minSigned, double maxSigned, double signedMean, double minArea)
    {
        if (touchEdge && (meanDiff < strong * 2 || fillRatio < 0.3)) return "registrationArtifact";
        if (minSigned < -strong * 0.5 && maxSigned > strong * 0.5) return "shifted";
        if (aspect >= 4) return "scratch";
        if (aspect < 2.5 && fillRatio >= 0.45 && circularity >= 0.35)
            return meanDiff < strong * 2.5 ? "stain" : signedMean < 0 ? "missing" : signedMean > 0 ? "extra" : "unknown";
        if (area >= Math.Max(16, minArea * 3) && meanDiff < strong * 2 && aspect < 3) return "discoloration";
        if (fillRatio < 0.3 && aspect < 4) return "surfaceTexture";
        if (signedMean < 0) return "missing";
        if (signedMean > 0) return "extra";
        return "unknown";
    }

    private static List<VisionPoint2D> ExtractComponentContour(VisionRegionComponent component, int x, int y,
        int width, int height, int canvasWidth, int canvasHeight)
    {
        using var cell = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var run in component.Runs)
        {
            var row = run.Row - y;
            if ((uint)row >= (uint)height) continue;
            for (var column = run.StartColumn; column <= run.EndColumn; column++)
            {
                var col = column - x;
                if ((uint)col < (uint)width) cell.Set(row, col, (byte)255);
            }
        }
        Cv2.FindContours(cell, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0) return [];
        var best = contours.OrderByDescending(contour => contour.Length).First();
        var stride = Math.Max(1, (int)Math.Ceiling(best.Length / 256.0));
        var result = new List<VisionPoint2D>();
        for (var i = 0; i < best.Length; i += stride)
        {
            var pointX = Math.Clamp(best[i].X + x, 0, canvasWidth - 1);
            var pointY = Math.Clamp(best[i].Y + y, 0, canvasHeight - 1);
            result.Add(new VisionPoint2D(pointX, pointY));
        }
        return result;
    }

    private static double ComputeGlobalScore(float[] source, float[] reference, byte[] domainMask, double maxValue, CancellationToken token)
    {
        double sumA = 0, sumB = 0, sumAbs = 0; long count = 0;
        for (var i = 0; i < source.Length; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (domainMask[i] == 0) continue;
            sumA += source[i]; sumB += reference[i]; sumAbs += Math.Abs(source[i] - reference[i]); count++;
        }
        if (count == 0) return 1;
        var meanA = sumA / count; var meanB = sumB / count;
        double covariance = 0, varianceA = 0, varianceB = 0;
        for (var i = 0; i < source.Length; i++)
        {
            if (domainMask[i] == 0) continue;
            var da = source[i] - meanA; var db = reference[i] - meanB;
            covariance += da * db; varianceA += da * da; varianceB += db * db;
        }
        if (varianceA > 1e-9 && varianceB > 1e-9)
            return Math.Clamp((covariance / Math.Sqrt(varianceA * varianceB) + 1) / 2, 0, 1);
        return Math.Clamp(1 - sumAbs / count / Math.Max(1, maxValue), 0, 1);
    }

    private static object ToDefectJson(DefectRecord item) => new
    {
        index = item.Index,
        defectId = item.Index,
        type = item.Type,
        bbox = new { x = item.X, y = item.Y, width = item.Width, height = item.Height },
        area = item.Area,
        x = item.X,
        y = item.Y,
        width = item.Width,
        height = item.Height,
        center = new { x = Math.Round(item.CenterX, 3), y = Math.Round(item.CenterY, 3) },
        contour = item.Contour.Select(point => new { x = point.X, y = point.Y }).ToArray(),
        meanDifference = Math.Round(item.MeanDifference, 4),
        maxDifference = Math.Round(item.MaxDifference, 4),
        signedDifference = Math.Round(item.SignedMeanDifference, 4),
        sourceRegion = item.SourceRegion,
        referenceValue = Math.Round(item.MeanReference, 4),
        currentValue = Math.Round(item.MeanSource, 4),
        severity = item.Grade,
        grade = item.Grade,
        confidence = Math.Round(item.Confidence, 4),
        score = Math.Round(item.Score, 4),
        status = item.Status,
        elongation = Math.Round(item.Elongation, 3),
        circularity = Math.Round(item.Circularity, 4),
        fillRatio = Math.Round(item.FillRatio, 4),
        touchEdge = item.TouchEdge,
        inCriticalRegion = item.InCriticalRegion
    };

    private static Mat BuildDifferenceImage(float[] differenceMap, int width, int height, double maxValue, double threshold)
    {
        var max = 0d;
        foreach (var value in differenceMap) if (value > max) max = value;
        var scaleMax = Math.Max(1, max);
        var bytes = new byte[differenceMap.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            var normalized = Math.Clamp(differenceMap[i] / scaleMax * 255.0, 0, 255);
            bytes[i] = (byte)Math.Round(normalized);
        }
        var mat = new Mat(height, width, MatType.CV_8UC1);
        mat.SetArray(bytes);
        _ = maxValue; _ = threshold;
        return mat;
    }

    private static Mat ToOverlayByte(Mat source)
    {
        var result = new Mat();
        if (source.Depth() == MatType.CV_8U) { source.CopyTo(result); return result; }
        var scale = source.Depth() == MatType.CV_16U ? 255.0 / 65535.0
            : source.Depth() == MatType.CV_16S ? 255.0 / 32767.0
            : source.Depth() == MatType.CV_32F ? 1.0 : 1.0;
        source.ConvertTo(result, MatType.CV_8U, scale);
        return result;
    }

    private static Mat BuildReferenceOverlay(Mat sourceMat, VisionRegion region, List<DefectRecord> defects,
        ModelResult model, Settings settings, byte[]? criticalMask, int width, int height)
    {
        using var source8 = ToOverlayByte(sourceMat);
        using var grayOrBgr = new Mat();
        if (source8.Channels() == 1) Cv2.CvtColor(source8, grayOrBgr, ColorConversionCodes.GRAY2BGR);
        else if (source8.Channels() == 4) Cv2.CvtColor(source8, grayOrBgr, ColorConversionCodes.BGRA2BGR);
        else source8.CopyTo(grayOrBgr);
        var overlay = grayOrBgr.Clone();
        if (criticalMask is not null)
        {
            using var criticalMat = new Mat(height, width, MatType.CV_8UC1);
            criticalMat.SetArray(criticalMask);
            Cv2.FindContours(criticalMat, out Point[][] criticalContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var contour in criticalContours)
                Cv2.DrawContours(overlay, new[] { contour }, -1, new Scalar(0, 200, 0), 1);
        }
        foreach (var defect in defects)
        {
            var color = defect.Grade switch
            {
                "critical" => new Scalar(0, 0, 255),
                "major" => new Scalar(0, 165, 255),
                _ => new Scalar(0, 255, 255)
            };
            if (defect.Contour.Count >= 2)
            {
                var points = defect.Contour.Select(point => new Point((int)Math.Round(point.X), (int)Math.Round(point.Y))).ToArray();
                Cv2.Polylines(overlay, new[] { points }, true, color, 2);
            }
            else
            {
                Cv2.Rectangle(overlay, new Rect(defect.X, defect.Y, defect.Width, defect.Height), color, 2);
            }
            Cv2.PutText(overlay, $"{defect.Index}:{defect.Type}:{defect.Grade[0]}",
                new Point(Math.Max(0, defect.X), Math.Max(10, defect.Y - 2)),
                HersheyFonts.HersheySimplex, 0.35, color, 1, LineTypes.AntiAlias);
        }
        var info = $"mode={settings.RegistrationMode} q={model.Quality:F3} ov={model.OverlapRatio:F3} dx={model.ShiftX:F2} dy={model.ShiftY:F2} rot={model.RotationDeg:F2} scale={model.Scale:F3}";
        Cv2.PutText(overlay, info, new Point(2, height - 4), HersheyFonts.HersheySimplex, 0.35, new Scalar(255, 255, 255), 1, LineTypes.AntiAlias);
        _ = region;
        return overlay;
    }
}
