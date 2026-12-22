using System.Globalization;
using System.Net;
using System.Text;

namespace VisionStudio.Api.Metrology;

/// <summary>把 <see cref="MetrologyChart"/> 渲染为内联 SVG，用于打印 HTML/PDF 报告；与界面图表共用后端同一份图表数据。</summary>
public static class MetrologyReportSvg
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] Palette = ["#2563eb", "#dc2626", "#059669", "#d97706", "#7c3aed", "#0891b2"];

    public static string Render(MetrologyChart chart)
    {
        ArgumentNullException.ThrowIfNull(chart);
        const double width = 640, height = 280, left = 64, right = 18, top = 34, bottom = 52;
        var plotW = width - left - right;
        var plotH = height - top - bottom;
        var allSeries = (chart.Series ?? []).Where(series => series.Points.Count > 0).ToArray();
        if (allSeries.Length == 0) return string.Empty;
        var referenceLines = (chart.ReferenceLines ?? []).Where(line => line.Axis != "x").ToArray();
        var isBar = chart.Kind is "histogram" or "bar";
        IReadOnlyList<MetrologyChartPoint> barPoints = isBar ? allSeries[0].Points : [];
        var points = allSeries.SelectMany(series => series.Points).ToArray();
        var yValues = new List<double>();
        foreach (var point in points)
        {
            yValues.Add(point.Y);
            if (point.Lower is { } lower) yValues.Add(lower);
            if (point.Upper is { } upper) yValues.Add(upper);
        }
        foreach (var line in referenceLines) yValues.Add(line.Value);
        var yMin = yValues.Count == 0 ? 0 : yValues.Min();
        var yMax = yValues.Count == 0 ? 1 : yValues.Max();
        if (yMax - yMin < 1e-12) { yMin -= 1; yMax += 1; }
        var yPad = (yMax - yMin) * 0.08;
        yMin -= yPad;
        yMax += yPad;
        double xMin, xMax;
        if (isBar) { xMin = 0; xMax = Math.Max(1, barPoints.Count); }
        else
        {
            xMin = points.Min(point => point.X);
            xMax = points.Max(point => point.X);
            if (xMax - xMin < 1e-12) { xMin -= 1; xMax += 1; }
        }
        double ScaleX(double x) => left + (x - xMin) / (xMax - xMin) * plotW;
        double ScaleY(double y) => top + plotH - (y - yMin) / (yMax - yMin) * plotH;
        var builder = new StringBuilder();
        builder.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 ").Append(Format(width)).Append(' ')
            .Append(Format(height)).Append("\" role=\"img\" aria-label=\"").Append(Escape(chart.Title)).AppendLine("\" class=\"msa-chart\">");
        builder.Append("<rect x=\"0\" y=\"0\" width=\"").Append(Format(width)).Append("\" height=\"").Append(Format(height)).AppendLine("\" fill=\"#fff\"/>");
        builder.Append("<text x=\"").Append(Format(left)).Append("\" y=\"20\" font-size=\"13\" font-weight=\"600\" fill=\"#111827\">")
            .Append(Escape(chart.Title)).AppendLine("</text>");
        builder.Append("<rect x=\"").Append(Format(left)).Append("\" y=\"").Append(Format(top)).Append("\" width=\"")
            .Append(Format(plotW)).Append("\" height=\"").Append(Format(plotH)).AppendLine("\" fill=\"none\" stroke=\"#d1d5db\"/>");

        // Y 轴刻度与网格线
        const int yTicks = 4;
        for (var i = 0; i <= yTicks; i++)
        {
            var value = yMin + (yMax - yMin) * i / yTicks;
            var y = ScaleY(value);
            builder.Append("<line x1=\"").Append(Format(left)).Append("\" y1=\"").Append(Format(y)).Append("\" x2=\"")
                .Append(Format(left + plotW)).Append("\" y2=\"").Append(Format(y)).AppendLine("\" stroke=\"#f1f5f9\"/>");
            builder.Append("<text x=\"").Append(Format(left - 6)).Append("\" y=\"").Append(Format(y + 3))
                .Append("\" font-size=\"10\" text-anchor=\"end\" fill=\"#4b5563\">").Append(Escape(FormatTick(value))).AppendLine("</text>");
        }

        if (isBar)
        {
            var baselineValue = Math.Clamp(0d, yMin, yMax);
            var baseline = ScaleY(baselineValue);
            var slot = plotW / Math.Max(1, barPoints.Count);
            for (var i = 0; i < barPoints.Count; i++)
            {
                var point = barPoints[i];
                var center = left + (i + 0.5) * slot;
                var barWidth = slot * 0.58;
                var topY = Math.Min(ScaleY(point.Y), baseline);
                var barHeight = Math.Max(1, Math.Abs(ScaleY(point.Y) - baseline));
                var color = Palette[0];
                builder.Append("<rect x=\"").Append(Format(center - barWidth / 2)).Append("\" y=\"").Append(Format(topY))
                    .Append("\" width=\"").Append(Format(barWidth)).Append("\" height=\"").Append(Format(barHeight))
                    .Append("\" fill=\"").Append(color).Append("\" fill-opacity=\"0.78\"><title>")
                    .Append(Escape($"{point.Label ?? Format(point.X)}: {Format(point.Y)}")).AppendLine("</title></rect>");
                if (point.Lower is { } lower && point.Upper is { } upper)
                {
                    var yLow = ScaleY(lower);
                    var yHigh = ScaleY(upper);
                    builder.Append("<line x1=\"").Append(Format(center)).Append("\" y1=\"").Append(Format(yLow)).Append("\" x2=\"")
                        .Append(Format(center)).Append("\" y2=\"").Append(Format(yHigh)).AppendLine("\" stroke=\"#111827\" stroke-width=\"1\"/>");
                    builder.Append("<line x1=\"").Append(Format(center - 4)).Append("\" y1=\"").Append(Format(yLow)).Append("\" x2=\"")
                        .Append(Format(center + 4)).Append("\" y2=\"").Append(Format(yLow)).AppendLine("\" stroke=\"#111827\" stroke-width=\"1\"/>");
                    builder.Append("<line x1=\"").Append(Format(center - 4)).Append("\" y1=\"").Append(Format(yHigh)).Append("\" x2=\"")
                        .Append(Format(center + 4)).Append("\" y2=\"").Append(Format(yHigh)).AppendLine("\" stroke=\"#111827\" stroke-width=\"1\"/>");
                }
                AppendCategoryLabel(builder, center, top + plotH + 16, point.Label ?? Format(point.X), barPoints.Count);
            }
        }
        else
        {
            for (var seriesIndex = 0; seriesIndex < allSeries.Length; seriesIndex++)
            {
                var series = allSeries[seriesIndex];
                var color = Palette[seriesIndex % Palette.Length];
                var drawLine = chart.Kind == "line" ? series.Style != "points" : series.Style == "line";
                var drawPoints = series.Style != "line";
                if (drawLine && series.Points.Count >= 2)
                {
                    var ordered = series.Points.OrderBy(point => point.X).ToArray();
                    builder.Append("<polyline fill=\"none\" stroke=\"").Append(color).Append("\" stroke-width=\"2\" points=\"");
                    builder.Append(string.Join(' ', ordered.Select(point => $"{Format(ScaleX(point.X))},{Format(ScaleY(point.Y))}")));
                    builder.AppendLine("\"/>");
                }
                if (!drawPoints) continue;
                foreach (var point in series.Points)
                {
                    builder.Append("<circle cx=\"").Append(Format(ScaleX(point.X))).Append("\" cy=\"").Append(Format(ScaleY(point.Y)))
                        .Append("\" r=\"3.5\" fill=\"").Append(color).Append("\"><title>")
                        .Append(Escape($"{point.Label ?? Format(point.X)}: {Format(point.Y)}")).AppendLine("</title></circle>");
                }
                var first = series.Points[0];
                var last = series.Points[^1];
                if (series.Points.Count >= 1)
                {
                    AppendXLabel(builder, ScaleX(first.X), top + plotH + 16, first.Label ?? Format(first.X));
                    if (!ReferenceEquals(first, last) && Math.Abs(last.X - first.X) > 1e-12)
                        AppendXLabel(builder, ScaleX(last.X), top + plotH + 16, last.Label ?? Format(last.X));
                }
            }
        }

        // 参考线（控制限/中心线/阈值/零线）
        foreach (var line in referenceLines)
        {
            var y = ScaleY(line.Value);
            if (y < top || y > top + plotH) continue;
            builder.Append("<line x1=\"").Append(Format(left)).Append("\" y1=\"").Append(Format(y)).Append("\" x2=\"")
                .Append(Format(left + plotW)).Append("\" y2=\"").Append(Format(y))
                .AppendLine("\" stroke=\"#9ca3af\" stroke-dasharray=\"5 4\" stroke-width=\"1\"/>");
            builder.Append("<text x=\"").Append(Format(left + plotW - 4)).Append("\" y=\"").Append(Format(y - 4))
                .Append("\" font-size=\"9\" text-anchor=\"end\" fill=\"#6b7280\">")
                .Append(Escape($"{line.Name}={FormatTick(line.Value)}")).AppendLine("</text>");
        }

        if (!string.IsNullOrWhiteSpace(chart.YLabel))
            builder.Append("<text x=\"14\" y=\"").Append(Format(top + plotH / 2)).Append("\" font-size=\"10\" fill=\"#4b5563\" text-anchor=\"middle\" transform=\"rotate(-90 14 ")
                .Append(Format(top + plotH / 2)).Append(")\">").Append(Escape(chart.YLabel)).AppendLine("</text>");
        if (!string.IsNullOrWhiteSpace(chart.XLabel))
            builder.Append("<text x=\"").Append(Format(left + plotW / 2)).Append("\" y=\"").Append(Format(height - 8))
                .Append("\" font-size=\"10\" fill=\"#4b5563\" text-anchor=\"middle\">").Append(Escape(chart.XLabel)).AppendLine("</text>");
        builder.AppendLine("</svg>");
        return builder.ToString();
    }

    private static void AppendCategoryLabel(StringBuilder builder, double x, double y, string label, int count)
    {
        if (count > 10) return;
        AppendXLabel(builder, x, y, label);
    }

    private static void AppendXLabel(StringBuilder builder, double x, double y, string label)
    {
        var text = label.Length > 16 ? label[..15] + "…" : label;
        builder.Append("<text x=\"").Append(Format(x)).Append("\" y=\"").Append(Format(y))
            .Append("\" font-size=\"9\" text-anchor=\"middle\" fill=\"#4b5563\">").Append(Escape(text)).AppendLine("</text>");
    }

    private static string Format(double value) => value.ToString("0.######", Invariant);

    private static string FormatTick(double value)
    {
        var abs = Math.Abs(value);
        return abs != 0 && (abs >= 100000 || abs < 0.001)
            ? value.ToString("0.##e+0", Invariant)
            : value.ToString("0.######", Invariant);
    }

    private static string Escape(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
}
