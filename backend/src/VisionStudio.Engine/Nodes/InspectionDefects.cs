using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed partial class InspectionRun
{
    /// <summary>
    /// 胶路连续性检测（defect.glueBead，2026-12-18 契约升级）。
    ///
    /// 开环/闭环；断胶/分叉/堆胶/溢胶；骨架图；路径长度；宽度均值/最小/最大；
    /// 端点位置；分支数量；参考路径；局部缺失；多段编号。
    /// 拓扑/尺寸/路径/连续性四路分开判定。
    /// </summary>
    internal void Glue(Mat gray, NodeDefinition node)
    {
        var closed = node.GetBool("closed", false);
        int components, ends, branches;
        using var skeleton = new Mat();
        using var beadMask = new Mat();
        if (Native)
        {
            using var image = JLVisionImages.FromMat(gray);
            using var bead = image.Threshold(p["threshold"], 255);
            using var parts = bead.Connection();
            components = parts.CountObj();
            using var thin = bead.Skeleton();
            using var tips = thin.JunctionsSkeleton(out var joints);
            using (joints)
            {
                ends = tips.AreaCenter(out double _, out double _);
                branches = joints.AreaCenter(out double _, out double _);
            }
            using var binary = thin.RegionToBin(255, 0, gray.Width, gray.Height);
            using var mat = JLVisionImages.ToMat(binary);
            mat.CopyTo(skeleton);
            using var beadBin = bead.RegionToBin(255, 0, gray.Width, gray.Height);
            using var beadMat = JLVisionImages.ToMat(beadBin);
            beadMat.CopyTo(beadMask);
        }
        else
        {
            using var mask = new Mat();
            using var labels = new Mat();
            Cv2.Threshold(gray, mask, p["threshold"] - 1, 255, ThresholdTypes.Binary);
            components = Cv2.ConnectedComponents(mask, labels) - 1;
            mask.CopyTo(beadMask);
            Cv2.XImgProc.Thinning(mask, skeleton);
            ends = branches = 0;
            Point[] ring = [new(-1,-1), new(0,-1), new(1,-1), new(1,0), new(1,1), new(0,1), new(-1,1), new(-1,0)];
            int cols = gray.Cols, rows = gray.Rows;
            bool On(int x, int y) => (uint)x < cols && (uint)y < rows && skeleton.At<byte>(y, x) != 0;
            for (int y = 0; y < rows; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < cols; x++)
                {
                    if (!On(x, y)) continue;
                    int runs = 0;
                    var last = On(x - 1, y);
                    foreach (var d in ring)
                    {
                        var current = On(x + d.X, y + d.Y);
                        if (current && !last) runs++;
                        last = current;
                    }
                    if (runs == 1) ends++;
                    if (runs > 2) branches++;
                }
            }
        }

        // 路径长度：骨架像素数近似（4-连通步数）。
        var skeletonPixels = Cv2.CountNonZero(skeleton);
        var pathLength = skeletonPixels;

        // 宽度统计：对每个骨架像素取局部 bead 宽度（距离变换 × 2）。
        using var dist = new Mat();
        Cv2.DistanceTransform(beadMask, dist, DistanceTypes.L2, DistanceTransformMasks.Precise);
        double widthSum = 0, widthMin = double.MaxValue, widthMax = 0;
        var widthCount = 0;
        for (int y = 0; y < skeleton.Rows; y++)
        for (int x = 0; x < skeleton.Cols; x++)
        {
            if (skeleton.At<byte>(y, x) == 0) continue;
            var w = dist.At<float>(y, x) * 2;
            if (w <= 0) continue;
            widthSum += w;
            if (w < widthMin) widthMin = w;
            if (w > widthMax) widthMax = w;
            widthCount++;
        }
        var widthMean = widthCount > 0 ? widthSum / widthCount : 0;
        if (widthCount == 0) widthMin = 0;

        // 端点位置
        var endpointList = new List<object>();
        int cols2 = gray.Cols, rows2 = gray.Rows;
        bool On2(int x, int y) => (uint)x < cols2 && (uint)y < rows2 && skeleton.At<byte>(y, x) != 0;
        Point[] ring2 = [new(-1,-1), new(0,-1), new(1,-1), new(1,0), new(1,1), new(0,1), new(-1,1), new(-1,0)];
        for (int y = 0; y < rows2 && endpointList.Count < 32; y++)
        for (int x = 0; x < cols2 && endpointList.Count < 32; x++)
        {
            if (!On2(x, y)) continue;
            int runs = 0;
            var last = On2(x - 1, y);
            foreach (var d in ring2)
            {
                var current = On2(x + d.X, y + d.Y);
                if (current && !last) runs++;
                last = current;
            }
            if (runs == 1) endpointList.Add(new { x, y });
        }

        // 多段胶路编号：连通域标签
        using var labels2 = new Mat();
        var segmentCount = Cv2.ConnectedComponents(beadMask, labels2) - 1;

        // 参考路径：referencePathJson = [{x,y},...] 与实际骨架的覆盖比
        var referencePathJson = node.GetString("referencePathJson", "") ?? "";
        double pathCoverage = 1;
        var localMissingCount = 0;
        if (!string.IsNullOrWhiteSpace(referencePathJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(referencePathJson);
                var covered = 0; var total = 0;
                foreach (var pt in doc.RootElement.EnumerateArray())
                {
                    if (!pt.TryGetProperty("x", out var xEl) || !xEl.TryGetInt32(out var rx)) continue;
                    if (!pt.TryGetProperty("y", out var yEl) || !yEl.TryGetInt32(out var ry)) continue;
                    total++;
                    // 3x3 邻域内有骨架即算覆盖
                    var hit = false;
                    for (int dy = -1; dy <= 1 && !hit; dy++)
                    for (int dx = -1; dx <= 1 && !hit; dx++)
                    {
                        int sx = rx + dx, sy = ry + dy;
                        if ((uint)sx < (uint)cols2 && (uint)sy < (uint)rows2 && skeleton.At<byte>(sy, sx) != 0) hit = true;
                    }
                    if (hit) covered++; else localMissingCount++;
                }
                pathCoverage = total > 0 ? (double)covered / total : 1;
            }
            catch (JsonException) { /* 无效参考路径不阻断主检测 */ }
        }

        // 断胶：开环应恰好 2 端点且 0 分支；闭环 0 端点 0 分支。多组件=断胶。
        var brokenGlue = components > 1 || (closed ? ends > 0 : ends > 2);
        var hasBranches = branches > 0;
        // 堆胶/溢胶：宽度均值或最大值异常大（阈值参数）
        var maxWidthLimit = p.TryGetValue("maxWidth", out var mw) ? mw : 0;
        var minWidthLimit = p.TryGetValue("minWidth", out var mnw) ? mnw : 0;
        var pileUp = maxWidthLimit > 0 && widthMax > maxWidthLimit;
        var overflow = maxWidthLimit > 0 && widthMax > maxWidthLimit * 1.5;

        // 四路判定
        var topologyPassed = components == 1 && !hasBranches
            && (closed ? ends == 0 : ends == 2)
            && skeletonPixels >= 3;
        var widthPassed = (minWidthLimit <= 0 || widthMin >= minWidthLimit)
            && (maxWidthLimit <= 0 || widthMax <= maxWidthLimit);
        var pathPassed = pathCoverage >= 0.95;
        var continuityPassed = !brokenGlue && localMissingCount == 0 && segmentCount == 1;

        Found(components > 0);
        output["components"] = VisionValue.Integer(components);
        output["endpoints"] = VisionValue.Integer(ends);
        output["branches"] = VisionValue.Integer(branches);
        output["pathLength"] = VisionValue.Integer(pathLength);
        output["widthMean"] = VisionValue.Double(Math.Round(widthMean, 3));
        output["widthMin"] = VisionValue.Double(Math.Round(widthMin, 3));
        output["widthMax"] = VisionValue.Double(Math.Round(widthMax, 3));
        output["endpointPositionsJson"] = VisionValue.String(JsonSerializer.Serialize(endpointList));
        output["segmentCount"] = VisionValue.Integer(segmentCount);
        output["brokenGlue"] = VisionValue.Boolean(brokenGlue);
        output["pileUp"] = VisionValue.Boolean(pileUp);
        output["overflow"] = VisionValue.Boolean(overflow);
        output["localMissingCount"] = VisionValue.Integer(localMissingCount);
        output["pathCoverage"] = VisionValue.Double(Math.Round(pathCoverage, 4));
        output["topologyPassed"] = VisionValue.Boolean(topologyPassed);
        output["widthPassed"] = VisionValue.Boolean(widthPassed);
        output["pathPassed"] = VisionValue.Boolean(pathPassed);
        output["continuityPassed"] = VisionValue.Boolean(continuityPassed);
        output["passed"] = VisionValue.Boolean(topologyPassed && widthPassed && pathPassed && continuityPassed);
        Image(skeleton); // 骨架图
    }

    internal void Scratches(Mat gray, NodeDefinition node)
    {
        double Num(string key, double fallback) => p.TryGetValue(key, out var value) ? value : fallback;
        string Choice(string key, string fallback)
        {
            var value = (node.GetString(key, fallback) ?? fallback).Trim().ToLowerInvariant();
            return value;
        }
        var options = new ScratchDetection.Options
        {
            Sigma = Num("sigma", 1.5),
            LowThreshold = Num("low", 3),
            HighThreshold = Num("high", 8),
            MinLength = Num("minLength", 10),
            MinScratchWidth = Num("minScratchWidth", 1),
            MaxScratchWidth = Num("maxScratchWidth", 12),
            ScaleCount = (int)Math.Round(Num("scaleCount", 4)),
            Polarity = Choice("polarity", "both"),
            OrientationMode = Choice("orientationMode", "full"),
            OrientationStartDeg = Num("orientationStartDeg", 0),
            OrientationEndDeg = Num("orientationEndDeg", 180),
            OrientationStepDeg = Num("orientationStepDeg", 10),
            EnhanceMethod = Choice("enhanceMethod", "hessian"),
            BackgroundKernel = (int)Math.Round(Num("backgroundKernel", 31)),
            ContrastNormalize = node.GetBool("contrastNormalize", false),
            SaturationThreshold = Num("saturationThreshold", 250),
            Hysteresis = node.GetBool("hysteresis", true),
            BridgeGapPx = Num("bridgeGapPx", 5),
            DirectionToleranceDeg = Num("directionToleranceDeg", 30),
            MinAspectRatio = Num("minAspectRatio", 3),
            MinLinearity = Num("minLinearity", 0.35),
            MinWidthStability = Num("minWidthStability", 0),
            MinConfidence = Num("minConfidence", 0.25),
            SuppressNonScratch = node.GetBool("suppressNonScratch", true),
            EdgeMarginPx = Num("edgeMarginPx", 0),
            CriticalRegionWeight = Num("criticalRegionWeight", 1.5),
            MajorScore = Num("majorScore", 0.35),
            CriticalScore = Num("criticalScore", 0.65),
            GuardBandRatio = Num("guardBandRatio", 0.1),
            SubpixelWidth = node.GetBool("subpixelWidth", true),
            MinSpurLengthPx = Num("minSpurLengthPx", 3),
            TextureDirectionDeg = Num("textureDirectionDeg", -1),
            TextureDirectionToleranceDeg = Num("textureDirectionToleranceDeg", 10),
            MaxStepEdgeRatio = Num("maxStepEdgeRatio", 0),
            MaxDefects = (int)Math.Round(Num("maxDefects", 1000))
        };

        var width = gray.Cols; var height = gray.Rows;
        gray.GetArray(out byte[] pixels);
        var criticalMask = ReadRegionMask("region", width, height);
        var excludedMask = ReadRegionMask("excludeRegion", width, height);
        byte[]? referencePixels = null;
        if (context.TryGetValue("referenceImage", out var refVal) && refVal.Value is VisionImage refImg)
        {
            using var refGray = ToGray8(refImg.Mat);
            if (refGray.Width != width || refGray.Height != height)
                throw new ArgumentException($"referenceImage dimensions ({refGray.Width}x{refGray.Height}) must match image ({width}x{height}).");
            refGray.GetArray(out referencePixels);
        }

        var result = ScratchDetection.Detect(pixels, width, height, options, criticalMask, excludedMask, referencePixels, token);
        var accepted = result.Accepted;

        // 二值掩膜：按中心线和测量宽度重绘，兼容历史 image 输出语义。
        using var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var item in accepted)
        {
            token.ThrowIfCancellationRequested();
            var path = item.Centerline.Select(point => new Point((int)Math.Round(point.X), (int)Math.Round(point.Y))).ToArray();
            if (path.Length >= 2)
                Cv2.Polylines(mask, new[] { path }, false, Scalar.All(255), Math.Max(1, (int)Math.Round(item.MeanWidth)));
        }
        output["image"] = VisionValue.Image(VisionImage.Own(mask.Clone()));

        // 增强响应图（归一化到 8 位，仅用于显示/调参，不参与后续测量）。
        for (var i = 0; i < result.ResponseMap.Length; i++)
        {
            if (result.MaxResponse <= 1e-9) { result.ResponseMap[i] = 0; continue; }
            result.ResponseMap[i] = (float)Math.Clamp(result.ResponseMap[i] / result.MaxResponse * 255.0, 0, 255);
        }
        using (var responseMat = new Mat(height, width, MatType.CV_8UC1))
        {
            responseMat.SetArray(result.ResponseMap.Select(value => (byte)Math.Round(value)).ToArray());
            output["responseImage"] = VisionValue.Image(VisionImage.Own(responseMat.Clone()));
        }
        using (var binaryMat = new Mat(height, width, MatType.CV_8UC1))
        {
            binaryMat.SetArray(result.BinaryMask);
            output["binaryImage"] = VisionValue.Image(VisionImage.Own(binaryMat.Clone()));
        }
        using (var bridgedMat = new Mat(height, width, MatType.CV_8UC1))
        {
            bridgedMat.SetArray(result.BridgedMask);
            output["bridgedBinaryImage"] = VisionValue.Image(VisionImage.Own(bridgedMat.Clone()));
        }
        var componentPixels = new byte[result.ComponentLabels.Length];
        for (var i = 0; i < result.ComponentLabels.Length; i++)
        {
            var label = result.ComponentLabels[i];
            componentPixels[i] = label > 0 ? (byte)((label * 47) % 251 + 1) : (byte)0;
        }
        using (var componentMat = new Mat(height, width, MatType.CV_8UC1))
        {
            componentMat.SetArray(componentPixels);
            output["componentImage"] = VisionValue.Image(VisionImage.Own(componentMat.Clone()));
        }

        // 叠加图：原图 + 严重度颜色中心线 + 编号 + 方向箭头。
        using var overlay = BuildScratchOverlay(gray, accepted);
        output["overlay"] = VisionValue.Image(VisionImage.Own(overlay.Clone()));

        var lengths = accepted.Select(item => Math.Round(item.Length, 3)).ToList();
        var maxWidth = accepted.Count == 0 ? 0d : accepted.Max(item => item.MaxWidth);
        var totalArea = accepted.Sum(item => item.Area);
        var maxSeverity = accepted.Count == 0 ? "none"
            : accepted.Any(item => item.Severity == "critical") ? "critical"
            : accepted.Any(item => item.Severity == "major") ? "major" : "minor";
        var classificationCounts = new Dictionary<string, int>
        {
            ["scratch"] = result.AllCandidates.Count(item => item.Classification == "scratch"),
            ["texture"] = result.AllCandidates.Count(item => item.Classification == "texture"),
            ["stain"] = result.AllCandidates.Count(item => item.Classification == "stain"),
            ["edgeArtifact"] = result.AllCandidates.Count(item => item.Classification == "edgeArtifact"),
            ["reflection"] = result.AllCandidates.Count(item => item.Classification == "reflection"),
            ["seam"] = result.AllCandidates.Count(item => item.Classification == "seam"),
            ["fingerprint"] = result.AllCandidates.Count(item => item.Classification == "fingerprint"),
            ["characterEdge"] = result.AllCandidates.Count(item => item.Classification == "characterEdge"),
            ["crack"] = result.AllCandidates.Count(item => item.Classification == "crack"),
            ["edgeNoise"] = result.AllCandidates.Count(item => item.Classification == "edgeNoise" || item.Classification == "edgeArtifact"),
            ["unknown"] = result.AllCandidates.Count(item => item.Classification == "unknown")
        };

        // 连续性：中心线线性度 + 宽度稳定性综合（0..1，越高越连续）。
        var continuityScores = accepted.Select(item => Math.Clamp(item.Linearity * 0.6 + item.WidthStability * 0.4, 0, 1)).ToList();
        var meanContinuity = continuityScores.Count == 0 ? 0 : continuityScores.Average();
        // 局部对比度评分：Contrast 相对 high*3 归一化。
        var contrastScores = accepted.Select(item => Math.Clamp(item.Contrast / Math.Max(1, options.HighThreshold * 3), 0, 1)).ToList();
        var meanContrastScore = contrastScores.Count == 0 ? 0 : contrastScores.Average();
        var maxContrastScore = contrastScores.Count == 0 ? 0 : contrastScores.Max();

        // 划痕骨架：中心线细线重绘（1px）。
        using var skeleton = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var item in accepted)
        {
            var path = item.Centerline.Select(point => new Point((int)Math.Round(point.X), (int)Math.Round(point.Y))).ToArray();
            if (path.Length >= 2)
                Cv2.Polylines(skeleton, new[] { path }, false, Scalar.All(255), 1);
        }
        var scratchesJson = JsonSerializer.Serialize(accepted.Select(ToScratchJson));
        var candidatesJson = JsonSerializer.Serialize(result.AllCandidates
            .OrderByDescending(item => item.Length)
            .Take(200)
            .Select(ToScratchJson));
        var componentSizes = new Dictionary<int, int>();
        foreach (var label in result.ComponentLabels)
        {
            if (label <= 0) continue;
            componentSizes[label] = componentSizes.GetValueOrDefault(label) + 1;
        }
        var topComponents = componentSizes
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key)
            .Take(20)
            .Select(pair => new { label = pair.Key, area = pair.Value })
            .ToList();
        var evidenceJson = JsonSerializer.Serialize(new
        {
            algorithmVersion = "scratch-multiscale-v2",
            width, height,
            options,
            polarity = options.Polarity,
            enhanceMethod = options.EnhanceMethod,
            orientationMode = options.OrientationMode,
            saturatedPixelCount = result.SaturatedPixelCount,
            saturatedPixelRatio = Math.Round(result.SaturatedPixelRatio, 6),
            connectedComponentsBeforeBridge = result.ConnectedComponentsBeforeBridge,
            connectedComponentsAfterBridge = result.ComponentCountAfterBridge,
            bridgedGapCount = result.BridgedGapCount,
            stageCounts = new
            {
                weakPixels = result.WeakPixelCount,
                strongPixels = result.StrongPixelCount,
                hysteresisPixels = result.HysteresisPixelCount,
                measuredCandidates = result.MeasuredCandidateCount,
                belowMinLength = result.BelowMinLengthCount,
                candidates = result.AllCandidates.Count,
                accepted = accepted.Count
            },
            rejectionCounts = result.RejectionCounts,
            topComponents,
            centerlineLengths = result.MeasuredCandidates
                .OrderByDescending(item => item.Length)
                .Take(20)
                .Select(item => Math.Round(item.Length, 3))
                .ToList(),
            classificationCounts,
            maxResponse = Math.Round(result.MaxResponse, 4),
            verdict = result.Verdict
        });

        Found(accepted.Count > 0);
        output["count"] = VisionValue.Integer(accepted.Count);
        output["lengths"] = VisionValue.NumberList(lengths);
        output["maxLength"] = VisionValue.Double(lengths.DefaultIfEmpty(0).Max());
        output["maxWidth"] = VisionValue.Double(maxWidth);
        output["totalArea"] = VisionValue.Double(totalArea);
        output["maxSeverity"] = VisionValue.String(maxSeverity);
        output["verdict"] = VisionValue.String(result.Verdict);
        var scratchScore = accepted.Count == 0 ? 0d : accepted.Max(item => item.ScratchScore);
        var totalBranches = accepted.Sum(item => item.BranchCount);
        output["continuity"] = VisionValue.Double(Math.Round(meanContinuity, 4));
        output["localContrastScore"] = VisionValue.Double(Math.Round(meanContrastScore, 4));
        output["maxContrastScore"] = VisionValue.Double(Math.Round(maxContrastScore, 4));
        output["scratchScore"] = VisionValue.Double(Math.Round(scratchScore, 4));
        output["branchCount"] = VisionValue.Integer(totalBranches);
        output["skeletonImage"] = VisionValue.Image(VisionImage.Own(skeleton.Clone()));
        output["scratchCount"] = VisionValue.Integer(classificationCounts.GetValueOrDefault("scratch"));
        output["crackCount"] = VisionValue.Integer(classificationCounts.GetValueOrDefault("crack"));
        output["edgeNoiseCount"] = VisionValue.Integer(classificationCounts.GetValueOrDefault("edgeNoise"));
        output["scratches"] = VisionValue.String(scratchesJson);
        output["candidates"] = VisionValue.String(candidatesJson);
        output["evidence"] = VisionValue.String(evidenceJson);
        summaryExtra["algorithmBackend"] = "opencv";
        summaryExtra["algorithmBackendDetail"] = "managed-multiscale-hessian+opencv";
        summaryExtra["count"] = accepted.Count;
        summaryExtra["maxLength"] = Math.Round(lengths.DefaultIfEmpty(0).Max(), 3);
        summaryExtra["maxWidth"] = Math.Round(maxWidth, 3);
        summaryExtra["maxSeverity"] = maxSeverity;
        summaryExtra["verdict"] = result.Verdict;
        summaryExtra["continuity"] = Math.Round(meanContinuity, 4);
        summaryExtra["localContrastScore"] = Math.Round(meanContrastScore, 4);
        summaryExtra["scratchScore"] = Math.Round(scratchScore, 4);
        summaryExtra["branchCount"] = totalBranches;
        summaryExtra["classificationCounts"] = classificationCounts;
        summaryExtra["saturatedPixelRatio"] = Math.Round(result.SaturatedPixelRatio, 6);
        summaryExtra["bridgedGapCount"] = result.BridgedGapCount;
        summaryExtra["connectedComponentsAfterBridge"] = result.ComponentCountAfterBridge;
        summaryExtra["rejectionCounts"] = result.RejectionCounts;
        summaryExtra["enhanceMethod"] = options.EnhanceMethod;
        summaryExtra["polarity"] = options.Polarity;
        summaryExtra["orientationMode"] = options.OrientationMode;
        summaryExtra["evidence"] = evidenceJson;
    }

    private bool[]? ReadRegionMask(string port, int width, int height)
    {
        if (!context.TryGetValue(port, out var value)) return null;
        var region = value.Require<VisionRegion>(port);
        if (region.Width != width || region.Height != height)
            throw new ArgumentException($"{port} region dimensions must match the image ({width}x{height}).");
        var mask = new bool[width * height];
        foreach (var component in region.Components)
        {
            foreach (var run in component.Runs)
            {
                token.ThrowIfCancellationRequested();
                if ((uint)run.Row >= (uint)height) continue;
                for (var x = run.StartColumn; x <= run.EndColumn && x < width; x++)
                    if (x >= 0) mask[run.Row * width + x] = true;
            }
        }
        return mask;
    }

    private static Mat ToGray8(Mat mat)
    {
        var gray = new Mat();
        try
        {
            if (mat.Channels() == 1)
            {
                if (mat.Depth() == MatType.CV_8U) mat.CopyTo(gray);
                else mat.ConvertTo(gray, MatType.CV_8U, mat.Depth() == MatType.CV_16U ? 1.0 / 257.0 : 255.0);
            }
            else if (mat.Channels() == 3)
            {
                using var bgr = mat.Depth() == MatType.CV_8U ? mat.Clone() : new Mat();
                if (mat.Depth() != MatType.CV_8U) mat.ConvertTo(bgr, MatType.CV_8U, mat.Depth() == MatType.CV_16U ? 1.0 / 257.0 : 255.0);
                Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
            }
            else if (mat.Channels() == 4)
            {
                using var bgra = mat.Depth() == MatType.CV_8U ? mat.Clone() : new Mat();
                if (mat.Depth() != MatType.CV_8U) mat.ConvertTo(bgra, MatType.CV_8U, mat.Depth() == MatType.CV_16U ? 1.0 / 257.0 : 255.0);
                Cv2.CvtColor(bgra, gray, ColorConversionCodes.BGRA2GRAY);
            }
            else
            {
                throw new InvalidOperationException("referenceImage must have 1, 3, or 4 channels.");
            }
            return gray;
        }
        catch { gray.Dispose(); throw; }
    }

    private static Mat BuildScratchOverlay(Mat gray, IReadOnlyList<ScratchDetection.Measurement> accepted)
    {
        var overlay = new Mat();
        Cv2.CvtColor(gray, overlay, ColorConversionCodes.GRAY2BGR);
        foreach (var item in accepted)
        {
            var color = item.Severity switch
            {
                "critical" => new Scalar(0, 0, 255),
                "major" => new Scalar(0, 165, 255),
                _ => new Scalar(0, 255, 255)
            };
            var path = item.Centerline.Select(point => new Point((int)Math.Round(point.X), (int)Math.Round(point.Y))).ToArray();
            if (path.Length >= 2)
            {
                Cv2.Polylines(overlay, new[] { path }, false, color, 2);
                // 法向宽度示意线：在中心点画出测量宽度。
                var center = item.CenterPoint;
                var radians = item.OrientationDeg * Math.PI / 180.0;
                var nx = -Math.Sin(radians); var ny = Math.Cos(radians);
                var half = Math.Max(1.0, item.MeanWidth / 2.0);
                var p1 = new Point((int)Math.Round(center.X - nx * half), (int)Math.Round(center.Y - ny * half));
                var p2 = new Point((int)Math.Round(center.X + nx * half), (int)Math.Round(center.Y + ny * half));
                Cv2.Line(overlay, p1, p2, color, 1);
                // 方向箭头
                var tx = Math.Cos(radians); var ty = Math.Sin(radians);
                var arrowLength = Math.Min(15.0, Math.Max(5.0, item.Length * 0.25));
                var arrowStart = new Point((int)Math.Round(center.X - tx * arrowLength / 2), (int)Math.Round(center.Y - ty * arrowLength / 2));
                var arrowEnd = new Point((int)Math.Round(center.X + tx * arrowLength / 2), (int)Math.Round(center.Y + ty * arrowLength / 2));
                Cv2.ArrowedLine(overlay, arrowStart, arrowEnd, color, 1, LineTypes.AntiAlias, 0, 0.25);
                Cv2.PutText(overlay, $"{item.ScratchId}:{item.Severity[0]}",
                    new Point(Math.Max(0, (int)Math.Round(item.StartPoint.X) + 2), Math.Max(8, (int)Math.Round(item.StartPoint.Y) - 2)),
                    HersheyFonts.HersheySimplex, 0.35, color, 1, LineTypes.AntiAlias);
            }
        }
        return overlay;
    }

    private static object ToScratchJson(ScratchDetection.Measurement item)
    {
        static object RoundedPoint(ScratchDetection.Point point) => new { x = Math.Round(point.X, 3), y = Math.Round(point.Y, 3) };
        static List<object> Downsample(IReadOnlyList<ScratchDetection.Point> points, int limit)
        {
            if (points.Count == 0) return [];
            var stride = Math.Max(1, (int)Math.Ceiling(points.Count / (double)limit));
            var result = new List<object>();
            for (var i = 0; i < points.Count; i += stride) result.Add(RoundedPoint(points[i]));
            if ((points.Count - 1) % stride != 0) result.Add(RoundedPoint(points[^1]));
            return result;
        }
        static List<double> DownsampleWidths(double[] widths, int limit)
        {
            if (widths.Length == 0) return [];
            var stride = Math.Max(1, (int)Math.Ceiling(widths.Length / (double)limit));
            var result = new List<double>();
            for (var i = 0; i < widths.Length; i += stride) result.Add(Math.Round(widths[i], 3));
            return result;
        }
        return new
        {
            scratchId = item.ScratchId,
            classification = item.Classification,
            polarity = item.Polarity,
            startPoint = RoundedPoint(item.StartPoint),
            endPoint = RoundedPoint(item.EndPoint),
            centerPoint = RoundedPoint(item.CenterPoint),
            length = Math.Round(item.Length, 3),
            width = Math.Round(item.MeanWidth, 3),
            meanWidth = Math.Round(item.MeanWidth, 3),
            maxWidth = Math.Round(item.MaxWidth, 3),
            area = Math.Round(item.Area, 2),
            depthProxy = Math.Round(item.DepthProxy, 3),
            depthProxyKind = "gray-contrast-proxy-not-physical-depth",
            orientation = Math.Round(item.OrientationDeg, 2),
            orientationDeg = Math.Round(item.OrientationDeg, 2),
            orientationSpreadDeg = Math.Round(item.OrientationSpreadDeg, 2),
            directionConfidence = Math.Round(item.DirectionConfidence, 4),
            contrast = Math.Round(item.Contrast, 3),
            continuity = Math.Round(item.Continuity, 4),
            branchCount = item.BranchCount,
            rejectionReason = item.RejectionReason,
            stepEdgeRatio = Math.Round(item.StepEdgeRatio, 4),
            scratchScore = Math.Round(item.ScratchScore, 4),
            severity = item.Severity,
            severityScore = Math.Round(item.SeverityScore, 4),
            confidence = Math.Round(item.Confidence, 4),
            status = item.Status,
            elongation = Math.Round(item.Elongation, 3),
            linearity = Math.Round(item.Linearity, 4),
            fillRatio = Math.Round(item.FillRatio, 4),
            widthStability = Math.Round(item.WidthStability, 4),
            curvature = Math.Round(item.Curvature, 4),
            curvatureDegPerPx = Math.Round(item.Curvature, 4),
            inCriticalRegion = item.InCriticalRegion,
            sourceRegion = item.SourceRegion,
            uncertainty = new
            {
                length = Math.Round(item.LengthUncertainty, 3),
                width = Math.Round(item.WidthUncertainty, 3),
                position = Math.Round(item.PositionUncertainty, 3),
                contrast = Math.Round(item.ContrastUncertainty, 3),
                confidenceInterval = new
                {
                    lengthLow = Math.Round(Math.Max(0, item.Length - 1.96 * item.LengthUncertainty), 3),
                    lengthHigh = Math.Round(item.Length + 1.96 * item.LengthUncertainty, 3),
                    widthLow = Math.Round(Math.Max(0, item.MeanWidth - 1.96 * item.WidthUncertainty), 3),
                    widthHigh = Math.Round(item.MeanWidth + 1.96 * item.WidthUncertainty, 3)
                }
            },
            widthProfile = DownsampleWidths(item.WidthProfile, 64),
            centerline = Downsample(item.Centerline, 64)
        };
    }
}
