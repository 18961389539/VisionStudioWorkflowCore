using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed record DefectRecord(
    int Index, long Area, int X, int Y, int Width, int Height, string Grade, string Type,
    double CenterX, double CenterY, IReadOnlyList<VisionPoint2D> Contour,
    double MeanDifference, double MaxDifference, double SignedMeanDifference,
    double MeanSource, double MeanReference, double Confidence, double Score, string Status,
    bool TouchEdge, double Elongation, double Circularity, double FillRatio, string SourceRegion, bool InCriticalRegion);

internal sealed class DefectReport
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

internal static class ReferenceDiffAnalyzer
{
    public static void ApplyMaskPostOperations(Mat mask, ReferenceCompareSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (settings.FillHoles)
            ReferenceCompareOperations.FillHoles(mask);
        if (settings.EdgeMarginPx > 0)
        {
            var marginX = Math.Min(settings.EdgeMarginPx, mask.Cols / 2);
            var marginY = Math.Min(settings.EdgeMarginPx, mask.Rows / 2);
            if (marginX > 0 || marginY > 0)
            {
                using var cleared = new Mat(mask.Size(), MatType.CV_8UC1, Scalar.All(0));
                var content = new Rect(marginX, marginY, mask.Cols - 2 * marginX, mask.Rows - 2 * marginY);
                using var source = new Mat(mask, content);
                using var target = new Mat(cleared, content);
                source.CopyTo(target);
                cleared.CopyTo(mask);
            }
        }
    }

    public static JlRegion Clean(JlRegion detected, int openSize, int closeSize)
    {
        JlRegion current = detected.CopyObj(1, -1);
        try
        {
            if (openSize > 0) { var next = current.OpeningRectangle1(openSize, openSize); current.Dispose(); current = next; }
            if (closeSize > 0) { var next = current.ClosingRectangle1(closeSize, closeSize); current.Dispose(); current = next; }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    public static DefectReport BuildDefectReport(
        VisionRegion region, float[] differenceMap, float[] sourceValues, float[] referenceValues,
        ReferenceCompareSettings settings, byte[]? criticalMask, double maxValue, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _ = maxValue;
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

            var contour = ReferenceCompareOperations.ExtractExternalContour(component, x, y, width, height, region.Width, region.Height);
            var perimeter = contour.Count >= 2
                ? ReferenceCompareOperations.ComputeContourPerimeter(contour)
                : 2.0 * (width + height);
            var circularity = perimeter > 1e-9 ? Math.Clamp(4 * Math.PI * area / (perimeter * perimeter), 0, 1) : 0;
            var elongation = Math.Max(width, height) / (double)Math.Max(1, Math.Min(width, height));
            var fillRatio = Math.Clamp(area / (double)(width * height), 0, 1);
            var touchEdge = x <= 0 || y <= 0 || x + width >= region.Width || y + height >= region.Height;
            var type = ClassifyDefect(touchEdge, elongation, fillRatio, circularity, area, meanDiff, strong,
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

    public static double ComputeGlobalScore(float[] source, float[] reference, byte[] domainMask, double maxValue, CancellationToken token)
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

    public static object ToDefectJson(DefectRecord item) => new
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

    public static Mat BuildDifferenceImage(float[] differenceMap, int width, int height, double maxValue, double threshold)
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

    public static Mat BuildReferenceOverlay(Mat sourceMat, VisionRegion region, List<DefectRecord> defects,
        ReferenceCompareModelResult model, ReferenceCompareSettings settings, byte[]? criticalMask, int width, int height)
    {
        using var source8 = ToOverlayByte(sourceMat);
        var overlay = ReferenceCompareOperations.EnsureBgr(source8);
        if (criticalMask is not null)
            ReferenceCompareOperations.DrawMaskContours(overlay, criticalMask, width, height, new Scalar(0, 200, 0), 1);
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

    public static Dictionary<string, VisionValue> BuildOutputs(
        IReadOnlyDictionary<string, VisionValue> baseOutputs, string defectsJson, string referenceRegistrationsJson,
        DefectReport report, int referenceCount, ReferenceCompareModelResult model, double maxZScore, double meanZScore,
        Mat heatmapMat, string modelVersion, string modelHash, string modelManifestJson,
        (int Count, double Fpr, double MaxZ, double MeanZ, bool Pass, string ReportJson) validation,
        string registrationStatus, string transformJson, double globalScore, string verdict, string reason,
        double sourceSaturatedRatio, double referenceSaturatedRatio, bool referenceValid, List<string> referenceIssues,
        List<string> referenceWarnings, string referenceValidationMode, Mat overlayMat, Mat diffImageMat,
        Mat alignedReferenceMat, string evidenceJson, ReferenceCompareSettings settings, int width, int height)
    {
        var outputs = new Dictionary<string, VisionValue>(baseOutputs)
        {
            ["defects"] = VisionValue.String(defectsJson),
            ["referenceRegistrationsJson"] = VisionValue.String(referenceRegistrationsJson),
            ["maxDefectArea"] = VisionValue.Double(report.MaxDefectArea),
            ["referenceSampleCount"] = VisionValue.Integer(referenceCount),
            ["acceptedTrainingSamples"] = VisionValue.Integer(model.AcceptedTrainingSamples),
            ["rejectedTrainingSamples"] = VisionValue.Integer(model.RejectedTrainingSamples),
            ["rejectedSampleIndicesJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(model.RejectedSampleIndices)),
            ["maxZScore"] = VisionValue.Double(maxZScore),
            ["meanZScore"] = VisionValue.Double(meanZScore),
            ["anomalyHeatmap"] = VisionValue.Image(VisionImage.Own(heatmapMat.Clone())),
            ["modelVersion"] = VisionValue.String(modelVersion),
            ["modelHash"] = VisionValue.String(modelHash),
            ["modelManifestJson"] = VisionValue.String(modelManifestJson),
            ["validationSampleCount"] = VisionValue.Integer(validation.Count),
            ["validationFalsePositiveRate"] = VisionValue.Double(validation.Fpr),
            ["validationMaxZScore"] = VisionValue.Double(validation.MaxZ),
            ["validationMeanZScore"] = VisionValue.Double(validation.MeanZ),
            ["validationPass"] = VisionValue.Boolean(validation.Pass),
            ["validationReportJson"] = VisionValue.String(validation.ReportJson),
            ["minValidReferenceCount"] = VisionValue.Integer(model.MinValidReferenceCount),
            ["maxValidReferenceCount"] = VisionValue.Integer(model.MaxValidReferenceCount),
            ["pixelsWithFewerReferences"] = VisionValue.Integer(model.PixelsWithFewerReferences),
            ["grade"] = VisionValue.String(report.Grade),
            ["registrationQuality"] = VisionValue.Double(model.Quality),
            ["registrationStatus"] = VisionValue.String(registrationStatus),
            ["overlapRatio"] = VisionValue.Double(model.OverlapRatio),
            ["inlierCount"] = VisionValue.Integer(model.InlierCount),
            ["rotationDeg"] = VisionValue.Double(model.RotationDeg),
            ["scale"] = VisionValue.Double(model.Scale),
            ["transformJson"] = VisionValue.String(transformJson),
            ["registrationError"] = VisionValue.Double(model.SourceRegistrationError ?? 0),
            ["deformationMagnitude"] = VisionValue.Double(model.DeformationMagnitude),
            ["globalScore"] = VisionValue.Double(globalScore),
            ["similarity"] = VisionValue.Double(globalScore),
            ["referenceCount"] = VisionValue.Integer(referenceCount),
            ["totalDefectArea"] = VisionValue.Double(report.TotalDefectArea),
            ["maxDefectScore"] = VisionValue.Double(report.MaxDefectScore),
            ["worstDefectId"] = VisionValue.Integer(report.WorstDefectId),
            ["verdict"] = VisionValue.String(verdict),
            ["qualityPassed"] = VisionValue.Boolean(verdict == "pass"),
            ["pass"] = VisionValue.Boolean(verdict == "pass"),
            ["reason"] = VisionValue.String(reason),
            ["saturatedRatio"] = VisionValue.Double(Math.Max(sourceSaturatedRatio, referenceSaturatedRatio)),
            ["referenceValid"] = VisionValue.Boolean(referenceValid),
            ["referenceIssues"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(referenceIssues)),
            ["referenceWarnings"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(referenceWarnings)),
            ["referenceValidationMode"] = VisionValue.String(referenceValidationMode),
            ["overlay"] = VisionValue.Image(VisionImage.Own(overlayMat.Clone())),
            ["differenceImage"] = VisionValue.Image(VisionImage.Own(diffImageMat.Clone())),
            ["alignedReference"] = VisionValue.Image(VisionImage.Own(alignedReferenceMat.Clone())),
            ["evidence"] = VisionValue.String(evidenceJson)
        };
        if (settings.ReferenceAggregation == "minDiff" && model.MinDiffIndex is not null)
        {
            var indexValues = new float[width * height];
            for (var i = 0; i < indexValues.Length; i++) indexValues[i] = model.MinDiffIndex[i];
            using var indexMat = new Mat(height, width, MatType.CV_32FC1);
            indexMat.SetArray(indexValues);
            outputs["minDiffReferenceIndex"] = VisionValue.Image(VisionImage.Own(indexMat.Clone()));
        }
        if (settings.ReferenceAggregation == "minDiff" && model.ReferenceContribution is not null)
        {
            outputs["referenceContribution"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(new
            {
                shares = model.ReferenceContribution.Select(share => Math.Round(share, 6)).ToArray(),
                consistency = Math.Round(model.MinDiffConsistency ?? 0, 6)
            }));
        }
        return outputs;
    }

    public static Dictionary<string, object?> BuildSummary(
        IReadOnlyDictionary<string, object?> baseSummary, ReferenceCompareSettings settings, LoadedReferences loaded,
        ParsedReferenceCompareConfig config, ReferenceCompareModelResult model, DefectReport report, int referenceCount,
        string? singleReferenceWarning, bool referenceValid, List<string> referenceIssues, List<string> referenceWarnings,
        double referenceSaturatedRatio, double sourceSaturatedRatio, double globalScore, string verdict, string reason,
        string registrationStatus, string transformJson, string referenceRegistrationsJson, string evidenceJson,
        double weak, double strong)
    {
        var summary = new Dictionary<string, object?>(baseSummary)
        {
            ["threshold"] = settings.Threshold, ["minArea"] = settings.MinArea, ["maxArea"] = settings.MaxArea, ["polarity"] = settings.Polarity,
            ["registrationTolerance"] = settings.RegistrationTolerance, ["subpixelRegistration"] = settings.SubpixelRegistration,
            ["shiftX"] = Math.Round(model.ShiftX, 4), ["shiftY"] = Math.Round(model.ShiftY, 4),
            ["registrationMeanAbsoluteDifference"] = model.SourceRegistrationError,
            ["registrationMode"] = settings.RegistrationMode, ["registrationQuality"] = Math.Round(model.Quality, 6),
            ["registrationStatus"] = registrationStatus, ["overlapRatio"] = Math.Round(model.OverlapRatio, 6),
            ["inlierCount"] = model.InlierCount, ["rotationDeg"] = Math.Round(model.RotationDeg, 4),
            ["scale"] = Math.Round(model.Scale, 6), ["transformJson"] = transformJson,
            ["twoStageRegistration"] = settings.TwoStageRegistration, ["twoStageRegistrationApplied"] = model.TwoStageApplied,
            ["twoStageMaskedPixels"] = model.MaskedPixels, ["normalization"] = CanonicalNormalization(settings.Normalization),
            ["gamma"] = settings.Gamma, ["normalizationWindow"] = settings.NormalizationWindow,
            ["compareMode"] = CanonicalCompareMode(settings.CompareMode), ["weakThreshold"] = weak, ["strongThreshold"] = strong,
            ["criticalThreshold"] = settings.CriticalThreshold, ["criticalRegionWeight"] = settings.CriticalRegionWeight,
            ["guardBandRatio"] = settings.GuardBandRatio, ["fillHoles"] = settings.FillHoles, ["mergeDistancePx"] = settings.MergeDistancePx,
            ["minDefectLength"] = settings.MinDefectLength, ["edgeMarginPx"] = settings.EdgeMarginPx,
            ["referenceAggregation"] = settings.ReferenceAggregation, ["referenceVersion"] = settings.ReferenceVersion,
            ["productModel"] = config.ProductModel, ["recipeId"] = config.RecipeId, ["recipeVersion"] = config.RecipeVersion,
            ["singleReferenceWarning"] = singleReferenceWarning, ["referenceValid"] = referenceValid,
            ["referenceIssues"] = referenceIssues, ["referenceWarnings"] = referenceWarnings,
            ["referenceValidationMode"] = config.ReferenceValidationMode,
            ["referenceSaturatedRatio"] = Math.Round(referenceSaturatedRatio, 6),
            ["sourceSaturatedRatio"] = Math.Round(sourceSaturatedRatio, 6),
            ["saturatedRatio"] = Math.Round(Math.Max(sourceSaturatedRatio, referenceSaturatedRatio), 6),
            ["globalScore"] = Math.Round(globalScore, 6), ["verdict"] = verdict, ["reason"] = reason,
            ["qualityPassed"] = verdict == "pass", ["pass"] = verdict == "pass",
            ["registrationError"] = model.SourceRegistrationError,
            ["deformationMagnitude"] = Math.Round(model.DeformationMagnitude, 4),
            ["partitionGrid"] = settings.PartitionGrid, ["referenceSampleCount"] = referenceCount,
            ["minValidReferenceCount"] = model.MinValidReferenceCount, ["maxValidReferenceCount"] = model.MaxValidReferenceCount,
            ["pixelsWithFewerReferences"] = model.PixelsWithFewerReferences,
            ["maxReferenceImages"] = loaded.MaxReferenceImages, ["maxReferencePixels"] = (long)loaded.MaxReferencePixels,
            ["referenceSampleAlignmentErrors"] = model.AlignmentErrors,
            ["referenceRegistrationsJson"] = referenceRegistrationsJson,
            ["maxReferenceDisplacementPx"] = settings.MaxReferenceDisplacement,
            ["compensation"] = settings.Compensation, ["robustCompensation"] = settings.RobustCompensation,
            ["illuminationFitContract"] = settings.RobustCompensation ? "iterative-residual-trimming; defect outliers excluded" : "least-squares-all-valid-domain-pixels",
            ["gain"] = Math.Round(model.Gain, 6), ["offset"] = Math.Round(model.Offset, 4),
            ["morphologyOpen"] = settings.OpenSize, ["morphologyClose"] = settings.CloseSize,
            ["variationK"] = settings.VariationK, ["variationWindow"] = settings.VariationWindow,
            ["grade"] = report.Grade, ["maxDefectArea"] = report.MaxDefectArea, ["maxDefectScore"] = report.MaxDefectScore,
            ["worstDefectId"] = report.WorstDefectId, ["totalDefectArea"] = report.TotalDefectArea,
            ["defectCount"] = report.Defects.Count, ["defectClassCounts"] = report.ClassCounts,
            ["algorithmBackend"] = "hybrid",
            ["registrationSearchBackend"] = settings.RegistrationMode switch
            {
                "translation" => "managed-mad", "features" => "opencv-orb", "edges" => "opencv-edge", _ => "opencv-ecc"
            },
            ["registrationWarpBackend"] = settings.RegistrationMode == "translation" ? "jlvision-affine" : "opencv-warp",
            ["illuminationFitBackend"] = "managed-least-squares", ["illuminationApplyBackend"] = "jlvision-scaleimage",
            ["differenceBackend"] = settings.CompareMode == "absoluteDifference" ? "managed-domain-mask" : "managed-" + settings.CompareMode,
            ["variationModelBackend"] = settings.VariationK > 0 ? (referenceCount > 1 ? "managed-sample-stddev" : "managed-local-stddev") : "off",
            ["honestGaps"] = "No JLVision domain-masked MAD shift search, soft-weighted NCC registration, or learned variation-model API; multi-sample std-dev and local-texture variation remain managed.",
            ["evidence"] = evidenceJson
        };
        if (settings.ReferenceAggregation == "minDiff" && model.ReferenceContribution is not null)
        {
            summary["referenceContribution"] = model.ReferenceContribution.Select(share => Math.Round(share, 6)).ToArray();
            summary["minDiffConsistency"] = model.MinDiffConsistency is null ? (double?)null : Math.Round(model.MinDiffConsistency.Value, 6);
        }
        return summary;
    }

    public static string CanonicalNormalization(string value) => value switch
    {
        "meanstd" => "meanStd", "histogrammatch" => "histogramMatch", "flatfield" => "flatField", _ => value
    };

    public static string CanonicalCompareMode(string value) => value switch
    {
        "absolutedifference" => "absoluteDifference", "squareddifference" => "squaredDifference",
        "normalizeddifference" => "normalizedDifference", "gradientdifference" => "gradientDifference",
        "structuraldifference" => "structuralDifference", "edgedifference" => "edgeDifference",
        "texturedifference" => "textureDifference", "zscore" => "zScore", _ => value
    };
}
