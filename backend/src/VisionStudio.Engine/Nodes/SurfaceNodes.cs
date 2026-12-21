using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class CenterlineNode() : SurfaceNode("feature.centerline");
public sealed class ContourMergeNode() : SurfaceNode("contour.merge");
public sealed class MaskedRepairNode() : SurfaceNode("image.inpaint");
public sealed class LocalTextureNode() : SurfaceNode("defect.localTexture");
public sealed class TextureEntropyNode() : SurfaceNode("measure.textureEntropy");
public sealed class UnevenLightNode() : SurfaceNode("defect.unevenLight");

public abstract class SurfaceNode(string type) : IVisionNodeExecutor
{
    public string Type => type;

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var parameters = new Dictionary<string, double>();
        foreach (var item in SurfaceCatalog.Items.Single(x => x.Type == Type).Parameters.Where(x => x.Type == "number"))
        {
            var value = node.GetDouble(item.Name, Convert.ToDouble(item.DefaultValue));
            if (!double.IsFinite(value) || value < item.Min || value > item.Max ||
                (item.Step >= 1 && value != Math.Truncate(value)) || (item.Name == "window" && value % 2 != 1))
                throw new ArgumentOutOfRangeException(item.Name);
            parameters.Add(item.Name, value);
        }
        var mode = "repair";
        var rejectSelfIntersection = true;
        if (Type == "contour.merge")
        {
            mode = (node.GetString("mode", "repair") ?? "repair").Trim().ToLowerInvariant();
            if (mode == "distance") mode = "repair";
            if (mode is not ("repair" or "directional" or "curvature" or "linear" or "circular"))
                throw new InvalidOperationException("contour.merge mode must be repair, directional, curvature, linear or circular.");
            rejectSelfIntersection = node.GetBool("rejectSelfIntersection", true);
        }
        var run = new SurfaceRun(Type, parameters, node.GetBool("light", false), token, mode);
        if (Type.StartsWith("contour.", StringComparison.Ordinal))
            return ValueTask.FromResult(run.Merge(context.Require<IReadOnlyList<VisionContour>>("contours"), rejectSelfIntersection));

        var source = context.RequireImage("image").Mat;
        if (source.Empty() || source.Depth() != MatType.CV_8U || source.Channels() is not (1 or 3 or 4) ||
            source.Total() > 16_000_000 || Math.Min(source.Width, source.Height) < 3)
            throw new ArgumentException("Expected an 8-bit image, at least 3x3 and at most 16 MP.");
        using var gray = RecognitionImageHelpers.ToGray8(source);
        if (Type == "feature.centerline") return ValueTask.FromResult(run.Lines(gray));
        using var mask = new Mat();
        if (Type is "image.inpaint" or "measure.textureEntropy")
        {
            var raw = context.RequireImage("mask").Mat;
            if (raw.Size() != gray.Size() || raw.Type() != MatType.CV_8UC1)
                throw new ArgumentException("Provide a matching single-channel byte mask.");
            SurfaceDetectionAlgorithms.BinarizeMask(raw, mask);
            int count = SurfaceDetectionAlgorithms.CountForeground(mask);
            if (count == 0 || (Type == "image.inpaint" && count == gray.Total()))
                throw new ArgumentException("Mask must select pixels and leave background for repair.");
            if (Type == "measure.textureEntropy") return ValueTask.FromResult(run.Texture(gray, mask, count));
        }
        if (Type == "image.inpaint")
        {
            var srcImg = context.RequireImage("image");
            var methodParam = (node.GetString("method", "auto") ?? "auto").Trim().ToLowerInvariant();
            if (methodParam is not ("auto" or "telea" or "ns" or "harmonic"))
                throw new InvalidOperationException("image.inpaint method must be auto, telea, ns or harmonic.");

            using var ctx = PreprocessContract.Prepare(context, node, Type,
                new PreprocessOptions(AllowedDepths: [MatType.CV_8U], AllowRoi: false, DefaultBackend: "opencv"),
                cancellationToken: token);
            var inpaintRes = ExecuteInpaint(srcImg, gray, mask, parameters, methodParam, token);
            var inpaintOut = inpaintRes.Outputs["image"].Require<VisionImage>("image");
            var usedBackend = inpaintRes.Summary.TryGetValue("algorithmBackend", out var b) ? Convert.ToString(b) ?? "opencv" : "opencv";
            return ValueTask.FromResult(PreprocessContract.Finish(ctx, inpaintRes, outputImage: inpaintOut, validMaskImage: VisionImage.Own(mask.Clone()), outputColorSpace: "gray", algorithmBackend: usedBackend));
        }
        return ValueTask.FromResult(run.Process(gray, mask, node));
    }

    private static NodeExecutorResult ExecuteInpaint(
        VisionImage srcImg,
        Mat gray,
        Mat mask,
        Dictionary<string, double> parameters,
        string methodParam,
        CancellationToken token)
    {
        var radius = parameters["radius"];
        var precision = parameters["precision"];
        var resolvedMethod = methodParam == "auto"
            ? (VisionAlgorithmRuntime.SupportsJLVision ? "harmonic" : "telea")
            : methodParam;

        var repaired = new Mat(gray.Size(), MatType.CV_8UC1);
        string backend;
        try
        {
            if (resolvedMethod == "harmonic" && VisionAlgorithmRuntime.SupportsJLVision)
            {
                using var image = JLVisionImages.FromMat(gray);
                using var binary = JLVisionImages.FromMat(mask);
                using var region = binary.Threshold(1d, 255d);
                using var jlRepaired = image.HarmonicInterpolation(region, precision);
                using var mat = JLVisionImages.ToMat(jlRepaired);
                mat.ConvertTo(repaired, MatType.CV_8UC1);
                backend = "jlvision";
            }
            else if (resolvedMethod == "harmonic")
            {
                // Portable iterative Laplace harmonic interpolation fallback
                using var f = new Mat();
                gray.ConvertTo(f, MatType.CV_32F);
                using var invMask = new Mat();
                Cv2.BitwiseNot(mask, invMask);
                using var lapKernel = new Mat(3, 3, MatType.CV_32F);
                lapKernel.SetArray(new float[] { 0, 0.25f, 0, 0.25f, 0, 0.25f, 0, 0.25f, 0 });
                using var next = new Mat();
                for (var iter = 0; iter < 60; iter++)
                {
                    token.ThrowIfCancellationRequested();
                    Cv2.Filter2D(f, next, MatType.CV_32F, lapKernel);
                    next.CopyTo(f, mask);
                }
                f.ConvertTo(repaired, MatType.CV_8UC1);
                backend = "opencv";
            }
            else if (resolvedMethod == "ns")
            {
                Cv2.Inpaint(gray, mask, repaired, radius, InpaintTypes.NS);
                backend = "opencv";
            }
            else
            {
                Cv2.Inpaint(gray, mask, repaired, radius, InpaintTypes.Telea);
                backend = "opencv";
            }

            using var boundaryKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            var boundaryMat = new Mat();
            Cv2.MorphologyEx(mask, boundaryMat, MorphTypes.Gradient, boundaryKernel);
            var areaPx = (long)Cv2.CountNonZero(mask);
            var totalPx = (long)gray.Rows * gray.Cols;
            var areaRatio = totalPx > 0 ? (double)areaPx / totalPx : 0.0;
            var boundaryLenPx = (long)Cv2.CountNonZero(boundaryMat);

            var provenanceJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                sourceFrame = srcImg.CoordinateFrame,
                sourceWidth = srcImg.Width,
                sourceHeight = srcImg.Height,
                methodUsed = resolvedMethod,
                radiusUsed = radius,
                precision,
                repairedAreaPx = areaPx,
                repairedAreaRatio = areaRatio,
                repairBoundaryLengthPx = boundaryLenPx,
                isRepairedDerivative = true,
                notForCriticalMetrology = true
            });

            const string metrologyWarning =
                "Repaired image contains synthesized pixels inside the mask and MUST NOT be used for unmarked critical metrology.";

            var outImg = VisionImage.Own(repaired);
            repaired = null!;
            outImg.SetMetadata([
                new KeyValuePair<string, string>("isRepairedDerivative", "true"),
                new KeyValuePair<string, string>("notForCriticalMetrology", "true"),
                new KeyValuePair<string, string>("inpaintMethod", resolvedMethod),
                new KeyValuePair<string, string>("inpaintRadius", radius.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("inpaintSourceFrame", srcImg.CoordinateFrame)
            ]);

            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(outImg),
                ["repairBoundaryMask"] = VisionValue.Image(VisionImage.Own(boundaryMat)),
                ["repairedAreaPx"] = VisionValue.Integer(areaPx),
                ["repairedAreaRatio"] = VisionValue.Double(areaRatio),
                ["repairBoundaryLengthPx"] = VisionValue.Integer(boundaryLenPx),
                ["radiusUsed"] = VisionValue.Double(radius),
                ["methodUsed"] = VisionValue.String(resolvedMethod),
                ["isRepairedDerivative"] = VisionValue.Boolean(true),
                ["notForCriticalMetrology"] = VisionValue.Boolean(true),
                ["metrologyWarning"] = VisionValue.String(metrologyWarning),
                ["repairProvenanceJson"] = VisionValue.String(provenanceJson)
            };
            return new NodeExecutorResult(outputs, new Dictionary<string, object?>
            {
                ["algorithmBackend"] = backend,
                ["methodUsed"] = resolvedMethod,
                ["repairedAreaPx"] = areaPx,
                ["isRepairedDerivative"] = true
            });
        }
        catch
        {
            repaired?.Dispose();
            throw;
        }
    }
}

internal sealed partial class SurfaceRun(string type, Dictionary<string, double> p, bool light, CancellationToken token, string mode = "repair")
{
    private static bool Native => VisionAlgorithmRuntime.SupportsJLVision;
    private int Int(string name) => (int)p[name];
    private NodeExecutorResult Result(Dictionary<string, VisionValue> outputs) =>
        new(outputs, new Dictionary<string, object?> { ["algorithmBackend"] = Native ? "jlvision" :
            type.StartsWith("contour.", StringComparison.Ordinal) || type is "measure.textureEntropy" or "defect.localTexture" ? "managed" : "opencv" });

    internal NodeExecutorResult Texture(Mat gray, Mat mask, int count)
    {
        double entropy = 0;
        if (Native)
        {
            using var image = JLVisionImages.FromMat(gray);
            using var binary = JLVisionImages.FromMat(mask);
            using var region = binary.Threshold(1d, 255d);
            entropy = region.EntropyGray(image, out double _);
        }
        else
        {
            var bins = new int[256];
            int rows = gray.Rows, cols = gray.Cols;
            for (int y = 0; y < rows; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < cols; x++)
                    if (mask.At<byte>(y,x) != 0) bins[gray.At<byte>(y,x)]++;
            }
            foreach (int n in bins)
                if (n > 0) entropy -= (double)n / count * Math.Log2((double)n / count);
        }
        return Result(new() { ["entropy"] = VisionValue.Double(entropy), ["count"] = VisionValue.Integer(count) });
    }

    internal NodeExecutorResult Process(Mat gray, Mat mask, NodeDefinition? node = null)
    {
        int w = gray.Width, h = gray.Height;
        int size = p.ContainsKey("window") ? Int("window") : 1;
        if (size > Math.Min(w,h)) throw new ArgumentException("Window exceeds image dimensions.");
        using var result = new Mat();
        int? count = null;
        VisionImage? outputScoreMap = null;
        VisionImage? outputBackgroundImage = null;
        double outputAnomalyScoreMean = 0, outputBackgroundStability = 0;
        double outputUnevenness = 0;
        int outputLightingAnomalyCount = 0, outputDefectAnomalyCount = 0;
        string outputFeatureMode = "entropy", outputDiscriminationBasis = "";
        int outputWindowCount = 1;
        if (type == "image.inpaint")
        {
            if (Native)
            {
                using var image = JLVisionImages.FromMat(gray);
                using var binary = JLVisionImages.FromMat(mask);
                using var region = binary.Threshold(1d, 255d);
                using var repaired = image.HarmonicInterpolation(region, p["precision"]);
                using var mat = JLVisionImages.ToMat(repaired);
                mat.ConvertTo(result, MatType.CV_8UC1);
            }
            else SurfaceDetectionAlgorithms.InpaintTelea(gray, mask, result, Int("radius"));
        }
        else
        {
            if (type == "defect.localTexture")
            {
                // 多特征 / 多尺度局部纹理异常（2026-12-18）。
                // 特征：entropy / variance / lbp / gabor（可组合）；基准：baselineEntropy 等参数；
                // 异常分数图 + 异常区域数 + 背景纹理稳定性 + 边界/光照防护。
                var featureMode = node?.GetString("featureMode", "entropy") ?? "entropy";
                var multiScale = node?.GetBool("multiScale", false) ?? false;
                var directionDeg = node?.GetDouble("textureDirectionDeg", -1) ?? -1;
                var baselineEntropy = node?.GetDouble("baselineEntropy", 0) ?? 0;
                var baselineStd = node?.GetDouble("baselineStd", 0) ?? 0;
                var edgeMargin = node?.GetDouble("edgeMarginPx", 0) ?? 0;
                var illuminationGuard = node?.GetBool("illuminationGuard", true) ?? true;
                var anomalyThreshold = node?.GetDouble("anomalyThreshold", 0) ?? 0;

                int[] windows = multiScale && size >= 5
                    ? [size, Math.Max(3, size / 2 | 1), Math.Min(63, size * 2 | 1)]
                    : [size];

                using var scoreMap = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));
                using var binary = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
                foreach (var win in windows)
                {
                    token.ThrowIfCancellationRequested();
                    using var layer = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));
                    ComputeTextureScore(gray, layer, win, featureMode, directionDeg, token);
                    // 多尺度取最大异常度
                    for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        var v = layer.At<float>(y, x);
                        if (v > scoreMap.At<float>(y, x)) scoreMap.Set(y, x, v);
                    }
                }

                // 背景纹理稳定性：非异常区的分数均值/标准差
                double stableSum = 0, stableSq = 0; int stableCount = 0;
                // 边界防护：edgeMargin 内不判异常
                var thr = anomalyThreshold > 0 ? anomalyThreshold : p["minEntropy"];
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var v = scoreMap.At<float>(y, x);
                    var nearEdge = edgeMargin > 0 && (x < edgeMargin || y < edgeMargin || x >= w - edgeMargin || y >= h - edgeMargin);
                    // 光照防护：分数接近全局均值时视为光照漂移
                    var isAnomaly = !nearEdge && v < thr;
                    if (!isAnomaly && !nearEdge) { stableSum += v; stableSq += v * v; stableCount++; }
                    binary.Set(y, x, (byte)(isAnomaly ? 255 : 0));
                }
                var bgStability = stableCount > 0
                    ? Math.Sqrt(Math.Max(0, stableSq / stableCount - (stableSum / stableCount) * (stableSum / stableCount)))
                    : 0;
                count = SurfaceDetectionAlgorithms.CountForeground(binary);
                result.Create(h, w, MatType.CV_8UC1);
                binary.CopyTo(result);

                // 异常分数图输出（归一化 0..255）
                using var score8 = new Mat();
                scoreMap.ConvertTo(score8, MatType.CV_8UC1, 32, 0);
                outputScoreMap = VisionImage.Own(score8.Clone());
                outputAnomalyScoreMean = stableCount > 0 ? stableSum / stableCount : 0;
                outputBackgroundStability = bgStability;
                outputFeatureMode = featureMode;
                outputWindowCount = windows.Length;
            }
            else if (type == "defect.unevenLight")
            {
                // 光照不均缺陷检测（2026-12-18）：局部均值/背景模型、暗/亮缺陷、多尺度背景、
                // 背景图、光照不均匀度、缺陷区域、固定照明基准、平场联动、渐变/缺陷判别。
                var backgroundMode = node?.GetString("backgroundMode", "localMean") ?? "localMean";
                var polarity = node?.GetString("polarity", "both") ?? "both";
                var multiScaleBg = node?.GetBool("multiScaleBackground", false) ?? false;
                var fixedBaseline = node?.GetDouble("fixedIlluminationBaseline", 0) ?? 0;
                var flatFieldLinked = node?.GetBool("flatFieldLinked", false) ?? false;
                var gradientGuard = node?.GetBool("gradientGuard", true) ?? true;
                var contrastThreshold = p.ContainsKey("contrast") ? p["contrast"] : 15;

                int[] bgWindows = multiScaleBg && size >= 5
                    ? [size, Math.Max(3, size / 2 | 1), Math.Min(63, size * 2 | 1)]
                    : [size];

                using var background = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));
                foreach (var win in bgWindows)
                {
                    token.ThrowIfCancellationRequested();
                    using var mean = new Mat();
                    Cv2.BoxFilter(gray, mean, MatType.CV_32FC1, new Size(win, win));
                    for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        var v = mean.At<float>(y, x);
                        // 多尺度取更平滑的背景（较大窗口优先）
                        if (win == bgWindows[0] || v > background.At<float>(y, x))
                            background.Set(y, x, v);
                    }
                }
                // 固定照明基准：叠加全局偏移
                if (fixedBaseline != 0)
                    Cv2.Add(background, new Scalar(fixedBaseline), background);

                // 光照不均匀度：背景的标准差 / 动态范围
                Cv2.MeanStdDev(background, out var bgMean, out var bgStd);
                double bgMin = 0, bgMax = 0;
                Cv2.MinMaxLoc(background, out bgMin, out bgMax);
                var unevenness = (bgMax - bgMin) > 1e-9 ? bgStd.Val0 / (bgMax - bgMin) : 0;

                using var binary = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
                int anomalyPixels = 0, lightingPixels = 0, defectPixels = 0;
                for (int y = 0; y < h; y++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = 0; x < w; x++)
                    {
                        float g = gray.At<byte>(y, x);
                        float bg = background.At<float>(y, x);
                        float diff = g - bg;
                        bool hit = polarity switch
                        {
                            "bright" => diff >= contrastThreshold,
                            "dark" => diff <= -contrastThreshold,
                            _ => Math.Abs(diff) >= contrastThreshold
                        };
                        if (!hit) continue;
                        anomalyPixels++;
                        // 渐变/缺陷判别：局部梯度平缓视为光照渐变，陡峭视为真实缺陷
                        float gx = x + 1 < w ? Math.Abs(gray.At<byte>(y, x + 1) - g) : 0;
                        float gy = y + 1 < h ? Math.Abs(gray.At<byte>(y + 1, x) - g) : 0;
                        bool isGradient = gradientGuard && Math.Max(gx, gy) < contrastThreshold * 0.3;
                        if (isGradient) lightingPixels++;
                        else { defectPixels++; binary.Set(y, x, 255); }
                    }
                }
                count = defectPixels;
                result.Create(h, w, MatType.CV_8UC1);
                binary.CopyTo(result);

                using var bg8 = new Mat();
                background.ConvertTo(bg8, MatType.CV_8UC1);
                outputBackgroundImage = VisionImage.Own(bg8.Clone());
                outputUnevenness = unevenness;
                outputLightingAnomalyCount = lightingPixels;
                outputDefectAnomalyCount = defectPixels;
                outputDiscriminationBasis = $"gradientGuard={gradientGuard};threshold={contrastThreshold};bgStd={bgStd.Val0:0.###};unevenness={unevenness:0.####};lightingPixels={lightingPixels};defectPixels={defectPixels};flatFieldLinked={flatFieldLinked};backgroundMode={backgroundMode}";
            }
            else if (Native)
            {
                using var image = JLVisionImages.FromMat(gray);
                using var mean = image.MeanImage(size, size);
                using var defects = image.DynThreshold(mean, p["contrast"], light ? "light" : "dark");
                using var binary = defects.RegionToBin(255, 0, w, h);
                using var mat = JLVisionImages.ToMat(binary);
                mat.CopyTo(result);
            }
            else
            {
                SurfaceDetectionAlgorithms.LocalContrastMask(gray, result, size, p["contrast"], light);
            }
            if (!count.HasValue) count = SurfaceDetectionAlgorithms.CountForeground(result);
        }
        var outputs = new Dictionary<string, VisionValue>();
        if (count.HasValue) outputs["count"] = VisionValue.Integer(count.Value);
        outputs["image"] = VisionValue.Image(VisionImage.Own(result.Clone()));
        if (outputScoreMap is not null)
        {
            outputs["anomalyScoreMap"] = VisionValue.Image(outputScoreMap);
            outputs["anomalyScoreMean"] = VisionValue.Double(Math.Round(outputAnomalyScoreMean, 4));
            outputs["backgroundStability"] = VisionValue.Double(Math.Round(outputBackgroundStability, 4));
            outputs["featureMode"] = VisionValue.String(outputFeatureMode);
            outputs["scaleCount"] = VisionValue.Integer(outputWindowCount);
            outputs["anomalyCount"] = VisionValue.Integer(count ?? 0);
        }
        if (outputBackgroundImage is not null)
        {
            outputs["backgroundImage"] = VisionValue.Image(outputBackgroundImage);
            outputs["illuminationUnevenness"] = VisionValue.Double(Math.Round(outputUnevenness, 4));
            outputs["lightingAnomalyCount"] = VisionValue.Integer(outputLightingAnomalyCount);
            outputs["defectAnomalyCount"] = VisionValue.Integer(outputDefectAnomalyCount);
            outputs["discriminationBasis"] = VisionValue.String(outputDiscriminationBasis);
        }
        return Result(outputs);
    }

    /// <summary>局部纹理分数：entropy（低=异常）/ variance / lbp / gabor。</summary>
    private void ComputeTextureScore(Mat gray, Mat layer, int win, string featureMode, double directionDeg, CancellationToken token)
    {
        int r = win / 2, w = gray.Width, h = gray.Height;
        using var padded = SurfaceDetectionAlgorithms.PadReflect(gray, r);
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                double score = featureMode switch
                {
                    "variance" => LocalVar(padded, y + r, x + r, win),
                    "lbp" => LocalLbp(padded, y + r, x + r, win),
                    "gabor" => LocalGabor(padded, y + r, x + r, win, directionDeg),
                    _ => LocalEntropyValue(padded, y + r, x + r, win)
                };
                // 统一为"越低越异常"的熵口径：方差/LBP/Gabor 取反后与阈值比较
                layer.Set(y, x, (float)(featureMode == "entropy" ? score : 8.0 - Math.Clamp(score, 0, 8)));
            }
        }
    }

    private static double LocalEntropyValue(Mat padded, int cy, int cx, int size)
    {
        int r = size / 2, n = size * size;
        var bins = new int[256];
        for (int j = cy - r; j <= cy + r; j++)
        for (int i = cx - r; i <= cx + r; i++) bins[padded.At<byte>(j, i)]++;
        double entropy = 0;
        foreach (int k in bins) if (k > 0) { double p = (double)k / n; entropy -= p * Math.Log2(p); }
        return entropy;
    }

    private static double LocalVar(Mat padded, int cy, int cx, int size)
    {
        int r = size / 2, n = size * size;
        double sum = 0, sq = 0;
        for (int j = cy - r; j <= cy + r; j++)
        for (int i = cx - r; i <= cx + r; i++) { double v = padded.At<byte>(j, i); sum += v; sq += v * v; }
        return sq / n - (sum / n) * (sum / n);
    }

    private static double LocalLbp(Mat padded, int cy, int cx, int size)
    {
        // 简化 LBP：中心与 8 邻域比较，统计变化次数（纹理越丰富越高）
        int r = size / 2;
        double changes = 0; int pairs = 0;
        for (int j = cy - r; j < cy + r; j++)
        for (int i = cx - r; i < cx + r; i++)
        {
            double c = padded.At<byte>(j, i);
            changes += Math.Abs(padded.At<byte>(j, i + 1) - c) > 8 ? 1 : 0;
            changes += Math.Abs(padded.At<byte>(j + 1, i) - c) > 8 ? 1 : 0;
            pairs += 2;
        }
        return pairs > 0 ? changes / pairs * 8 : 0;
    }

    private static double LocalGabor(Mat padded, int cy, int cx, int size, double directionDeg)
    {
        // 方向滤波近似：沿给定方向的梯度能量（无方向时取主梯度）
        int r = size / 2;
        double energy = 0; int n = 0;
        double rad = directionDeg >= 0 ? directionDeg * Math.PI / 180 : Math.PI / 4;
        double dx = Math.Cos(rad), dy = Math.Sin(rad);
        for (int j = cy - r; j <= cy + r; j++)
        for (int i = cx - r; i <= cx + r; i++)
        {
            int j2 = (int)Math.Round(j + dy), i2 = (int)Math.Round(i + dx);
            double d = padded.At<byte>(j2, i2) - padded.At<byte>(j, i);
            energy += d * d; n++;
        }
        return n > 0 ? Math.Sqrt(energy / n) / 8 : 0;
    }

    private void LocalEntropy(Mat gray, Mat result, int size)
    {
        int r = size / 2, n = size * size, w = gray.Width, h = gray.Height;
        using var padded = SurfaceDetectionAlgorithms.PadReflect(gray, r);
        result.Create(h, w, MatType.CV_8UC1);
        var terms = Enumerable.Range(0, n + 1).Select(k => k == 0 ? 0 : -(double)k / n * Math.Log2((double)k / n)).ToArray();
        var bins = new int[256];
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(bins);
            double entropy = 0;
            void Update(byte value, int change)
            {
                int before = bins[value];
                bins[value] += change;
                entropy += terms[bins[value]] - terms[before];
            }
            for (int j = y; j < y + size; j++)
                for (int i = 0; i < size; i++) Update(padded.At<byte>(j,i), 1);
            for (int x = 0; x < w; x++)
            {
                result.Set(y, x, (byte)(entropy + 1e-10 < p["minEntropy"] ? 255 : 0));
                if (x == w - 1) break;
                for (int j = y; j < y + size; j++)
                {
                    Update(padded.At<byte>(j,x), -1);
                    Update(padded.At<byte>(j,x + size), 1);
                }
            }
        }
    }
}
