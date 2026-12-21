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
        IReadOnlyList<double>? sampleSizes = null;
        if (context.TryGetValue("sampleSizes", out var ssVal))
        {
            if (ssVal.Value is not IReadOnlyList<double> ssList)
                throw new InvalidOperationException("defect.trend sampleSizes must be a numeric list.");
            if (ssList.Count != series.Count)
                throw new InvalidOperationException($"defect.trend sampleSizes length {ssList.Count} must equal series length {series.Count}.");
            for (var i = 0; i < ssList.Count; i++)
                if (!double.IsFinite(ssList[i]) || ssList[i] <= 0)
                    throw new InvalidOperationException($"defect.trend stage=sample-size-invalid: sampleIndex={i}, sampleSize={ssList[i]}; each batch sample size must be finite and > 0.");
            sampleSizes = ssList;
        }
        if (chartType is "p" or "u" && sampleSizes is null)
        {
            // 未接 sampleSizes 时退化为常数 sampleSize 参数。
            var n = node.GetDouble("sampleSize", 1);
            if (!double.IsFinite(n) || n <= 0)
                throw new InvalidOperationException("defect.trend p/u charts require sampleSizes input or sampleSize > 0.");
            sampleSizes = Enumerable.Repeat(n, series.Count).ToArray();
        }
        var npSampleSize = 0d;
        if (chartType == "np")
        {
            // np 图假定每批检验数恒定：有 sampleSizes 则要求全部相等，否则用 sampleSize 参数。
            if (sampleSizes is not null)
            {
                npSampleSize = sampleSizes[0];
                for (var i = 1; i < sampleSizes.Count; i++)
                    if (Math.Abs(sampleSizes[i] - npSampleSize) > 1e-9)
                        throw new InvalidOperationException("defect.trend np chart requires a constant sample size; provide equal sampleSizes or a single sampleSize.");
            }
            else npSampleSize = node.GetDouble("sampleSize", 1);
            if (!double.IsFinite(npSampleSize) || npSampleSize <= 0)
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
        // 趋势判定模式：strict（严格递增，默认）或 nondecreasing（非递减）；minTrendChange 为最小正向变化量。
        var trendMode = (node.GetString("trendMode", "strict") ?? "strict").Trim().ToLowerInvariant();
        if (trendMode is not ("strict" or "nondecreasing"))
            throw new InvalidOperationException("defect.trend trendMode must be strict or nondecreasing.");
        var minTrendChange = node.GetDouble("minTrendChange", 0);
        if (!double.IsFinite(minTrendChange) || minTrendChange < 0)
            throw new InvalidOperationException("defect.trend minTrendChange must be finite and non-negative.");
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

        // 缺陷率序列：p/u 为 count/n；np/c 为计数本身；individuals 可选按样本量换算为率。
        var useDefectRate = node.GetBool("useDefectRate", false);
        var rateSeries = new double[series.Count];
        for (var i = 0; i < series.Count; i++)
        {
            var n = sampleSizes is null ? 1.0 : Math.Max(1e-9, sampleSizes[i]);
            rateSeries[i] = chartType switch
            {
                "p" or "u" => series[i] / n,
                "np" or "c" => series[i],
                _ => useDefectRate && sampleSizes is not null ? series[i] / n : series[i]
            };
        }

        var baselineCount = baselineSamples > 0 ? baselineSamples : series.Count;
        var baseline = new double[baselineCount];
        for (var index = 0; index < baselineCount; index++) baseline[index] = rateSeries[index];

        // 基准期算术均值 / 样本 σ（σ 只用于 individuals 与 Nelson 近似；p/np/c/u 用理论控制限）。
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

        // p/u 中心线按基准期“总缺陷数 / 总样本量”加权；样本量不等时与算术均值不同。
        if (chartType is "p" or "u" && sampleSizes is not null)
        {
            double weightedSum = 0, weightTotal = 0;
            for (var index = 0; index < baselineCount; index++)
            {
                var weight = Math.Max(1e-9, sampleSizes[index]);
                weightedSum += rateSeries[index] * weight;
                weightTotal += weight;
            }
            if (weightTotal > 0) mean = weightedSum / weightTotal;
        }

        // 控制图限：individuals 用样本 σ；p/np/c/u 用二项/泊松理论标准差，并逐点给出动态上下限。
        var uclSeries = new double[series.Count];
        var lclSeries = new double[series.Count];
        double ucl, lcl, cl;
        cl = mean;
        switch (chartType)
        {
            case "p":
            {
                // p 图：CL = p̄，UCL_i/LCL_i = p̄ ± 3√(p̄(1-p̄)/n_i)，逐批样本量不同则逐点不同。
                var pBar = Math.Clamp(mean, 0, 1);
                cl = pBar;
                for (var i = 0; i < series.Count; i++)
                {
                    var n = Math.Max(1e-9, sampleSizes![i]);
                    var se = Math.Sqrt(Math.Max(0, pBar * (1 - pBar) / n));
                    uclSeries[i] = pBar + sigmaK * se;
                    lclSeries[i] = Math.Max(0, pBar - sigmaK * se);
                }
                ucl = uclSeries[^1]; lcl = lclSeries[^1];
                break;
            }
            case "np":
            {
                // np 图：CL = n·p̄ = 平均不合格品数（不再额外乘 n），UCL/LCL = CL ± 3√(n p̄(1-p̄))。
                var pBar = Math.Clamp(mean / Math.Max(1e-9, npSampleSize), 0, 1);
                cl = mean;
                var se = Math.Sqrt(Math.Max(0, mean * (1 - pBar)));
                for (var i = 0; i < series.Count; i++)
                {
                    uclSeries[i] = cl + sigmaK * se;
                    lclSeries[i] = Math.Max(0, cl - sigmaK * se);
                }
                ucl = uclSeries[^1]; lcl = lclSeries[^1];
                break;
            }
            case "c":
            {
                // c 图：CL = c̄，UCL/LCL = c̄ ± 3√c̄。
                cl = mean;
                var se = Math.Sqrt(Math.Max(mean, 0));
                for (var i = 0; i < series.Count; i++)
                {
                    uclSeries[i] = mean + sigmaK * se;
                    lclSeries[i] = Math.Max(0, mean - sigmaK * se);
                }
                ucl = uclSeries[^1]; lcl = lclSeries[^1];
                break;
            }
            case "u":
            {
                // u 图：CL = ū = 总缺陷数/总单位数，UCL_i/LCL_i = ū ± 3√(ū/n_i)。
                var uBar = Math.Max(0, mean);
                cl = uBar;
                for (var i = 0; i < series.Count; i++)
                {
                    var n = Math.Max(1e-9, sampleSizes![i]);
                    var se = Math.Sqrt(Math.Max(0, uBar / n));
                    uclSeries[i] = uBar + sigmaK * se;
                    lclSeries[i] = Math.Max(0, uBar - sigmaK * se);
                }
                ucl = uclSeries[^1]; lcl = lclSeries[^1];
                break;
            }
            default:
            {
                cl = mean;
                for (var i = 0; i < series.Count; i++)
                {
                    uclSeries[i] = mean + sigmaK * sigma;
                    lclSeries[i] = negativePolicy == "reject" ? Math.Max(0, mean - sigmaK * sigma) : mean - sigmaK * sigma;
                }
                ucl = uclSeries[^1]; lcl = lclSeries[^1];
                break;
            }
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

        // 固定基准期与在线监控期分离：基准期估限，监控期逐点用各自动态限体检（信息性，不改变“仅最新点判超限”的语义）。
        var onlineStartIndex = Math.Min(baselineCount, series.Count);
        var outOfControlIndices = new List<int>();
        for (var i = onlineStartIndex; i < series.Count; i++)
            if (rateSeries[i] > uclSeries[i] + 1e-12 || rateSeries[i] < lclSeries[i] - 1e-12)
                outOfControlIndices.Add(i);

        // 连续上升趋势：区分严格递增(strict)与非递减(nondecreasing)；相等点默认不再算上升。
        var risingRun = 0;
        var risingEvidence = false;
        const double trendEpsilon = 1e-12;
        for (var i = series.Count - 1; i > 0; i--)
        {
            var diff = rateSeries[i] - rateSeries[i - 1];
            var isAscent = trendMode == "nondecreasing" ? diff >= -trendEpsilon : diff > minTrendChange + trendEpsilon;
            if (!isAscent) break;
            risingRun++;
            if (diff > Math.Max(minTrendChange, trendEpsilon)) risingEvidence = true;
        }
        var risingTrend = risingRun >= risingRunLength - 1 && risingEvidence;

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
            Alarm("rising-trend",
                $"{risingRun + 1} consecutive {(trendMode == "nondecreasing" ? "non-decreasing" : "strictly increasing")} points (minChange={minTrendChange:0.####})",
                ClassifyAnomaly(slope, true, false, alarmSeverity), series.Count - 1);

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
            ("trendMode", trendMode), ("minTrendChange", minTrendChange),
            ("onlineStartIndex", onlineStartIndex), ("outOfControlIndices", outOfControlIndices),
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
                ["uclSeries"] = VisionValue.NumberList(uclSeries),
                ["lclSeries"] = VisionValue.NumberList(lclSeries),
                ["outOfControlIndices"] = VisionValue.String(JsonSerializer.Serialize(outOfControlIndices)),
                ["baselineEndIndex"] = VisionValue.Integer(baselineCount - 1),
                ["onlineStartIndex"] = VisionValue.Integer(onlineStartIndex),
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
                ["uclSeries"] = uclSeries, ["lclSeries"] = lclSeries,
                ["outOfControlIndices"] = outOfControlIndices,
                ["trendMode"] = trendMode, ["minTrendChange"] = minTrendChange,
                ["onlineStartIndex"] = onlineStartIndex,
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
