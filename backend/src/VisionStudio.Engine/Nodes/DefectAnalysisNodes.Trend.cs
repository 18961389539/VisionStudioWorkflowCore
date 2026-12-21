using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 缺陷趋势与 SPC（defect.trend，2026-12-18 契约升级）。
///
/// 按时间/批次/设备/型号分组；缺陷率趋势；P/NP/C/U 控制图；均值/σ/移动极差；
/// 报警原因；连续上升趋势；异常点规则；换线换批标记；设备/材料/工艺异常归因。
/// 无状态节点——历史序列由上游累积后喂进来。
/// </summary>
public sealed class DefectTrendNode : IVisionNodeExecutor
{
    public string Type => "defect.trend";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var series = context.Require<IReadOnlyList<double>>("series");
        if (series.Count > 100000) throw new InvalidOperationException("defect.trend series budget exceeded (max 100000 samples).");
        if (series.Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("defect.trend series contains a non-finite value.");
        var negativePolicy = (node.GetString("negativePolicy", "reject") ?? "reject").Trim().ToLowerInvariant();
        if (negativePolicy is not ("reject" or "allow"))
            throw new InvalidOperationException("defect.trend negativePolicy must be reject or allow.");
        if (negativePolicy == "reject")
        {
            for (var i = 0; i < series.Count; i++)
                if (series[i] < 0)
                    throw new InvalidOperationException($"defect.trend stage=negative-value: sampleIndex={i}, value={series[i]}; defect counts cannot be negative. Set negativePolicy=allow for generic numeric series (LCL is then not clamped to zero).");
        }

        // 分组与换线/换批标记（与序列等长，缺省单组）。
        var batchId = node.GetString("batchId", "") ?? "";
        var deviceId = node.GetString("deviceId", "") ?? "";
        var productModel = node.GetString("productModel", "") ?? "";
        var timestamp = node.GetString("timestamp", "") ?? "";
        var lineId = node.GetString("lineId", "") ?? "";
        var groupByKey = (node.GetString("groupBy", "all") ?? "all").Trim().ToLowerInvariant();
        if (groupByKey is not ("all" or "batch" or "device" or "model" or "time"))
            throw new InvalidOperationException("defect.trend groupBy must be all, batch, device, model or time.");
        var changeoverJson = node.GetString("changeoverJson", "") ?? ""; // [{index, type:line|batch, label}]

        // SPC 图型：individuals（默认）/ p / np / c / u
        var chartType = (node.GetString("chartType", "individuals") ?? "individuals").Trim().ToLowerInvariant();
        if (chartType is not ("individuals" or "p" or "np" or "c" or "u"))
            throw new InvalidOperationException("defect.trend chartType must be individuals, p, np, c or u.");
        // p/u 图需要样本量；series 仍为主指标，sampleSizes 为每点检验数。
        var sampleSizes = context.TryGetValue("sampleSizes", out var ssVal) && ssVal.Value is IReadOnlyList<double> ss && ss.Count == series.Count
            ? ss : null;
        if (chartType is "p" or "u" && sampleSizes is null)
        {
            // 未接 sampleSizes 时退化为常数 sampleSize 参数。
            var n = node.GetDouble("sampleSize", 1);
            if (!double.IsFinite(n) || n <= 0)
                throw new InvalidOperationException("defect.trend p/u charts require sampleSizes input or sampleSize > 0.");
            sampleSizes = Enumerable.Repeat(n, series.Count).ToArray();
        }
        if (chartType == "np" || chartType == "c")
        {
            var n = node.GetDouble("sampleSize", 1);
            if (chartType == "np" && (!double.IsFinite(n) || n <= 0))
                throw new InvalidOperationException("defect.trend np chart requires sampleSize > 0.");
        }

        var window = node.GetInt("window", 5);
        if (window is < 2 or > 1000) throw new InvalidOperationException("defect.trend window must be within 2..1000.");
        var sigmaK = node.GetDouble("sigmaK", 3);
        if (!double.IsFinite(sigmaK) || sigmaK is < 1 or > 6) throw new InvalidOperationException("defect.trend sigmaK must be within 1..6.");
        var minSamples = node.GetInt("minSamples", 5);
        if (minSamples is < 2 or > 100000) throw new InvalidOperationException("defect.trend minSamples must be within 2..100000.");
        var baselineSamples = node.GetInt("baselineSamples", 0);
        if (baselineSamples is < 0 or > 100000) throw new InvalidOperationException("defect.trend baselineSamples must be within 0..100000 (0 = whole series).");

        // 趋势 / 异常规则
        var risingRunLength = node.GetInt("risingRunLength", 6);
        if (risingRunLength is < 2 or > 20) throw new InvalidOperationException("defect.trend risingRunLength must be within 2..20.");
        var enableNelsonRules = node.GetBool("enableNelsonRules", true);
        var alarmSeverity = (node.GetString("alarmSeverity", "device") ?? "device").Trim().ToLowerInvariant();

        if (baselineSamples > series.Count)
            throw new InvalidOperationException($"defect.trend baselineSamples must not exceed count={series.Count}.");
        if (baselineSamples > 0 && baselineSamples < minSamples)
            throw new InvalidOperationException($"defect.trend minSamples={minSamples} must not exceed baselineSamples={baselineSamples}.");

        if (series.Count < minSamples)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(
                $"trend needs at least {minSamples} samples, got {series.Count}", series.Count, timer));
        }

        // 缺陷率序列（p/u）：count / sampleSize。
        var rateSeries = new double[series.Count];
        for (var i = 0; i < series.Count; i++)
        {
            var n = sampleSizes is null ? 1.0 : Math.Max(1e-9, sampleSizes[i]);
            rateSeries[i] = chartType is "p" or "u" || node.GetBool("useDefectRate", false) ? series[i] / n : series[i];
        }

        var baselineCount = baselineSamples > 0 ? baselineSamples : series.Count;
        var baseline = new double[baselineCount];
        for (var index = 0; index < baselineCount; index++) baseline[index] = rateSeries[index];

        var mean = 0d; var m2 = 0d;
        for (var index = 0; index < baselineCount; index++)
        {
            var delta = baseline[index] - mean;
            mean += delta / (index + 1);
            m2 += delta * (baseline[index] - mean);
        }
        var variance = m2 / Math.Max(1, baselineCount - 1);
        var sigma = Math.Sqrt(variance);
        var sigmaZero = sigma <= 1e-12;
        if (sigmaZero) sigma = 0;

        // 控制图限：按图型取理论或样本 σ。
        double ucl, lcl, cl;
        cl = mean;
        switch (chartType)
        {
            case "p":
            {
                // p 图：CL = p̄, UCL = p̄ + 3√(p̄(1-p̄)/n̄)
                var nBar = sampleSizes!.Average(x => Math.Max(1e-9, x));
                var se = Math.Sqrt(Math.Max(0, mean * (1 - mean) / nBar));
                ucl = mean + sigmaK * se;
                lcl = Math.Max(0, mean - sigmaK * se);
                break;
            }
            case "np":
            {
                var n = node.GetDouble("sampleSize", 1);
                var se = Math.Sqrt(Math.Max(0, mean * (1 - mean / Math.Max(1e-9, n)) * n));
                // mean 为率时换算为计数限
                cl = mean * n;
                ucl = cl + sigmaK * se;
                lcl = Math.Max(0, cl - sigmaK * se);
                break;
            }
            case "c":
            {
                // c 图：CL = c̄, UCL = c̄ + 3√c̄
                var se = Math.Sqrt(Math.Max(mean, 0));
                ucl = mean + sigmaK * se;
                lcl = Math.Max(0, mean - sigmaK * se);
                break;
            }
            case "u":
            {
                var nBar = sampleSizes!.Average(x => Math.Max(1e-9, x));
                var se = Math.Sqrt(Math.Max(0, mean / nBar));
                ucl = mean + sigmaK * se;
                lcl = Math.Max(0, mean - sigmaK * se);
                break;
            }
            default:
                ucl = mean + sigmaK * sigma;
                lcl = negativePolicy == "reject" ? Math.Max(0, mean - sigmaK * sigma) : mean - sigmaK * sigma;
                break;
        }

        // 移动极差 MR（相邻差绝对值）与平均移动极差。
        var movingRanges = new double[Math.Max(0, series.Count - 1)];
        for (var i = 1; i < series.Count; i++) movingRanges[i - 1] = Math.Abs(rateSeries[i] - rateSeries[i - 1]);
        var meanMovingRange = movingRanges.Length == 0 ? 0 : movingRanges.Average();
        var sigmaFromMR = meanMovingRange / 1.128; // d2=1.128 for n=2

        var last = series[^1];
        var lastRate = rateSeries[^1];
        var start = Math.Max(0, series.Count - window);
        var movingAverage = 0d;
        for (var index = start; index < series.Count; index++) movingAverage += rateSeries[index];
        movingAverage /= series.Count - start;

        var centreX = (series.Count - 1) / 2d;
        var sumXy = 0d; var sumXx = 0d;
        for (var index = 0; index < series.Count; index++)
        {
            var dx = index - centreX;
            sumXy += dx * (rateSeries[index] - mean);
            sumXx += dx * dx;
        }
        var slope = sumXx < 1e-12 ? 0 : sumXy / sumXx;
        if (!double.IsFinite(mean) || !double.IsFinite(sigma) || !double.IsFinite(ucl) || !double.IsFinite(lcl) || !double.IsFinite(slope) || !double.IsFinite(movingAverage))
            throw new InvalidOperationException($"defect.trend stage=numeric-overflow: mean={mean}, sigma={sigma}, ucl={ucl}, lcl={lcl}, slope={slope}, movingAverage={movingAverage}; values exceed the finite double range after centering.");

        var outOfControl = lastRate > ucl || lastRate < lcl || (sigmaZero && Math.Abs(lastRate - mean) > 1e-12);
        var direction = Math.Abs(slope) < 1e-9 ? "flat" : slope > 0 ? "rising" : "falling";

        // 连续上升趋势：最近 risingRunLength 个点单调不减。
        var risingRun = 0;
        for (var i = series.Count - 1; i > 0; i--)
        {
            if (rateSeries[i] >= rateSeries[i - 1] - 1e-12) risingRun++;
            else break;
        }
        var risingTrend = risingRun >= risingRunLength - 1;

        // 异常点规则（Nelson 子集）：1) 超限 2) 连续 6 点同侧 3) 连续 6 点递增/递减 4) 2/3 点在 2σ 外 5) 1 点在 3σ 外。
        var alarmReasons = new List<object>();
        void Alarm(string rule, string reason, string category, int? index = null)
            => alarmReasons.Add(new { rule, reason, category, index });

        if (outOfControl)
            Alarm("beyond-limits", $"last={lastRate:0.####} outside [{lcl:0.####},{ucl:0.####}]", ClassifyAnomaly(slope, risingTrend, outOfControl, alarmSeverity), series.Count - 1);

        if (enableNelsonRules)
        {
            // 连续同侧
            var sameSide = 0;
            for (var i = series.Count - 1; i >= 0; i--)
            {
                if (rateSeries[i] > mean + 1e-12 || rateSeries[i] < mean - 1e-12) { if (sameSide == 0 || (rateSeries[i] > mean) == (rateSeries[series.Count - 1] > mean)) sameSide++; else break; }
                else break;
            }
            if (sameSide >= 6)
                Alarm("run-same-side", $"{sameSide} points on the same side of CL", ClassifyAnomaly(slope, risingTrend, true, alarmSeverity), series.Count - 1);

            // 2/3 点在 2σ 外
            var twoSigma = mean + 2 * Math.Max(sigma, sigmaFromMR);
            var beyond2 = 0;
            for (var i = Math.Max(0, series.Count - 3); i < series.Count; i++)
                if (Math.Abs(rateSeries[i] - mean) > 2 * Math.Max(sigma, 1e-9)) beyond2++;
            if (beyond2 >= 2)
                Alarm("two-of-three-2sigma", $"{beyond2}/3 points beyond 2σ", ClassifyAnomaly(slope, risingTrend, true, alarmSeverity), series.Count - 1);

            // 1 点 3σ
            if (Math.Abs(lastRate - mean) > 3 * Math.Max(sigma, 1e-9))
                Alarm("one-point-3sigma", $"|last-CL|={Math.Abs(lastRate - mean):0.####} > 3σ", ClassifyAnomaly(slope, risingTrend, true, alarmSeverity), series.Count - 1);
        }

        if (risingTrend)
            Alarm("rising-trend", $"{risingRun + 1} consecutive non-decreasing points", ClassifyAnomaly(slope, true, false, alarmSeverity), series.Count - 1);

        // 换线 / 换批标记
        var changeovers = ParseChangeovers(changeoverJson, series.Count);
        foreach (var ch in changeovers)
            Alarm("changeover", $"type={ch.Type} label={ch.Label}", ch.Type == "line" ? "device" : "process", ch.Index);

        // 分组摘要（单组默认；多组由上游拆序列后分别跑）。
        var groupSummary = new Dictionary<string, object?>
        {
            ["groupBy"] = groupByKey,
            ["batchId"] = batchId,
            ["deviceId"] = deviceId,
            ["productModel"] = productModel,
            ["lineId"] = lineId,
            ["timestamp"] = timestamp
        };

        timer.Stop();
        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("count", series.Count), ("mean", mean), ("sigma", sigma), ("ucl", ucl), ("lcl", lcl),
            ("chartType", chartType), ("cl", cl),
            ("baselineMean", mean), ("baselineSigma", sigma), ("baselineSampleCount", baselineCount),
            ("baselineStartIndex", 0), ("baselineEndIndex", baselineCount - 1), ("sigmaZero", sigmaZero),
            ("last", last), ("lastRate", lastRate), ("movingAverage", movingAverage), ("slope", slope), ("direction", direction),
            ("meanMovingRange", meanMovingRange), ("sigmaFromMR", sigmaFromMR),
            ("outOfControl", outOfControl), ("sigmaK", sigmaK), ("window", window),
            ("risingRun", risingRun), ("risingTrend", risingTrend), ("risingRunLength", risingRunLength),
            ("alarmCount", alarmReasons.Count),
            ("batchId", batchId), ("deviceId", deviceId), ("productModel", productModel), ("lineId", lineId),
            ("changeoverCount", changeovers.Count),
            ("negativePolicy", negativePolicy), ("lclClampedToZero", negativePolicy == "reject" && chartType == "individuals"),
            ("accumulation", "welford+centered-regression"),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["mean"] = VisionValue.Double(mean),
                ["sigma"] = VisionValue.Double(sigma),
                ["baselineMean"] = VisionValue.Double(mean),
                ["baselineSigma"] = VisionValue.Double(sigma),
                ["baselineSampleCount"] = VisionValue.Integer(baselineCount),
                ["sigmaZero"] = VisionValue.Boolean(sigmaZero),
                ["ucl"] = VisionValue.Double(ucl),
                ["lcl"] = VisionValue.Double(lcl),
                ["cl"] = VisionValue.Double(cl),
                ["chartType"] = VisionValue.String(chartType),
                ["last"] = VisionValue.Double(last),
                ["lastRate"] = VisionValue.Double(lastRate),
                ["movingAverage"] = VisionValue.Double(movingAverage),
                ["movingRange"] = VisionValue.Double(meanMovingRange),
                ["slope"] = VisionValue.Double(slope),
                ["direction"] = VisionValue.String(direction),
                ["outOfControl"] = VisionValue.Boolean(outOfControl),
                ["risingRun"] = VisionValue.Integer(risingRun),
                ["risingTrend"] = VisionValue.Boolean(risingTrend),
                ["alarmReasons"] = VisionValue.String(JsonSerializer.Serialize(alarmReasons)),
                ["alarmCount"] = VisionValue.Integer(alarmReasons.Count),
                ["groupSummary"] = VisionValue.String(JsonSerializer.Serialize(groupSummary)),
                ["changeoverJson"] = VisionValue.String(JsonSerializer.Serialize(changeovers)),
                ["count"] = VisionValue.Integer(series.Count),
                ["found"] = VisionValue.Boolean(true),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["count"] = series.Count, ["mean"] = Math.Round(mean, 4), ["sigma"] = Math.Round(sigma, 4),
                ["baselineMean"] = Math.Round(mean, 4), ["baselineSigma"] = Math.Round(sigma, 4),
                ["baselineSampleCount"] = baselineCount, ["baselineStartIndex"] = 0, ["baselineEndIndex"] = baselineCount - 1,
                ["sigmaZero"] = sigmaZero,
                ["ucl"] = Math.Round(ucl, 4), ["lcl"] = Math.Round(lcl, 4), ["cl"] = Math.Round(cl, 4),
                ["chartType"] = chartType,
                ["last"] = Math.Round(last, 4), ["lastRate"] = Math.Round(lastRate, 6),
                ["movingAverage"] = Math.Round(movingAverage, 4), ["movingRange"] = Math.Round(meanMovingRange, 4),
                ["slope"] = Math.Round(slope, 6), ["direction"] = direction, ["outOfControl"] = outOfControl,
                ["risingRun"] = risingRun, ["risingTrend"] = risingTrend,
                ["alarmCount"] = alarmReasons.Count, ["alarmReasons"] = alarmReasons,
                ["batchId"] = batchId, ["deviceId"] = deviceId, ["productModel"] = productModel,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));
    }

    private sealed record Changeover(int Index, string Type, string Label);

    private static List<Changeover> ParseChangeovers(string json, int count)
    {
        var result = new List<Changeover>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("index", out var idxEl) || !idxEl.TryGetInt32(out var index) || index < 0 || index >= count)
                    continue;
                var type = item.TryGetProperty("type", out var t) ? t.GetString()?.Trim().ToLowerInvariant() ?? "batch" : "batch";
                if (type is not ("line" or "batch")) type = "batch";
                var label = item.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
                result.Add(new Changeover(index, type, label));
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"defect.trend changeoverJson is invalid: {ex.Message}", ex);
        }
        return result.OrderBy(c => c.Index).ToList();
    }

    private static string ClassifyAnomaly(double slope, bool risingTrend, bool outOfControl, string preferred)
    {
        // 归因启发：急停/尖峰→设备；缓升→工艺（刀具磨损/灯管老化）；材料批切换→process（由 changeover 单独标注）。
        if (!outOfControl && !risingTrend) return "process";
        if (Math.Abs(slope) > 1e-6 && (risingTrend || slope > 0)) return "process";
        if (preferred is "device" or "material" or "process") return preferred;
        return "device";
    }

    private static NodeExecutorResult Missing(string reason, int count, Stopwatch timer)
    {
        var diagnostics = CoordinateValidation.Diagnostics(
            "defect.trend", ("found", false), ("reason", reason), ("count", count),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = VisionValue.Boolean(false),
                ["count"] = VisionValue.Integer(count),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["reason"] = reason, ["count"] = count,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            });
    }
}

/// <summary>
/// 缺陷样本入库（defect.dataset，2026-12-18 契约升级）。
///
/// 保存原图/预处理图/mask/轮廓与 JSON 元数据；良品/缺陷/不确定样本；
/// 配方版本、节点参数、相机曝光增益镜头；设备路径脱敏；样本哈希与去重；
/// 数据集版本；人工标注状态。结构字段：image / mask / annotation / recipe /
/// camera / result / datasetVersion。
/// </summary>
public sealed class DefectDatasetNode : IVisionNodeExecutor
{
    private const int IndexSchemaVersion = 2;
    private static readonly JsonSerializerOptions IndexJson = new() { WriteIndented = true };

    private sealed class DatasetIndex
    {
        public int SchemaVersion { get; set; }
        public string Dataset { get; set; } = string.Empty;
        public string DatasetVersion { get; set; } = "1";
        public List<DatasetIndexSample> Samples { get; set; } = [];
    }

    private sealed class DatasetIndexSample
    {
        public string File { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public string? ContentHash { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string SampleKind { get; set; } = "defect";
    }

    public string Type => "defect.dataset";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var detections = DefectAnalysisHelpers.ReadDetections(context, "detections", Type);
        var image = context.RequireImage("image");
        if (image.Mat.Empty() || image.Width < 1 || image.Height < 1)
            throw new InvalidOperationException("defect.dataset requires a non-empty image.");

        // 可选源：预处理图 / mask / 轮廓，一并写入样本包。
        VisionImage? preprocessImage = context.TryGetValue("preprocessImage", out var preVal) && preVal.Value is VisionImage pre ? pre : null;
        VisionImage? maskImage = context.TryGetValue("mask", out var maskVal) && maskVal.Value is VisionImage mask ? mask : null;
        IReadOnlyList<VisionContour>? contours = context.TryGetValue("contours", out var contourVal) && contourVal.Value is IReadOnlyList<VisionContour> cl ? cl : null;

        var dataset = (node.GetString("dataset", "defect-samples") ?? "defect-samples").Trim();
        if (dataset.Length is 0 or > 64 || dataset.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("defect.dataset dataset name must be 1..64 characters without invalid file name characters.");
        var datasetVersion = (node.GetString("datasetVersion", "1") ?? "1").Trim();
        if (datasetVersion.Length is 0 or > 32)
            throw new InvalidOperationException("defect.dataset datasetVersion must be 1..32 characters.");
        var directory = (node.GetString("directory", "artifacts/defect-samples") ?? "artifacts/defect-samples").Trim();
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidOperationException("defect.dataset directory is required.");

        // 样本类别：defect / good / uncertain
        var sampleKind = (node.GetString("sampleKind", "defect") ?? "defect").Trim().ToLowerInvariant();
        if (sampleKind is not ("defect" or "good" or "uncertain"))
            throw new InvalidOperationException("defect.dataset sampleKind must be defect, good or uncertain.");
        var annotationStatus = (node.GetString("annotationStatus", "unlabeled") ?? "unlabeled").Trim().ToLowerInvariant();
        if (annotationStatus is not ("unlabeled" or "labeled" or "reviewed" or "rejected"))
            throw new InvalidOperationException("defect.dataset annotationStatus must be unlabeled, labeled, reviewed or rejected.");

        // 配方 / 相机 / 工艺元数据
        var recipeVersion = node.GetString("recipeVersion", "") ?? "";
        var recipeName = node.GetString("recipeName", "") ?? "";
        var cameraId = node.GetString("cameraId", "") ?? "";
        var cameraModel = node.GetString("cameraModel", "") ?? "";
        var lensModel = node.GetString("lensModel", "") ?? "";
        var exposureUs = node.GetDouble("exposureUs", 0);
        var gainDb = node.GetDouble("gainDb", 0);
        var desensitizePaths = node.GetBool("desensitizePaths", true);
        var skipDuplicateHash = node.GetBool("skipDuplicateHash", true);
        var nodeParametersJson = node.GetString("nodeParametersJson", "") ?? "";

        var maxSamples = node.GetInt("maxSamples", 50);
        if (maxSamples is < 1 or > 10000) throw new InvalidOperationException("defect.dataset maxSamples must be within 1..10000.");
        var maxDatasetSamples = node.GetInt("maxDatasetSamples", 5000);
        if (maxDatasetSamples is < 1 or > 100000)
            throw new InvalidOperationException("defect.dataset maxDatasetSamples must be within 1..100000.");
        var maxDatasetBytes = node.GetDouble("maxDatasetBytes", 1_073_741_824);
        if (!double.IsFinite(maxDatasetBytes) || maxDatasetBytes is < 1_048_576 or > 1_099_511_627_776)
            throw new InvalidOperationException("defect.dataset maxDatasetBytes must be within 1 MiB..1 TiB.");
        var quotaPolicy = (node.GetString("quotaPolicy", "reject") ?? "reject").Trim().ToLowerInvariant();
        if (quotaPolicy is not ("reject" or "stop"))
            throw new InvalidOperationException("defect.dataset quotaPolicy must be reject or stop.");
        var cropPolicy = (node.GetString("cropPolicy", "clamp") ?? "clamp").Trim().ToLowerInvariant();
        if (cropPolicy is not ("clamp" or "skip-clipped"))
            throw new InvalidOperationException("defect.dataset cropPolicy must be clamp or skip-clipped.");
        var includeSourceGeometry = node.GetBool("includeSourceGeometry", true);
        var includeAbsolutePath = node.GetBool("includeAbsolutePath", true);
        var sampling = (node.GetString("samplingStrategy", "detection-order") ?? "detection-order").Trim().ToLowerInvariant();
        if (sampling is not ("detection-order" or "class-stratified" or "severity"))
            throw new InvalidOperationException("defect.dataset samplingStrategy must be detection-order, class-stratified or severity.");
        var margin = node.GetInt("cropMarginPx", 4);
        if (margin is < 0 or > 512) throw new InvalidOperationException("defect.dataset cropMarginPx must be within 0..512.");
        var format = (node.GetString("format", "png") ?? "png").Trim().ToLowerInvariant();
        if (format is not ("png" or "jpg")) throw new InvalidOperationException("defect.dataset format must be png or jpg.");
        var quality = node.GetInt("jpegQuality", 92);
        if (quality is < 1 or > 100) throw new InvalidOperationException("defect.dataset jpegQuality must be within 1..100.");
        var conflict = (node.GetString("conflictPolicy", "suffix") ?? "suffix").Trim().ToLowerInvariant();
        if (conflict is not ("suffix" or "overwrite" or "skip"))
            throw new InvalidOperationException("defect.dataset conflictPolicy must be suffix, overwrite or skip.");

        var workingDirectory = Path.GetFullPath(Directory.GetCurrentDirectory());
        var root = WorkspacePathSecurity.ResolveRoot(directory, workingDirectory);
        Directory.CreateDirectory(root);
        var lockPath = Path.Combine(root, ".defect-dataset.lock");
        using var directoryLock = AcquireDirectoryLock(lockPath);
        var indexPath = Path.Combine(root, "index.json");
        var existing = LoadIndex(root, indexPath, dataset, conflict == "overwrite", out var existingBytes);
        // 去重：已有样本的 contentHash / sha256 集合，防止同一图像重复保存。
        var existingHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sample in existing.Samples)
        {
            if (!string.IsNullOrWhiteSpace(sample.Sha256)) existingHashes.Add(sample.Sha256);
            if (!string.IsNullOrWhiteSpace(sample.ContentHash)) existingHashes.Add(sample.ContentHash!);
        }
        var existingSampleCount = conflict == "overwrite" ? 0 : existing.Samples.Count;
        if (conflict != "overwrite" && existingSampleCount >= maxDatasetSamples && quotaPolicy == "reject")
            throw new InvalidOperationException($"defect.dataset stage=dataset-sample-quota: existingSamples={existingSampleCount}, maxDatasetSamples={maxDatasetSamples}; prune the dataset or raise the quota.");
        var datasetBytes = conflict == "overwrite" ? 0L : existingBytes;

        var extension = format == "png" ? ".png" : ".jpg";
        var selected = sampling switch
        {
            "severity" => detections.OrderByDescending(d => d.Area).ThenBy(d => d.Index),
            "class-stratified" => Stratify(detections),
            _ => detections
        };
        var selectedDetections = selected.Take(maxSamples).ToArray();
        var unexportedCount = detections.Length - selectedDetections.Length;
        Cv2.ImEncode(".png", image.Mat, out var sourceBytes);
        var sourceHash = Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant();
        var samples = new List<object>();
        var indexSamples = new List<DatasetIndexSample>();
        var saved = 0;
        var skipped = 0;
        var clippedSkipped = 0;
        var duplicateSkipped = 0;
        var quotaStopped = false;
        string? stagingDirectory = null;
        string? generationDirectory = null;
        try
        {
            if (conflict == "overwrite")
            {
                var generation = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
                stagingDirectory = Path.Combine(root, $".staging-{Guid.NewGuid():N}");
                generationDirectory = Path.Combine(root, "generations", generation);
                Directory.CreateDirectory(stagingDirectory);
            }

            foreach (var detection in selectedDetections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (existingSampleCount + saved >= maxDatasetSamples)
                {
                    if (quotaPolicy == "reject")
                        throw new InvalidOperationException($"defect.dataset stage=dataset-sample-quota: existingSamples={existingSampleCount}, newSamples={saved}, maxDatasetSamples={maxDatasetSamples}; no index was modified.");
                    quotaStopped = true;
                    break;
                }
                if (datasetBytes >= (long)maxDatasetBytes)
                {
                    if (quotaPolicy == "reject")
                        throw new InvalidOperationException($"defect.dataset stage=dataset-byte-quota: existingBytes={existingBytes}, newBytes={datasetBytes - (conflict == "overwrite" ? 0 : existingBytes)}, maxDatasetBytes={(long)maxDatasetBytes}; no index was modified.");
                    quotaStopped = true;
                    break;
                }
                var requestedX = (int)Math.Floor(detection.BoundingBox.X) - margin;
                var requestedY = (int)Math.Floor(detection.BoundingBox.Y) - margin;
                var requestedWidth = (int)Math.Ceiling(detection.BoundingBox.Width) + margin * 2;
                var requestedHeight = (int)Math.Ceiling(detection.BoundingBox.Height) + margin * 2;
                var x = Math.Clamp(requestedX, 0, Math.Max(0, image.Width - 1));
                var y = Math.Clamp(requestedY, 0, Math.Max(0, image.Height - 1));
                var width = Math.Clamp(requestedWidth, 1, image.Width - x);
                var height = Math.Clamp(requestedHeight, 1, image.Height - y);
                var overflow = new { left = Math.Max(0, -requestedX), top = Math.Max(0, -requestedY), right = Math.Max(0, requestedX + requestedWidth - image.Width), bottom = Math.Max(0, requestedY + requestedHeight - image.Height) };
                if (cropPolicy == "skip-clipped" && (overflow.left > 0 || overflow.top > 0 || overflow.right > 0 || overflow.bottom > 0))
                {
                    clippedSkipped++;
                    continue;
                }
                using var crop = new Mat(image.Mat, new Rect(x, y, width, height));
                using var owned = crop.Clone();

                var baseName = $"{dataset}_{detection.Index:D4}";
                var fileName = baseName + extension;
                var relativeFile = fileName;
                var targetPath = Path.Combine(root, fileName);
                if (conflict == "overwrite")
                {
                    targetPath = Path.Combine(stagingDirectory!, fileName);
                    relativeFile = Path.GetRelativePath(root, Path.Combine(generationDirectory!, fileName)).Replace('\\', '/');
                }
                else if (File.Exists(targetPath))
                {
                    if (conflict == "skip") { skipped++; continue; }
                    var counter = 1;
                    do
                    {
                        fileName = $"{baseName}_{counter:D2}{extension}";
                        targetPath = Path.Combine(root, fileName);
                        counter++;
                    } while (File.Exists(targetPath) && counter < 1000);
                    relativeFile = fileName;
                }

                ImageEncodingParam[] parameters = format == "jpg"
                    ? [new ImageEncodingParam(ImwriteFlags.JpegQuality, quality)]
                    : [new ImageEncodingParam(ImwriteFlags.PngCompression, 3)];
                Cv2.ImEncode(extension, owned, out var bytes, parameters);
                var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

                // 同一图像重复保存：内容哈希命中索引时跳过（默认开启）。
                if (skipDuplicateHash && conflict != "overwrite" && existingHashes.Contains(hash))
                {
                    duplicateSkipped++;
                    continue;
                }
                if (datasetBytes + bytes.Length > (long)maxDatasetBytes)
                {
                    if (quotaPolicy == "reject")
                        throw new InvalidOperationException($"defect.dataset stage=dataset-byte-quota: existingBytes={existingBytes}, newBytes={datasetBytes - (conflict == "overwrite" ? 0 : existingBytes) + bytes.Length}, maxDatasetBytes={(long)maxDatasetBytes}; no index was modified.");
                    quotaStopped = true;
                    break;
                }
                WriteFileAtomically(targetPath, bytes, overwrite: false);
                saved++;
                datasetBytes += bytes.Length;
                existingHashes.Add(hash);
                indexSamples.Add(new DatasetIndexSample
                {
                    File = relativeFile.Replace('\\', '/'), Sha256 = hash, ContentHash = hash,
                    Width = width, Height = height, SampleKind = sampleKind
                });

                // 附属文件：预处理图 / mask / 轮廓 JSON / 元数据 JSON
                var sidecarMeta = new Dictionary<string, object?>
                {
                    ["image"] = new { file = Path.GetFileName(targetPath), sha256 = hash, width, height, format },
                    ["mask"] = (object?)null,
                    ["annotation"] = new { status = annotationStatus, sampleKind, classId = detection.ClassId },
                    ["recipe"] = new { name = recipeName, version = recipeVersion, nodeParametersJson = desensitizePaths ? Desensitize(nodeParametersJson) : nodeParametersJson },
                    ["camera"] = new
                    {
                        id = cameraId, model = cameraModel, lens = lensModel,
                        exposureUs, gainDb,
                        // 从图像元数据兜底
                        exposureFromMeta = image.Metadata.TryGetValue("exposureUs", out var e) ? e : null,
                        gainFromMeta = image.Metadata.TryGetValue("gainDb", out var g) ? g : null
                    },
                    ["result"] = new
                    {
                        detectionIndex = detection.Index,
                        area = detection.Area,
                        confidence = detection.Confidence,
                        classId = detection.ClassId
                    },
                    ["datasetVersion"] = datasetVersion
                };

                // 附属写盘：preprocess / mask / contours
                var sidecarFiles = new Dictionary<string, string>();
                if (preprocessImage is not null && !preprocessImage.Mat.Empty())
                {
                    using var pCrop = new Mat(preprocessImage.Mat, new Rect(x, y, width, height));
                    Cv2.ImEncode(".png", pCrop, out var pBytes);
                    var pName = $"{baseName}_pre.png";
                    var pPath = conflict == "overwrite" ? Path.Combine(stagingDirectory!, pName) : Path.Combine(root, pName);
                    WriteFileAtomically(pPath, pBytes, overwrite: false);
                    sidecarFiles["preprocess"] = pName;
                }
                if (maskImage is not null && !maskImage.Mat.Empty())
                {
                    using var mCrop = new Mat(maskImage.Mat, new Rect(x, y, width, height));
                    Cv2.ImEncode(".png", mCrop, out var mBytes);
                    var mName = $"{baseName}_mask.png";
                    var mPath = conflict == "overwrite" ? Path.Combine(stagingDirectory!, mName) : Path.Combine(root, mName);
                    WriteFileAtomically(mPath, mBytes, overwrite: false);
                    sidecarFiles["mask"] = mName;
                    sidecarMeta["mask"] = new { file = mName, sha256 = Convert.ToHexString(SHA256.HashData(mBytes)).ToLowerInvariant() };
                }
                if (contours is not null)
                {
                    var cName = $"{baseName}_contours.json";
                    var contourPayload = contours
                        .Take(200)
                        .Select(c => new { c.Index, c.Area, c.Perimeter, points = c.Points.Take(512).Select(p => new { x = p.X, y = p.Y }).ToArray() })
                        .ToArray();
                    var cBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(contourPayload));
                    var cPath = conflict == "overwrite" ? Path.Combine(stagingDirectory!, cName) : Path.Combine(root, cName);
                    WriteFileAtomically(cPath, cBytes, overwrite: true);
                    sidecarFiles["contours"] = cName;
                }

                var sampleRecord = new Dictionary<string, object?>
                {
                    ["id"] = $"{dataset}#{detection.Index}",
                    ["file"] = Path.GetFileName(targetPath),
                    ["sha256"] = hash,
                    ["sourceSha256"] = sourceHash,
                    ["sourceWidth"] = image.Width,
                    ["sourceHeight"] = image.Height,
                    ["sampleKind"] = sampleKind,
                    ["annotationStatus"] = annotationStatus,
                    ["datasetVersion"] = datasetVersion,
                    ["recipeVersion"] = recipeVersion,
                    ["sidecar"] = sidecarFiles,
                    ["requestedCrop"] = new { x = requestedX, y = requestedY, width = requestedWidth, height = requestedHeight },
                    ["crop"] = new { x, y, width, height },
                    ["clippedOverflow"] = overflow,
                    ["cropContract"] = "intersect-with-image; no padding",
                    ["cropWidth"] = width,
                    ["cropHeight"] = height,
                    ["classId"] = detection.ClassId,
                    ["metadataPolicy"] = includeSourceGeometry ? "full" : "desensitized"
                };
                var rawPath = conflict == "overwrite" ? Path.Combine(root, relativeFile) : targetPath;
                if (includeAbsolutePath)
                    sampleRecord["path"] = desensitizePaths ? DesensitizePath(rawPath) : rawPath.Replace('\\', '/');
                if (includeSourceGeometry)
                {
                    sampleRecord["area"] = Math.Round(detection.Area, 2);
                    sampleRecord["x"] = Math.Round(detection.X, 2);
                    sampleRecord["y"] = Math.Round(detection.Y, 2);
                    sampleRecord["width"] = Math.Round(detection.Width, 2);
                    sampleRecord["height"] = Math.Round(detection.Height, 2);
                }
                // 结构化包（image/mask/annotation/recipe/camera/result/datasetVersion）
                sampleRecord["bundle"] = sidecarMeta;
                samples.Add(sampleRecord);
            }

            if (conflict == "overwrite" && saved > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(generationDirectory!)!);
                Directory.Move(stagingDirectory!, generationDirectory!);
                stagingDirectory = null;
            }

            if (saved > 0)
            {
                var nextSamples = conflict == "overwrite" ? indexSamples : existing.Samples.Concat(indexSamples).ToList();
                var nextIndex = new DatasetIndex
                {
                    SchemaVersion = IndexSchemaVersion, Dataset = dataset, DatasetVersion = datasetVersion, Samples = nextSamples
                };
                WriteIndexAtomically(indexPath, nextIndex);
            }
        }
        catch
        {
            if (stagingDirectory is not null) TryDeleteDirectory(stagingDirectory);
            throw;
        }

        skipped = detections.Length - saved;
        timer.Stop();
        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("savedCount", saved), ("skippedCount", skipped), ("inputCount", detections.Length),
            ("unexportedCount", unexportedCount), ("samplingStrategy", sampling),
            ("selectedDetectionIndices", selectedDetections.Select(d => d.Index).ToArray()),
            ("cropContract", "intersect-with-image; no padding"),
            ("dataset", dataset), ("datasetVersion", datasetVersion), ("directory", root), ("format", format), ("maxSamples", maxSamples),
            ("cropMarginPx", margin), ("conflictPolicy", conflict), ("exclusiveDirectory", true),
            ("indexValidated", existing.Samples.Count > 0 || !File.Exists(indexPath)),
            ("maxDatasetSamples", maxDatasetSamples), ("maxDatasetBytes", (long)maxDatasetBytes),
            ("existingSampleCount", existingSampleCount), ("datasetSampleCount", existingSampleCount + saved),
            ("existingBytes", existingBytes), ("datasetBytes", datasetBytes),
            ("quotaPolicy", quotaPolicy), ("quotaStopped", quotaStopped),
            ("cropPolicy", cropPolicy), ("clippedSkippedCount", clippedSkipped),
            ("duplicateSkippedCount", duplicateSkipped), ("skipDuplicateHash", skipDuplicateHash),
            ("sampleKind", sampleKind), ("annotationStatus", annotationStatus),
            ("recipeVersion", recipeVersion), ("cameraId", cameraId), ("exposureUs", exposureUs), ("gainDb", gainDb),
            ("desensitizePaths", desensitizePaths),
            ("includeSourceGeometry", includeSourceGeometry), ("includeAbsolutePath", includeAbsolutePath),
            ("hashValidation", "streaming"),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["directory"] = VisionValue.String(DesensitizePaths(root.Replace('\\', '/'), desensitizePaths)),
                ["savedCount"] = VisionValue.Integer(saved),
                ["skippedCount"] = VisionValue.Integer(skipped),
                ["unexportedCount"] = VisionValue.Integer(unexportedCount),
                ["samplesJson"] = VisionValue.String(JsonSerializer.Serialize(samples)),
                ["datasetVersion"] = VisionValue.String(datasetVersion),
                ["recipeVersion"] = VisionValue.String(recipeVersion),
                ["sampleKind"] = VisionValue.String(sampleKind),
                ["annotationStatus"] = VisionValue.String(annotationStatus),
                ["duplicateSkippedCount"] = VisionValue.Integer(duplicateSkipped),
                ["found"] = VisionValue.Boolean(saved > 0),
                ["quotaStopped"] = VisionValue.Boolean(quotaStopped),
                ["clippedSkippedCount"] = VisionValue.Integer(clippedSkipped),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["savedCount"] = saved, ["skippedCount"] = skipped, ["inputCount"] = detections.Length,
                ["unexportedCount"] = unexportedCount, ["samplingStrategy"] = sampling,
                ["selectedDetectionIndices"] = selectedDetections.Select(d => d.Index).ToArray(),
                ["dataset"] = dataset, ["datasetVersion"] = datasetVersion,
                ["directory"] = DesensitizePaths(root.Replace('\\', '/'), desensitizePaths),
                ["format"] = format, ["conflictPolicy"] = conflict, ["exclusiveDirectory"] = true,
                ["datasetSampleCount"] = existingSampleCount + saved, ["datasetBytes"] = datasetBytes,
                ["quotaStopped"] = quotaStopped, ["clippedSkippedCount"] = clippedSkipped,
                ["duplicateSkippedCount"] = duplicateSkipped,
                ["sampleKind"] = sampleKind, ["annotationStatus"] = annotationStatus,
                ["recipeVersion"] = recipeVersion,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
            }));
    }

    private static IEnumerable<VisionDetection> Stratify(IReadOnlyList<VisionDetection> detections)
    {
        var groups = detections.GroupBy(d => d.ClassId ?? 0).OrderBy(g => g.Key).ToArray();
        for (var position = 0; groups.Any(g => g.Count() > position); position++)
        foreach (var group in groups)
        {
            if (position >= group.Count()) continue;
            yield return group.ElementAt(position);
        }
    }

    /// <summary>设备/用户路径脱敏：盘符用户名段替换为 <user>，隐藏主机专属前缀。</summary>
    private static string DesensitizePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        // Windows: C:/Users/<name>/... → C:/Users/<user>/...
        normalized = System.Text.RegularExpressions.Regex.Replace(
            normalized, @"(?i)(/Users/|/home/)[^/]+", "$1<user>");
        // UNC / 设备序列号段
        normalized = System.Text.RegularExpressions.Regex.Replace(
            normalized, @"(?i)(/dev/)[^/]+", "$1<device>");
        return normalized;
    }

    private static string DesensitizePaths(string path, bool enabled)
        => enabled ? DesensitizePath(path) : path;

    private static string Desensitize(string text)
        => string.IsNullOrEmpty(text) ? text : DesensitizePath(text);

    private static FileStream AcquireDirectoryLock(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("defect.dataset could not acquire exclusive access to the output directory.", ex);
        }
    }

    private static DatasetIndex LoadIndex(string root, string indexPath, string dataset, bool requireIndexForOverwrite, out long existingBytes)
    {
        existingBytes = 0;
        if (!File.Exists(indexPath))
        {
            if (requireIndexForOverwrite && Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
                    .Any(path => !Path.GetFileName(path).Equals(".defect-dataset.lock", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("defect.dataset overwrite requires a valid index.json before replacing an existing dataset directory.");
            return new DatasetIndex { SchemaVersion = IndexSchemaVersion, Dataset = dataset, Samples = [] };
        }

        DatasetIndex index;
        try
        {
            index = JsonSerializer.Deserialize<DatasetIndex>(File.ReadAllText(indexPath), IndexJson)
                ?? throw new JsonException("empty payload");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("defect.dataset index.json is invalid; overwrite/append refused.", ex);
        }
        // schema 1（旧）与 2（本版：datasetVersion/sampleKind/ContentHash）都可读；写出统一升到 2。
        if (index.SchemaVersion is < 1 or > IndexSchemaVersion || !string.Equals(index.Dataset, dataset, StringComparison.Ordinal))
            throw new InvalidOperationException("defect.dataset index.json schema or dataset name does not match; retrain/re-export the dataset explicitly.");
        if (string.IsNullOrWhiteSpace(index.DatasetVersion)) index.DatasetVersion = "1";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sample in index.Samples)
        {
            if (string.IsNullOrWhiteSpace(sample.File) || !seen.Add(sample.File) ||
                sample.Sha256.Length != 64 || sample.Width <= 0 || sample.Height <= 0)
                throw new InvalidOperationException("defect.dataset index.json contains an invalid or duplicate sample record.");
            var path = WorkspacePathSecurity.ResolveRelative(root, sample.File, "dataset index sample");
            if (!File.Exists(path))
                throw new InvalidOperationException($"defect.dataset index references missing sample '{sample.File}'.");
            // 流式哈希：校验过程的内存占用不随历史样本总字节线性增长。
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), sample.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"defect.dataset index hash mismatch for sample '{sample.File}'.");
            existingBytes += new FileInfo(path).Length;
        }
        return index;
    }

    private static void WriteFileAtomically(string path, byte[] bytes, bool overwrite)
    {
        var temp = SaveImageNode.CreateTempPath(path);
        try
        {
            File.WriteAllBytes(temp, bytes);
            SaveImageNode.Commit(temp, path, overwrite);
        }
        finally
        {
            SaveImageNode.TryDelete(temp);
        }
    }

    private static void WriteIndexAtomically(string path, DatasetIndex index)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(index, IndexJson));
        WriteFileAtomically(path, bytes, overwrite: true);
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* preserve the original failure */ }
    }
}
