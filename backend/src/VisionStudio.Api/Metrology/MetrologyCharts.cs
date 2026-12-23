using System.Globalization;

namespace VisionStudio.Api.Metrology;

/// <summary>
/// 计量分析可视化图表构建器（8.4）。
/// 所有图表数据均由后端根据原始样本与同一套统计结果计算并随 <see cref="MetrologyStatistics.Charts"/> 持久化，
/// 界面、Excel 导出与 PDF/HTML 报告共用同一份数据，确保三处数值一致。
/// </summary>
public static class MetrologyCharts
{
    public const string Histogram = "histogram";
    public const string TimeDrift = "timeDrift";
    public const string Xbar = "xbar";
    public const string Range = "range";
    public const string BiasTrend = "biasTrend";
    public const string LinearityRegression = "linearityRegression";
    public const string LinearityBias = "linearityBias";
    public const string OperatorComparison = "operatorComparison";
    public const string GrrContribution = "grrContribution";
    public const string LoadingError = "loadingError";
    public const string UncertaintyContribution = "uncertaintyContribution";
    public const string GuardbandDecision = "guardbandDecision";

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static IReadOnlyList<MetrologyChart> Build(
        MetrologyStudyType studyType,
        IReadOnlyList<MetrologySample> samples,
        MetrologyStatistics stats,
        double? tolerance,
        double? referenceValue,
        IReadOnlyList<MetrologyGrouping.PeriodGroup>? periodGroups = null)
    {
        var charts = new List<MetrologyChart>();
        var unit = UnitText(stats.Unit);
        var yAxis = unit is null ? "测量值" : $"测量值（{unit}）";

        switch (studyType)
        {
            case MetrologyStudyType.Repeatability:
                if (referenceValue is { } reference && double.IsFinite(reference))
                    AddBiasTrend(charts, samples, reference, stats, unit);
                AddHistogram(charts, samples, stats, unit);
                break;

            case MetrologyStudyType.GageRr:
                AddOperatorComparison(charts, samples, stats, unit);
                AddGrrContribution(charts, stats);
                AddHistogram(charts, samples, stats, unit);
                break;

            case MetrologyStudyType.Bias:
                if (referenceValue is { } biasReference && double.IsFinite(biasReference))
                    AddBiasTrend(charts, samples, biasReference, stats, unit);
                AddHistogram(charts, samples, stats, unit);
                break;

            case MetrologyStudyType.Linearity:
                AddLinearityCharts(charts, stats, unit);
                AddHistogram(charts, samples, stats, unit);
                break;

            case MetrologyStudyType.Stability:
                if (periodGroups is { Count: >= 2 })
                {
                    var groups = periodGroups
                        .Select(group => (group.Key, group.Samples))
                        .ToArray();
                    AddXbarR(charts, groups, stats, unit);
                }
                AddHistogram(charts, samples, stats, unit);
                break;

            case MetrologyStudyType.LoadingRepeatability:
                var loads = MetrologyGrouping.LoadGroups(samples);
                if (loads.Count >= 2)
                {
                    AddLoadingError(charts, loads, stats, unit);
                    AddXbarR(charts, loads, stats, unit);
                }
                AddHistogram(charts, samples, stats, unit);
                break;

            case MetrologyStudyType.GaugeCapability:
                if (referenceValue is { } gcReference && double.IsFinite(gcReference))
                    AddBiasTrend(charts, samples, gcReference, stats, unit);
                AddHistogram(charts, samples, stats, unit);
                break;

            case MetrologyStudyType.ProcessCapability:
                AddHistogram(charts, samples, stats, unit);
                break;

            case MetrologyStudyType.UncertaintyBudget:
                AddUncertaintyContribution(charts, stats);
                if (samples.Count >= 2)
                    AddHistogram(charts, samples, stats, unit);
                break;

            case MetrologyStudyType.Guardband:
                AddGuardbandChart(charts, samples, stats, unit);
                AddHistogram(charts, samples, stats, unit);
                break;
        }

        AddTimeDrift(charts, samples, stats, unit);
        return charts;
    }

    private static string? UnitText(string? unit)
        => string.IsNullOrWhiteSpace(unit) || unit == "未指定" ? null : unit.Trim();

    private static void AddHistogram(List<MetrologyChart> charts, IReadOnlyList<MetrologySample> samples,
        MetrologyStatistics stats, string? unit)
    {
        var values = samples.Select(sample => sample.Value).ToArray();
        if (values.Length < 2) return;
        var min = values.Min();
        var max = values.Max();
        var range = max - min;
        var points = new List<MetrologyChartPoint>();
        if (range <= 0)
        {
            points.Add(new MetrologyChartPoint(1, values.Length, Format(min)));
        }
        else
        {
            var count = Math.Clamp((int)Math.Ceiling(Math.Log2(values.Length) + 1), 3, 12);
            var width = range / count;
            var counts = new int[count];
            foreach (var value in values)
            {
                var index = (int)((value - min) / width);
                if (index >= count) index = count - 1;
                if (index < 0) index = 0;
                counts[index]++;
            }
            for (var i = 0; i < count; i++)
            {
                var low = min + i * width;
                var high = i == count - 1 ? max : min + (i + 1) * width;
                points.Add(new MetrologyChartPoint(Round(low + width / 2), counts[i], $"{Format(low)}–{Format(high)}"));
            }
        }
        charts.Add(new MetrologyChart(
            Histogram, "重复性直方图（测量值分布）", "histogram", "测量值", "频次",
            [new MetrologyChartSeries("频次", points)],
            Summary: $"n={values.Length}；均值 {Format(stats.Mean)}，标准差 {Format(stats.StandardDeviation)}；Sturges 分箱（3–12 箱）{(unit is null ? "" : $"，单位 {unit}")}。"));
    }

    private static void AddTimeDrift(List<MetrologyChart> charts, IReadOnlyList<MetrologySample> samples,
        MetrologyStatistics stats, string? unit)
    {
        var timed = samples
            .Where(sample => sample.MeasuredAt is not null)
            .OrderBy(sample => sample.MeasuredAt!.Value)
            .ThenBy(sample => sample.Index)
            .ToArray();
        if (timed.Length < 2) return;
        var first = timed[0].MeasuredAt!.Value;
        if (timed[^1].MeasuredAt!.Value <= first) return;

        var bucketCount = Math.Min(40, timed.Length);
        var bucketSize = (int)Math.Ceiling(timed.Length / (double)bucketCount);
        var points = new List<MetrologyChartPoint>();
        for (var start = 0; start < timed.Length; start += bucketSize)
        {
            var end = Math.Min(timed.Length, start + bucketSize);
            var slice = timed[start..end];
            var mean = slice.Average(sample => sample.Value);
            var middle = slice[slice.Length / 2].MeasuredAt!.Value;
            points.Add(new MetrologyChartPoint(
                Round((middle - first).TotalHours), Round(mean),
                middle.ToString("MM-dd HH:mm", Invariant)));
        }
        charts.Add(new MetrologyChart(
            TimeDrift, "时间漂移曲线（采集时间 vs 均值）", "line", "距首条样本时间（小时）",
            unit is null ? "测量值均值" : $"测量值均值（{unit}）",
            [new MetrologyChartSeries("均值", points)],
            [new MetrologyChartReferenceLine("总均值", Round(stats.Mean))],
            $"按 MeasuredAt 排序（{timed.Length}/{samples.Count} 条带采集时间）；横轴为距首条样本的小时数，最多 40 个时间桶；用于观察环境/设备随时间的漂移。"));
    }

    private static readonly (double D3, double D4, double D2)[] ControlChartConstants =
    [
        (0, 0, 0), (0, 0, 0),
        (0, 3.267, 1.128), (0, 2.574, 1.693), (0, 2.282, 2.059), (0, 2.114, 2.326),
        (0, 2.004, 2.534), (0.076, 1.924, 2.704), (0.136, 1.864, 2.847), (0.184, 1.816, 2.970),
        (0.223, 1.777, 3.078)
    ];

    private static void AddXbarR(List<MetrologyChart> charts,
        IReadOnlyList<(string Key, IReadOnlyList<MetrologySample> Samples)> groups,
        MetrologyStatistics stats, string? unit)
    {
        if (groups.Count < 2) return;
        var means = groups.Select(group => group.Samples.Average(sample => sample.Value)).ToArray();
        var ranges = groups.Select(group =>
        {
            var values = group.Samples.Select(sample => sample.Value).ToArray();
            return values.Max() - values.Min();
        }).ToArray();
        var allValues = groups.SelectMany(group => group.Samples).Select(sample => sample.Value).ToArray();
        var grand = means.Average();
        var sigma = SampleStdDev(allValues);
        var upper = grand + 3 * sigma;
        var lower = grand - 3 * sigma;
        var yAxis = unit is null ? "子组均值" : $"子组均值（{unit}）";

        var xbarPoints = groups.Select((group, index) =>
            new MetrologyChartPoint(index + 1, Round(means[index]), group.Key)).ToArray();
        charts.Add(new MetrologyChart(
            Xbar, "Xbar 图（子组均值）", "line", "子组序号", yAxis,
            [new MetrologyChartSeries("子组均值", xbarPoints)],
            [
                new MetrologyChartReferenceLine("CL 总均值", Round(grand)),
                new MetrologyChartReferenceLine("UCL +3σ", Round(upper)),
                new MetrologyChartReferenceLine("LCL −3σ", Round(lower))
            ],
            $"子组 k={groups.Count}；CL={Format(grand)}；UCL={Format(upper)}；LCL={Format(lower)}；控制限=CL±3σ（σ 为全部样本的样本标准差）。"));

        var rBar = ranges.Average();
        var averageSize = Math.Clamp((int)Math.Round(groups.Average(group => group.Samples.Count)), 2, 10);
        var (d3, d4, _) = ControlChartConstants[averageSize];
        var rUpper = d4 * rBar;
        var rLower = d3 * rBar;
        var rPoints = groups.Select((group, index) =>
            new MetrologyChartPoint(index + 1, Round(ranges[index]), group.Key)).ToArray();
        charts.Add(new MetrologyChart(
            Range, "R 图（子组极差）", "line", "子组序号", unit is null ? "子组极差" : $"子组极差（{unit}）",
            [new MetrologyChartSeries("子组极差", rPoints)],
            [
                new MetrologyChartReferenceLine("Rbar 平均极差", Round(rBar)),
                new MetrologyChartReferenceLine("R UCL (D4·Rbar)", Round(rUpper)),
                new MetrologyChartReferenceLine("R LCL (D3·Rbar)", Round(rLower))
            ],
            $"子组 k={groups.Count}；Rbar={Format(rBar)}；子组大小 n≈{averageSize}；UCL=D4·Rbar={Format(rUpper)}，LCL=D3·Rbar={Format(rLower)}（D3/D4 查表）。"));
    }

    private static void AddBiasTrend(List<MetrologyChart> charts, IReadOnlyList<MetrologySample> samples,
        double reference, MetrologyStatistics stats, string? unit)
    {
        if (samples.Count < 2) return;
        var points = new List<MetrologyChartPoint>();
        double running = 0;
        var ordered = samples.OrderBy(sample => sample.Index).ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            running += ordered[i].Value - reference;
            points.Add(new MetrologyChartPoint(i + 1, Round(running / (i + 1)), ordered[i].MeasuredAt?.ToString("MM-dd HH:mm", Invariant)));
        }
        charts.Add(new MetrologyChart(
            BiasTrend, "偏倚趋势图（累计平均偏倚）", "line", "样本序号（按 Index）",
            unit is null ? "偏倚（实测值 − 参考值）" : $"偏倚（实测值 − 参考值，{unit}）",
            [new MetrologyChartSeries("累计平均偏倚", Downsample(points, 60))],
            [new MetrologyChartReferenceLine("零偏倚", 0)],
            $"参考值 {Format(reference)}；纵轴为截至当前样本的累计平均偏倚（实测值 − 参考值）；大样本等距降采样至最多 60 点（保留首尾）；整体偏倚 {Format(stats.Bias ?? double.NaN)}。"));
    }

    private static void AddLinearityCharts(List<MetrologyChart> charts, MetrologyStatistics stats, string? unit)
    {
        if (stats.LinearityReferences is not { Count: >= 2 } references) return;
        if (stats.Slope is not { } slope || stats.Intercept is not { } intercept) return;
        var unitText = unit ?? "测量单位";
        var scatterPoints = references.Select(reference => new MetrologyChartPoint(
            Round(reference.Reference), Round(reference.MeanBias), Format(reference.Reference),
            Lower: Round(reference.MeanBias - reference.StdDev),
            Upper: Round(reference.MeanBias + reference.StdDev))).ToArray();
        var minReference = references.Min(reference => reference.Reference);
        var maxReference = references.Max(reference => reference.Reference);
        double Fit(double x) => intercept + (slope - 1) * x;
        var fitPoints = new[]
        {
            new MetrologyChartPoint(Round(minReference), Round(Fit(minReference)), Format(minReference)),
            new MetrologyChartPoint(Round(maxReference), Round(Fit(maxReference)), Format(maxReference))
        };
        charts.Add(new MetrologyChart(
            LinearityRegression, "线性回归图（参考值 vs 偏倚）", "scatter", $"参考值（{unitText}）",
            $"偏倚 = 实测均值 − 参考值（{unitText}）",
            [
                new MetrologyChartSeries("各参考值偏倚（均值 ± 组内 SD）", scatterPoints, "points"),
                new MetrologyChartSeries("OLS 拟合：偏倚 = 截距 + (斜率−1)·参考值", fitPoints, "line")
            ],
            [new MetrologyChartReferenceLine("零偏倚", 0)],
            $"OLS：偏倚 = {Format(intercept)} + ({Format(slope)} − 1)·x；R²={Format(stats.RSquared ?? double.NaN)}；斜率 95% CI [{Format(stats.SlopeCiLow ?? double.NaN)}, {Format(stats.SlopeCiHigh ?? double.NaN)}]。"));

        var barPoints = references.Select((reference, index) => new MetrologyChartPoint(
            index + 1, Round(reference.MeanBias),
            $"参考 {Format(reference.Reference)}（n={reference.Replicates}）",
            Lower: Round(reference.MeanBias - reference.StdDev),
            Upper: Round(reference.MeanBias + reference.StdDev))).ToArray();
        charts.Add(new MetrologyChart(
            LinearityBias, "偏倚分布图（各参考值）", "bar", "参考值分组",
            $"平均偏倚（{unitText}）",
            [new MetrologyChartSeries("平均偏倚 ± 组内 SD", barPoints)],
            [new MetrologyChartReferenceLine("零偏倚", 0)],
            $"各参考值重复次数 {stats.MinReplicatesPerReference?.ToString(Invariant) ?? "—"}–{references.Max(reference => reference.Replicates)}；误差条为组内样本标准差。"));
    }

    private static void AddOperatorComparison(List<MetrologyChart> charts, IReadOnlyList<MetrologySample> samples,
        MetrologyStatistics stats, string? unit)
    {
        var appraisers = samples
            .Where(sample => !string.IsNullOrWhiteSpace(sample.Appraiser))
            .Select(sample => sample.Appraiser!.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var parts = samples
            .Where(sample => !string.IsNullOrWhiteSpace(sample.Part))
            .Select(sample => sample.Part!.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        if (appraisers.Length < 2 || parts.Length < 2) return;

        var series = new List<MetrologyChartSeries>();
        foreach (var appraiser in appraisers)
        {
            var points = new List<MetrologyChartPoint>();
            for (var index = 0; index < parts.Length; index++)
            {
                var cell = samples.Where(sample =>
                    sample.Appraiser?.Trim() == appraiser && sample.Part?.Trim() == parts[index]).ToArray();
                if (cell.Length == 0) continue;
                points.Add(new MetrologyChartPoint(index + 1, Round(cell.Average(sample => sample.Value)), parts[index]));
            }
            if (points.Count > 0) series.Add(new MetrologyChartSeries($"评价人 {appraiser}", points));
        }
        if (series.Count < 2) return;
        charts.Add(new MetrologyChart(
            OperatorComparison, "操作员对比图（各工件均值）", "line", "工件序号",
            unit is null ? "测量值均值" : $"测量值均值（{unit}）",
            series,
            [new MetrologyChartReferenceLine("总均值", Round(stats.Mean))],
            $"按评价人分组比较各工件均值；%AV={Format(stats.PercentAv ?? double.NaN)}%（研究变差占比）；再现性研究变差 AV={Format((stats.ReproducibilityStdDev ?? double.NaN) * 6)}。"));
    }

    private static void AddGrrContribution(List<MetrologyChart> charts, MetrologyStatistics stats)
    {
        if (stats.PercentGrr is null) return;
        var items = new (string Label, double? Value)[]
        {
            ("Repeatability (EV)", stats.PercentEv),
            ("Reproducibility (AV)", stats.PercentAv),
            ("GR&R 合计", stats.PercentGrr),
            ("Part variation (PV)", stats.PercentPv)
        };
        if (items.Any(item => item.Value is null)) return;
        var points = items.Select((item, index) =>
            new MetrologyChartPoint(index + 1, Round(item.Value!.Value), item.Label)).ToArray();
        charts.Add(new MetrologyChart(
            GrrContribution, "GR&R 贡献率图（%Study Variation）", "bar", "变差来源", "%Study Variation（6σ 占比）",
            [new MetrologyChartSeries("%Study Variation", points)],
            [
                new MetrologyChartReferenceLine("可接受 10%", 10),
                new MetrologyChartReferenceLine("不可接受 30%", 30)
            ],
            $"EV={Format(stats.PercentEv ?? double.NaN)}%，AV={Format(stats.PercentAv ?? double.NaN)}%，GR&R={Format(stats.PercentGrr ?? double.NaN)}%，PV={Format(stats.PercentPv ?? double.NaN)}%；阈值 10%/30%。"));
    }

    private static void AddLoadingError(List<MetrologyChart> charts,
        IReadOnlyList<(string Key, IReadOnlyList<MetrologySample> Samples)> loads,
        MetrologyStatistics stats, string? unit)
    {
        var grand = loads.SelectMany(load => load.Samples).Average(sample => sample.Value);
        var points = new List<MetrologyChartPoint>();
        for (var index = 0; index < loads.Count; index++)
        {
            var values = loads[index].Samples.Select(sample => sample.Value).ToArray();
            var mean = values.Average();
            var sd = SampleStdDev(values);
            points.Add(new MetrologyChartPoint(
                index + 1, Round(mean - grand), loads[index].Key,
                Lower: Round(mean - grand - sd), Upper: Round(mean - grand + sd)));
        }
        charts.Add(new MetrologyChart(
            LoadingError, "装夹误差分布（各次装夹相对总均值偏移）", "bar", "装夹序号（Load）",
            unit is null ? "装夹均值偏移" : $"装夹均值偏移（{unit}）",
            [new MetrologyChartSeries("装夹均值偏移 ± 装夹内 SD", points)],
            [new MetrologyChartReferenceLine("总均值", 0)],
            $"装夹内 SD={Format(stats.RepeatabilityStdDev ?? double.NaN)}；总 SD={Format((stats.ExpandedUncertainty ?? double.NaN) / 3)}；误差条为每次装夹内样本标准差。"));
    }

    private static void AddUncertaintyContribution(List<MetrologyChart> charts, MetrologyStatistics stats)
    {
        if (stats.UncertaintyComponents is not { Count: > 0 } components) return;
        var ordered = components.OrderByDescending(c => c.ContributionPercent).ToArray();
        var points = ordered
            .Select((c, idx) => new MetrologyChartPoint(idx + 1, Round(c.ContributionPercent), c.Name))
            .ToArray();
        charts.Add(new MetrologyChart(
            UncertaintyContribution,
            "不确定度分量方差贡献率（Pareto）",
            "bar",
            "不确定度分量",
            "方差贡献率（%）",
            [new MetrologyChartSeries("方差贡献率 %", points)],
            Summary: $"u_c={Format(stats.CombinedUncertainty ?? double.NaN)}；k={Format(stats.CoverageFactor ?? double.NaN)}；U={Format(stats.ExpandedUncertainty ?? double.NaN)}。"));
    }

    private static void AddGuardbandChart(List<MetrologyChart> charts, IReadOnlyList<MetrologySample> samples,
        MetrologyStatistics stats, string? unit)
    {
        if (samples.Count == 0 || stats.AcceptanceLower is null || stats.AcceptanceUpper is null) return;
        var points = Downsample(samples
            .Select((sample, index) => new MetrologyChartPoint(index + 1, Round(sample.Value), $"#{sample.Index}"))
            .ToList(), 200);
        var refLines = new List<MetrologyChartReferenceLine>
        {
            new("接收下限 AL", Round(stats.AcceptanceLower.Value)),
            new("接收上限 AU", Round(stats.AcceptanceUpper.Value))
        };
        if (stats.RejectionLower is { } rl) refLines.Add(new("拒收下限 RL", Round(rl)));
        if (stats.RejectionUpper is { } ru) refLines.Add(new("拒收上限 RU", Round(ru)));

        charts.Add(new MetrologyChart(
            GuardbandDecision,
            "临界尺寸保护带判定分布",
            "line",
            "样本序号",
            unit is null ? "测量值" : $"测量值（{unit}）",
            [new MetrologyChartSeries("实测值", points)],
            refLines,
            $"保护带 g={Format(stats.GuardbandWidth ?? double.NaN)}；合格 {stats.ConformantCount ?? 0} / 待复核 {stats.ReviewCount ?? 0} / 不合格 {stats.NonConformantCount ?? 0}。"));
    }

    private static List<MetrologyChartPoint> Downsample(List<MetrologyChartPoint> points, int maxPoints)
    {
        if (points.Count <= maxPoints) return points;
        var step = (points.Count - 1) / (double)(maxPoints - 1);
        var result = new List<MetrologyChartPoint>(maxPoints);
        for (var i = 0; i < maxPoints; i++) result.Add(points[(int)Math.Round(i * step)]);
        return result;
    }

    private static string Format(double value)
        => double.IsFinite(value) ? value.ToString("0.######", Invariant) : "—";

    private static double Round(double value)
        => double.IsFinite(value) ? Math.Round(value, 6) : value;

    private static double SampleStdDev(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return 0;
        var mean = values.Average();
        return Math.Sqrt(values.Sum(value => (value - mean) * (value - mean)) / (values.Count - 1));
    }
}
