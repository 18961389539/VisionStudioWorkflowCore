using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// GD&T（形位公差）2D 基础件：基准系、真实位置度、圆跳动/全跳动（2026-10-27）。
///
/// 现场现状：`measure.parallelism` / `measure.perpendicularity` / `measure.concentricity` 只回答
/// "两条线差多少度""两个圆偏多少"，但图纸上最常见的三个框格——位置度 ⌖、圆跳动 ↗、基准 A|B——
/// 无法表达。工程师只能把偏差抄到 Excel 里手算，既无法进流程判定，也无法留痕。
///
/// 本文件补三个纯几何节点（不动引擎、不依赖 OpenCV）：
/// - tolerance.datum：把"基准 A 线 + 基准 B 点"折算成基准坐标系（原点 + X 轴位姿）；
/// - tolerance.position：位置度，输出图纸上写的 Ø 偏差（2×径向），支持矩形公差带与 MMC 补偿；
/// - tolerance.runout：圆跳动 / 全跳动，在基准坐标系里取径向或轴向的 FIM（最大读数差）。
///
/// 口径与兄弟节点保持一致：
/// - 0 = 关闭门限（withinTolerance 恒为 true），负值/非有限值直接报错；
/// - 尺寸单位完全跟随输入坐标（未标定为像素，标定后为 mm），节点不做任何隐式换算；
/// - 输入几何非法（零长度线、负半径、坐标越界）硬失败；样本不足/覆盖不足返回 found=false。
/// </summary>

public sealed class RunoutToleranceNode : IVisionNodeExecutor
{
    public string Type => "tolerance.runout";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var unit = GdtMath.RequireUnit(node, Type);
        var mode = node.GetString("mode", "radial").Trim().ToLowerInvariant();
        if (mode is not ("radial" or "axial"))
            throw new InvalidOperationException("tolerance.runout mode must be radial or axial.");

        var tolerance = node.GetDouble("tolerance", 0);
        if (!double.IsFinite(tolerance) || tolerance is < 0 or > 1_000_000)
            throw new InvalidOperationException("tolerance.runout tolerance must be finite within 0..1000000 (0 disables).");

        var minCoverageDeg = node.GetDouble("minCoverageDeg", 270);
        if (!double.IsFinite(minCoverageDeg) || minCoverageDeg is < 0 or > 360)
            throw new InvalidOperationException("tolerance.runout minCoverageDeg must be finite within 0..360.");
        var minAxialSamples = node.GetInt("minAxialSamples", 8);
        var minAxialSpan = node.GetDouble("minAxialSpan", 0);
        if (minAxialSamples is < 3 or > 20000 || !double.IsFinite(minAxialSpan) || minAxialSpan < 0)
            throw new InvalidOperationException("tolerance.runout axial sampling gates are invalid.");

        var datum = GdtMath.ReadDatum(context, "datum", Type);
        if (context.TryGetValue("datumUnit", out var datumUnitValue))
        {
            var datumUnit = datumUnitValue.Require<string>("datumUnit").Trim();
            if (!string.Equals(datumUnit, unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"tolerance.runout unit '{unit}' does not match datum unit '{datumUnit}'. Wire tolerance.datum.unit into datumUnit or align both labels.");
        }
        if (context.TryGetValue("datumValid", out var datumValidValue) && !datumValidValue.Require<bool>("datumValid"))
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "invalid-datum", nodeType: Type));
        var samples = context.Require<IReadOnlyList<VisionPoint2D>>("samples");
        if (samples.Count > ToleranceGeometry.MaxPoints)
            throw new InvalidOperationException(
                $"tolerance.runout sample budget exceeded (max {ToleranceGeometry.MaxPoints} points).");

        if (samples.Count < 3)
        {
            var reason = "insufficient-samples";
            var diag = CoordinateValidation.Diagnostics(Type, ("found", false), ("reason", reason),
                ("sampleCount", samples.Count), ("withinTolerance", false), ("evaluationState", "not-evaluated"));
            return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(false), ["sampleCount"] = VisionValue.Integer(samples.Count),
                ["withinTolerance"] = VisionValue.Boolean(false), ["toleranceEnabled"] = VisionValue.Boolean(false),
                ["evaluationState"] = VisionValue.String("not-evaluated"),
                ["diagnostics"] = VisionValue.String(diag)
            }, new Dictionary<string, object?> { ["found"] = false, ["reason"] = reason, ["diagnostics"] = diag }));
        }

        var values = new double[samples.Count];
        var angles = new double[samples.Count];
        for (var index = 0; index < samples.Count; index++)
        {
            var point = samples[index];
            GdtMath.Finite(point.X, point.Y);
            var local = GdtMath.ToDatum(datum, point);
            values[index] = mode == "radial"
                ? Math.Sqrt(local.X * local.X + local.Y * local.Y)
                : local.X;
            angles[index] = GdtMath.NormalizeAngle(Math.Atan2(local.Y, local.X) * 180.0 / Math.PI);
        }

        var coverageDeg = mode == "radial" ? Coverage(angles) : values.Max() - values.Min();
        var maxAngularGapLimit = node.GetDouble("maxAngularGapDeg", 0);
        if (!double.IsFinite(maxAngularGapLimit) || maxAngularGapLimit is < 0 or > 360)
            throw new InvalidOperationException("tolerance.runout maxAngularGapDeg must be within 0..360 (0 disables the independent gap gate).");
        double maxGapDeg = 0, gapStartDeg = 0, gapEndDeg = 0;
        var gapStartSampleIndex = -1;
        if (mode == "radial")
        {
            var order = Enumerable.Range(0, samples.Count).OrderBy(index => angles[index]).ToArray();
            for (var slot = 0; slot < order.Length; slot++)
            {
                var current = order[slot];
                var next = order[(slot + 1) % order.Length];
                var nextAngle = slot + 1 < order.Length ? angles[next] : angles[next] + 360;
                var gap = nextAngle - angles[current];
                if (gap <= maxGapDeg) continue;
                maxGapDeg = gap;
                gapStartDeg = angles[current];
                gapEndDeg = nextAngle;
                gapStartSampleIndex = current;
            }
        }
        var samplingPlanValid = mode == "radial"
            ? coverageDeg + 1e-9 >= minCoverageDeg
              && (maxAngularGapLimit <= 0 || maxGapDeg <= maxAngularGapLimit + 1e-9)
            : samples.Count >= minAxialSamples && coverageDeg + 1e-9 >= minAxialSpan;
        if (!samplingPlanValid)
            return ValueTask.FromResult(SamplingPlanFailure(samples.Count, mode, coverageDeg, minCoverageDeg, minAxialSamples, minAxialSpan));

        var maxIndex = 0;
        var minIndex = 0;
        var sum = 0d;
        for (var index = 0; index < values.Length; index++)
        {
            if (values[index] > values[maxIndex]) maxIndex = index;
            if (values[index] < values[minIndex]) minIndex = index;
            sum += values[index];
        }

        var runout = values[maxIndex] - values[minIndex];
        var mean = sum / values.Length;
        // 逐点读数 + 最大角度缺口：只给高低点无法复现 FIM，也看不出漏采区域。
        var readings = Enumerable.Range(0, samples.Count).Select(index =>
        {
            var local = GdtMath.ToDatum(datum, samples[index]);
            return new
            {
                index,
                angleDeg = Math.Round(angles[index], 6),
                x = Math.Round(samples[index].X, 6),
                y = Math.Round(samples[index].Y, 6),
                datumX = Math.Round(local.X, 6),
                datumY = Math.Round(local.Y, 6),
                value = Math.Round(values[index], 6)
            };
        }).ToArray();
        var readingsJson = System.Text.Json.JsonSerializer.Serialize(readings);
        var toleranceEnabled = tolerance > 0;
        var within = toleranceEnabled && runout <= tolerance + 1e-9;
        var evaluationState = !toleranceEnabled ? "not-evaluated" : within ? "pass" : "fail";
        var sortedForStep = angles.OrderBy(angle => angle).ToArray();
        var angularStepDeg = sortedForStep.Length > 1 ? 360d / sortedForStep.Length : 0;
        // 两次采样之间的窄峰无法从现有数据证明；接近阈值时明确要求加密复测。
        var recheckRecommended = toleranceEnabled && Math.Abs(runout - tolerance) <= Math.Max(maxGapDeg, angularStepDeg);

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("unit", unit), ("mode", mode), ("sampleCount", samples.Count),
            ("runout", runout), ("minValue", values[minIndex]), ("maxValue", values[maxIndex]),
            ("meanValue", mean), ("coverageDeg", coverageDeg), ("tolerance", tolerance),
            ("readingsJsonCount", readings.Length),
            ("maxAngularGapDeg", mode == "radial" ? maxGapDeg : null),
            ("maxAngularGapLimitDeg", mode == "radial" ? maxAngularGapLimit : null),
            ("maxAngularGapStartIndex", mode == "radial" ? gapStartSampleIndex : null),
            ("angularStepDeg", angularStepDeg),
            ("samplingDirection", "increasing atan2 angle; image y-down => clockwise on screen"),
            ("recheckRecommended", recheckRecommended),
            ("measurementKind", "planar-projection"), ("datumAxisAngleDeg", datum.ThetaDeg),
            ("totalRunout3DSupported", false), ("withinTolerance", within));

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(true),
            ["sampleCount"] = VisionValue.Integer(samples.Count),
            ["runout"] = VisionValue.Double(runout),
            ["minValue"] = VisionValue.Double(values[minIndex]),
            ["maxValue"] = VisionValue.Double(values[maxIndex]),
            ["meanValue"] = VisionValue.Double(mean),
            ["withinTolerance"] = VisionValue.Boolean(within),
            ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["samplingPlanValid"] = VisionValue.Boolean(true),
            ["coverageDeg"] = VisionValue.Double(coverageDeg),
            ["readingsJson"] = VisionValue.String(readingsJson),
            // 本节点只处理像平面内的投影轮廓，不能表征主轴倾斜/轴线直线度/真实三维全跳动。
            ["measurementKind"] = VisionValue.String("planar-projection"),
            ["projectionPlane"] = VisionValue.String("XY"),
            ["datumAxisAngleDeg"] = VisionValue.Double(datum.ThetaDeg),
            ["totalRunout3DSupported"] = VisionValue.Boolean(false),
            ["highPoint"] = VisionValue.Point(samples[maxIndex]),
            ["lowPoint"] = VisionValue.Point(samples[minIndex]),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (mode == "radial")
        {
            outputs["coverageDeg"] = VisionValue.Double(coverageDeg);
            outputs["highAngleDeg"] = VisionValue.Double(angles[maxIndex]);
            outputs["lowAngleDeg"] = VisionValue.Double(angles[minIndex]);
            outputs["maxAngularGapDeg"] = VisionValue.Double(maxGapDeg);
            outputs["maxAngularGapStartDeg"] = VisionValue.Double(gapStartDeg);
            outputs["maxAngularGapEndDeg"] = VisionValue.Double(gapEndDeg);
            outputs["maxAngularGapStartIndex"] = VisionValue.Integer(gapStartSampleIndex);
            outputs["maxAngularGapLimitDeg"] = VisionValue.Double(maxAngularGapLimit);
            outputs["angularStepDeg"] = VisionValue.Double(angularStepDeg);
            outputs["samplingDirection"] = VisionValue.String("increasing atan2 angle; image y-down => clockwise on screen");
            outputs["recheckRecommended"] = VisionValue.Boolean(recheckRecommended);
        }

        var pointOverlays = new List<VisionOverlay>
        {
            new("runout-high", VisionOverlayType.Point,
                X: samples[maxIndex].X, Y: samples[maxIndex].Y, Label: $"max {values[maxIndex]:0.###}"),
            new("runout-low", VisionOverlayType.Point,
                X: samples[minIndex].X, Y: samples[minIndex].Y, Label: $"min {values[minIndex]:0.###}")
        };
        if (mode == "radial" && mean > 0)
        {
            pointOverlays.Add(new VisionOverlay("runout-nominal", VisionOverlayType.Circle,
                X: datum.X, Y: datum.Y, Radius: mean, Label: $"FIM {runout:0.###}"));
        }

        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["unit"] = unit, ["mode"] = mode, ["sampleCount"] = samples.Count,
                ["runout"] = runout, ["minValue"] = values[minIndex], ["maxValue"] = values[maxIndex],
                ["meanValue"] = mean, ["coverageDeg"] = coverageDeg, ["tolerance"] = tolerance,
                ["withinTolerance"] = within, ["toleranceEnabled"] = toleranceEnabled,
                ["evaluationState"] = evaluationState, ["samplingPlanValid"] = true,
                ["measurementKind"] = "planar-projection", ["projectionPlane"] = "XY",
                ["readingsJson"] = readingsJson,
                ["datumAxisAngleDeg"] = datum.ThetaDeg, ["totalRunout3DSupported"] = false,
                ["datumApplied"] = true, ["diagnostics"] = diagnostics
            }, pointOverlays));
    }

    private static NodeExecutorResult SamplingPlanFailure(int count, string mode, double coverage,
        double minCoverageDeg, int minAxialSamples, double minAxialSpan)
    {
        var reason = mode == "radial" ? "insufficient-angular-coverage" : "insufficient-axial-sampling";
        var diag = CoordinateValidation.Diagnostics("tolerance.runout", ("found", false), ("reason", reason),
            ("sampleCount", count), ("coverage", coverage), ("minCoverageDeg", minCoverageDeg),
            ("minAxialSamples", minAxialSamples), ("minAxialSpan", minAxialSpan),
            ("withinTolerance", false), ("samplingPlanValid", false), ("evaluationState", "not-evaluated"));
        return new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(false), ["sampleCount"] = VisionValue.Integer(count),
            ["coverageDeg"] = VisionValue.Double(coverage), ["withinTolerance"] = VisionValue.Boolean(false),
            ["toleranceEnabled"] = VisionValue.Boolean(false),
            ["samplingPlanValid"] = VisionValue.Boolean(false), ["evaluationState"] = VisionValue.String("not-evaluated"),
            ["diagnostics"] = VisionValue.String(diag)
        }, new Dictionary<string, object?> { ["found"] = false, ["reason"] = reason, ["diagnostics"] = diag });
    }

    /// <summary>覆盖角 = 360° − 相邻样本的最大角度缺口（与 measure.roundness 同口径）。</summary>
    private static double Coverage(double[] angles)
    {
        var sorted = angles.OrderBy(angle => angle).ToArray();
        var largestGap = 0d;
        for (var index = 0; index < sorted.Length; index++)
        {
            var next = index + 1 < sorted.Length ? sorted[index + 1] : sorted[0] + 360.0;
            largestGap = Math.Max(largestGap, next - sorted[index]);
        }
        return Math.Max(0, 360.0 - largestGap);
    }
}
