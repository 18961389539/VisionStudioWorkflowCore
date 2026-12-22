using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;
using static VisionStudio.Algorithms.FeatureMatchingAlgorithms;

namespace VisionStudio.Engine.Nodes;

public sealed partial class FeatureMatchNode
{

    private static Options ReadOptions(NodeExecutionContext context, NodeDefinition node)
    {
        var detector = node.GetString("detector", "sift").Trim().ToLowerInvariant();
        if (detector is not ("sift" or "orb" or "akaze"))
            throw new InvalidOperationException("match.feature detector must be sift, orb or akaze.");

        var maxFeatures = node.GetInt("maxFeatures", 2000);
        if (maxFeatures is < 100 or > 20000)
            throw new InvalidOperationException("match.feature maxFeatures must be within 100..20000.");

        var minFeatures = node.GetInt("minFeatures", 0);
        if (minFeatures is < 0 or > 20000)
            throw new InvalidOperationException("match.feature minFeatures must be within 0..20000; 0 disables the lower bound.");
        if (minFeatures > maxFeatures)
            throw new InvalidOperationException(
                $"match.feature minFeatures ({minFeatures}) must not exceed maxFeatures ({maxFeatures}).");

        var crossCheck = node.GetBool("crossCheck", false);

        var ransacMaxIterations = node.GetInt("ransacMaxIterations", 2000);
        if (ransacMaxIterations is < 100 or > 20000)
            throw new InvalidOperationException("match.feature ransacMaxIterations must be within 100..20000.");

        var ransacConfidence = node.GetDouble("ransacConfidence", 0.99);
        if (!double.IsFinite(ransacConfidence) || ransacConfidence is < 0.5 or > 0.9999)
            throw new InvalidOperationException("match.feature ransacConfidence must be finite and within 0.5..0.9999.");

        var contrastThreshold = node.GetDouble("contrastThreshold", 0.04);
        if (!double.IsFinite(contrastThreshold) || contrastThreshold is < 0.001 or > 1)
            throw new InvalidOperationException("match.feature contrastThreshold must be finite and within 0.001..1.");

        var matchRatio = node.GetDouble("matchRatio", 0.75);
        if (!double.IsFinite(matchRatio) || matchRatio is < 0 or > 0.95)
            throw new InvalidOperationException("match.feature matchRatio must be finite and within 0..0.95; 0 disables the ratio test.");

        var transformType = node.GetString("transformType", "similarity").Trim().ToLowerInvariant();
        if (transformType is not ("similarity" or "affine" or "homography"))
            throw new InvalidOperationException("match.feature transformType must be similarity, affine or homography.");

        var ransacReprojThresholdPx = node.GetDouble("ransacReprojThresholdPx", 3);
        if (!double.IsFinite(ransacReprojThresholdPx) || ransacReprojThresholdPx is < 0.1 or > 50)
            throw new InvalidOperationException("match.feature ransacReprojThresholdPx must be finite and within 0.1..50.");

        var minMatches = node.GetInt("minMatches", 8);
        if (minMatches is < 3 or > 500)
            throw new InvalidOperationException("match.feature minMatches must be within 3..500.");

        var minInliers = node.GetInt("minInliers", 6);
        if (minInliers is < 3 or > 500)
            throw new InvalidOperationException("match.feature minInliers must be within 3..500.");

        var minInlierRatio = node.GetDouble("minInlierRatio", 0.2);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is < 0 or > 1)
            throw new InvalidOperationException("match.feature minInlierRatio must be finite and within 0..1.");

        var maxReprojErrorPx = node.GetDouble("maxReprojErrorPx", 5);
        if (!double.IsFinite(maxReprojErrorPx) || maxReprojErrorPx is < 0 or > 100)
            throw new InvalidOperationException("match.feature maxReprojErrorPx must be finite and within 0..100 (0 disables the RMS gate).");

        var angleRangeDeg = node.GetDouble("angleRangeDeg", 180);
        if (!double.IsFinite(angleRangeDeg) || angleRangeDeg is < 0 or > 180)
            throw new InvalidOperationException("match.feature angleRangeDeg must be finite and within 0..180; 180 disables the gate.");

        var scaleMinPercent = node.GetDouble("scaleMinPercent", 50);
        var scaleMaxPercent = node.GetDouble("scaleMaxPercent", 200);
        if (!double.IsFinite(scaleMinPercent) || scaleMinPercent is < 10 or > 400)
            throw new InvalidOperationException("match.feature scaleMinPercent must be finite and within 10..400.");
        if (!double.IsFinite(scaleMaxPercent) || scaleMaxPercent is < 10 or > 400)
            throw new InvalidOperationException("match.feature scaleMaxPercent must be finite and within 10..400.");
        if (scaleMinPercent > scaleMaxPercent)
            throw new InvalidOperationException(
                $"match.feature scaleMinPercent ({scaleMinPercent}) must not exceed scaleMaxPercent ({scaleMaxPercent}).");

        var pyramidLevels = node.GetInt("pyramidLevels", 0);
        if (pyramidLevels is < 0 or > 8)
            throw new InvalidOperationException("match.feature pyramidLevels must be within 0 (detector default) and 8.");

        var minScore = node.GetDouble("minScore", 0);
        if (!double.IsFinite(minScore) || minScore is < 0 or > 1)
            throw new InvalidOperationException("match.feature minScore must be finite and within 0..1.");

        var duplicateOverlapThreshold = node.GetDouble("duplicateOverlapThreshold", 0);
        if (!double.IsFinite(duplicateOverlapThreshold) || duplicateOverlapThreshold is < 0 or > 1)
            throw new InvalidOperationException("match.feature duplicateOverlapThreshold must be finite and within 0..1.");

        var sceneRoi = context.TryGetValue("roi", out var roiValue)
            ? roiValue.Require<VisionRoi>("roi")
            : node.GetRoi("roi");
        var templateRoi = node.GetRoi("templateRoi");

        return new Options(detector, maxFeatures, contrastThreshold, matchRatio, transformType,
            ransacReprojThresholdPx, minMatches, minInliers, minInlierRatio, maxReprojErrorPx, angleRangeDeg,
            scaleMinPercent, scaleMaxPercent, pyramidLevels, minScore, sceneRoi, templateRoi,
            minFeatures, crossCheck, ransacMaxIterations, ransacConfidence);
    }

    // ---------------------------------------------------------------- 图像准备

    public void ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        if (!connectedInputs.Contains("template") && !string.IsNullOrWhiteSpace(node.GetString("templateAssetId", "")))
            _ = ReadPinnedTemplateVersion(node);
    }

    private static int ReadPinnedTemplateVersion(NodeDefinition node)
    {
        var version = node.GetInt("templateAssetVersion", 0);
        if (version <= 0)
            throw new InvalidOperationException("match.feature requires a positive templateAssetVersion when using a template asset.");
        return version;
    }

    private static (Mat Image, string Source, string? AssetId, int? AssetVersion, int Width, int Height, string Fingerprint) AcquireTemplateGray(NodeExecutionContext context, NodeDefinition node)
    {
        Mat gray;
        string source;
        string? assetId = null;
        int? assetVersion = null;
        if (context.TryGetValue("template", out _))
        {
            // RequireImage 同时兼容引擎自有 VisionImage 与插件传入的 IVisionImage（借出 Mat）。
            var template = context.RequireImage("template");
            gray = ToGray8(template.Mat, "template");
            source = "input-port";
        }
        else if (!string.IsNullOrWhiteSpace(node.GetString("templateAssetId", "")))
        {
            assetId = node.GetString("templateAssetId", "").Trim();
            assetVersion = ReadPinnedTemplateVersion(node);
            using var assetImage = MatchingTemplateAsset.Load(context, node, assetId, assetVersion.Value, ImreadModes.Unchanged);
            gray = ToGray8(assetImage, "template");
            source = "asset";
        }
        else
        {
            var path = node.GetString("templatePath", string.Empty).Trim();
            if (path.Length == 0)
                throw new InvalidOperationException("match.feature requires a connected template image or templatePath.");
            using var fileImage = Cv2.ImRead(System.IO.Path.GetFullPath(path), ImreadModes.Grayscale);
            if (fileImage.Empty())
                throw new InvalidOperationException($"match.feature could not read templatePath '{path}'.");
            gray = ToGray8(fileImage, "template");
            source = "file";
        }

        var width = gray.Width;
        var height = gray.Height;
        var bytes = new byte[checked((int)(gray.Total() * gray.ElemSize()))];
        Marshal.Copy(gray.Data, bytes, 0, bytes.Length);
        var identity = source == "asset" ? $"{source}:{assetId}:v{assetVersion}:{width}x{height}" : $"{source}:{width}x{height}";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity + ":" + Convert.ToHexString(SHA256.HashData(bytes)))));
        return (gray, source, assetId, assetVersion, width, height, fingerprint);
    }

    // ---------------------------------------------------------------- 匹配

    // ---------------------------------------------------------------- 输出组装

    /// <summary>逐目标位姿/变换/得分的结构化列表（targetsJson），供下游循环与统计消费。</summary>
    private static string BuildTargetsJson(IReadOnlyList<MatchOutcome> targets)
        => JsonSerializer.Serialize(targets.Select((target, index) => new
        {
            index,
            x = target.X,
            y = target.Y,
            angle = target.AngleDeg,
            scale = target.Scale,
            score = target.InlierRatio,
            inlierCount = target.InlierCount,
            inlierRatio = target.InlierRatio,
            candidateMatchCount = target.CandidateMatchCount,
            repeatability = target.Repeatability,
            reprojRmsPx = target.ReprojRmsPx,
            boundingBox = new
            {
                x = target.BoundingBox.X,
                y = target.BoundingBox.Y,
                width = target.BoundingBox.Width,
                height = target.BoundingBox.Height
            },
            templateToScene = new[]
            {
                new[] { target.Matrix[0], target.Matrix[1], target.Matrix[2] },
                new[] { target.Matrix[3], target.Matrix[4], target.Matrix[5] },
                new[] { target.Matrix[6], target.Matrix[7], target.Matrix[8] }
            }
        }));

    private static IReadOnlyList<VisionDetection> BuildDetections(IReadOnlyList<MatchOutcome> outcomes)
    {
        var detections = new List<VisionDetection>(outcomes.Count);
        foreach (var outcome in outcomes) detections.AddRange(BuildDetections(outcome));
        return detections;
    }

    private static IReadOnlyList<VisionDetection> BuildDetections(MatchOutcome outcome)
    {
        if (!outcome.HasGeometry) return [];

        var box = outcome.BoundingBox;
        var area = outcome.RotatedArea;
        var perimeter = outcome.RotatedPerimeter;
        var circularity = perimeter > 0 && area > 0 ? 4 * Math.PI * area / (perimeter * perimeter) : 0;
        var centreX = box.X + box.Width / 2;
        var centreY = box.Y + box.Height / 2;
        return
        [
            new VisionDetection(
                0, box.X, box.Y, box.Width, box.Height, area, perimeter, circularity,
                new VisionCircle(centreX, centreY, Math.Sqrt(box.Width * box.Width + box.Height * box.Height) / 2),
                box,
                outcome.Found ? outcome.InlierRatio : null,
                null)
        ];
    }


}
