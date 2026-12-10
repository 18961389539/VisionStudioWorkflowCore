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

public sealed class PositionToleranceNode : IVisionNodeExecutor
{
    public string Type => "tolerance.position";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var unit = GdtMath.RequireUnit(node, Type);
        var measurementOnly = node.GetBool("measurementOnly", false);
        var requireDatum = node.GetBool("requireDatum", false);
        var requireCalibratedUnit = node.GetBool("requireCalibratedUnit", false);
        var basicX = node.GetDouble("basicX", 0);
        var basicY = node.GetDouble("basicY", 0);
        GdtMath.Finite(basicX, basicY);

        var zoneType = node.GetString("zoneType", "diameter").Trim().ToLowerInvariant();
        if (zoneType is not ("diameter" or "rectangular"))
            throw new InvalidOperationException("tolerance.position zoneType must be diameter or rectangular.");

        var diameterTolerance = node.GetDouble("diameterTolerance", 0.2);
        var toleranceX = node.GetDouble("toleranceX", 0.1);
        var toleranceY = node.GetDouble("toleranceY", 0.1);
        foreach (var (name, value) in new[]
                 {
                     ("diameterTolerance", diameterTolerance), ("toleranceX", toleranceX), ("toleranceY", toleranceY)
                 })
        {
            if (!double.IsFinite(value) || value is < 0 or > 1_000_000)
                throw new InvalidOperationException($"tolerance.position {name} must be finite within 0..1000000 (0 disables).");
        }

        var featureType = node.GetString("featureType", "hole").Trim().ToLowerInvariant();
        if (featureType is not ("hole" or "pin"))
            throw new InvalidOperationException("tolerance.position featureType must be hole or pin.");
        var mmcBonus = node.GetBool("mmcBonus", false);
        var mmcSize = node.GetDouble("mmcSize", 0);
        if (mmcBonus)
        {
            if (!double.IsFinite(mmcSize) || mmcSize <= 0)
                throw new InvalidOperationException("tolerance.position mmcSize must be > 0 when MMC bonus is enabled.");
        }

        // 圆形公差的 MMC 补偿是“直径方向”的量；直接加到矩形带半宽会放大公差带语义。
        if (mmcBonus && zoneType == "rectangular")
            throw new InvalidOperationException(
                "tolerance.position MMC bonus applies to a diametral zone only; a rectangular zone needs separate X/Y bonus rules. Use zoneType=diameter or disable mmcBonus.");

        var activeAxes = zoneType == "diameter"
            ? diameterTolerance > 0 ? "diameter" : "none"
            : toleranceX > 0 && toleranceY > 0 ? "xy" : toleranceX > 0 ? "x" : toleranceY > 0 ? "y" : "none";
        var gateEnabled = activeAxes != "none";
        var gateDisabledReason = gateEnabled
            ? null
            : zoneType == "diameter"
                ? "diameterTolerance=0 disables the diametral gate"
                : "toleranceX=0 and toleranceY=0 disable both rectangular axes";
        // 全关判定必须有显式声明，避免“忘了填公差”被当成合格。
        if (!gateEnabled && !measurementOnly)
            throw new InvalidOperationException(
                $"tolerance.position has no active tolerance axis ({gateDisabledReason}). Set measurementOnly=true for a measurement-only run.");

        NodeExecutorResult Fail(string reason, string detail) => new(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = VisionValue.Boolean(false),
                ["withinTolerance"] = VisionValue.Boolean(false),
                ["gateEnabled"] = VisionValue.Boolean(false),
                ["activeAxes"] = VisionValue.String("none"),
                ["reason"] = VisionValue.String(reason),
                ["diagnostics"] = VisionValue.String(CoordinateValidation.Diagnostics(
                    Type, ("found", false), ("reason", reason), ("detail", detail), ("unit", unit)))
            },
            new Dictionary<string, object?>
            {
                ["found"] = false, ["reason"] = reason, ["detail"] = detail,
                ["withinTolerance"] = false, ["gateEnabled"] = false, ["activeAxes"] = "none"
            });

        var hasPoint = context.TryGetValue("point", out var pointValue);
        var hasCircle = context.TryGetValue("circle", out var circleValue);
        if (hasPoint == hasCircle)
            throw new InvalidOperationException(
                "tolerance.position requires exactly one of point or circle (both are connected or both are missing).");

        VisionPoint2D feature;
        double? measuredSize = null;
        if (hasCircle)
        {
            var circle = circleValue.Require<VisionCircle>("circle");
            GdtMath.Finite(circle.X, circle.Y, circle.Radius);
            if (circle.Radius <= 0)
                throw new InvalidOperationException("tolerance.position circle radius must be positive.");
            feature = new VisionPoint2D(circle.X, circle.Y);
            measuredSize = 2 * circle.Radius;
        }
        else
        {
            feature = pointValue.Require<VisionPoint2D>("point");
            GdtMath.Finite(feature.X, feature.Y);
        }

        if (context.TryGetValue("size", out var sizeValue))
        {
            var explicitSize = sizeValue.Require<double>("size");
            GdtMath.Finite(explicitSize);
            if (explicitSize <= 0)
                throw new InvalidOperationException("tolerance.position size input must be positive.");
            measuredSize = explicitSize; // 显式 size 端口优先于圆的直径（后者只是几何推论）
        }

        var datumConnected = context.TryGetValue("datum", out _);
        if (requireDatum && !datumConnected)
            return ValueTask.FromResult(Fail("datum-required",
                "requireDatum=true but no datum Pose2D is wired from tolerance.datum / tolerance.drf."));
        // 未接基准时用单位位姿便于调机，但必须把来源明确报出去，避免被当成“已按基准判定”。
        var datum = datumConnected ? GdtMath.ReadDatum(context, "datum", Type) : new VisionPose2D(0, 0, 0);
        var datumSource = datumConnected ? "connected" : "identity";
        if (context.TryGetValue("datumUnit", out var datumUnitValue))
        {
            var datumUnit = datumUnitValue.Require<string>("datumUnit").Trim();
            if (!string.Equals(datumUnit, unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"tolerance.position unit '{unit}' does not match datum unit '{datumUnit}'. Wire tolerance.datum.unit into datumUnit or align both labels.");
        }
        if (context.TryGetValue("datumValid", out var datumValidValue) && !datumValidValue.Require<bool>("datumValid"))
            return ValueTask.FromResult(Fail("invalid-datum",
                "The upstream datum reports datumValid=false (out of tolerance or unreliable origin)."));
        // 标定证据必须来自真实标定/变换溯源（px→物理的 VisionTransform2D，携带来源/尺度/坐标系），
        // 与 geometry.distance 的 physicalUnitRequiresProvenance 同一口径：仅把 unit 标签 px→mm 不算标定、不得发布。
        var calibrationConnected = context.TryGetValue("calibration", out var calibrationValue);
        var calibrationSource = string.Equals(unit, "px", StringComparison.OrdinalIgnoreCase) ? "pixel-uncalibrated" : "declared-unit";
        if (calibrationConnected)
        {
            var calibration = calibrationValue.Require<VisionTransform2D>("calibration");
            CoordinateValidation.ValidateTransform(calibration, "tolerance.position.calibration");
            if (!string.Equals(calibration.SourceUnit, "px", StringComparison.OrdinalIgnoreCase)
                || string.Equals(calibration.TargetUnit, "px", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "tolerance.position.calibration must map pixel coordinates to a physical unit (sourceUnit=px, targetUnit=physical).");
            if (!string.Equals(calibration.TargetUnit, unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"tolerance.position unit '{unit}' does not match calibration target unit '{calibration.TargetUnit}'. Align the unit label with the calibration provenance.");
            calibrationSource = $"transform:{calibration.SourceFrame}->{calibration.TargetFrame}";
        }
        var datumCalibrated = calibrationConnected;
        if (requireCalibratedUnit && !datumCalibrated)
            return ValueTask.FromResult(Fail("unit-not-calibrated",
                "requireCalibratedUnit=true but no real calibration provenance is wired (calibration px->physical transform); a unit label alone is not calibration."));

        var measured = GdtMath.ToDatum(datum, feature);
        var deviationX = measured.X - basicX;
        var deviationY = measured.Y - basicY;
        var radialDeviation = Math.Sqrt(deviationX * deviationX + deviationY * deviationY);
        var diametralDeviation = 2 * radialDeviation;

        var bonus = 0d;
        if (mmcBonus)
        {
            if (measuredSize is not { } actual)
                throw new InvalidOperationException(
                    "tolerance.position needs a size to apply MMC bonus; connect size or a circle.");
            // 孔在最大实体 = 最小直径，孔径变大才有补偿；轴相反。
            bonus = featureType == "hole"
                ? Math.Max(0, actual - mmcSize)
                : Math.Max(0, mmcSize - actual);
        }

        double positionDeviation;
        double effectiveTolerance;
        double utilization;
        bool within;
        if (zoneType == "diameter")
        {
            effectiveTolerance = diameterTolerance <= 0 ? 0 : diameterTolerance + bonus;
            positionDeviation = diametralDeviation;
            utilization = effectiveTolerance <= 0 ? 0 : positionDeviation / effectiveTolerance;
            // 未接 datum 只有 identity 参考，不能判 pass（验收：identity datum 不能发布）。
            within = gateEnabled && datumConnected && positionDeviation <= effectiveTolerance + 1e-9;
        }
        else
        {
            var effectiveX = toleranceX <= 0 ? 0 : toleranceX + bonus;
            var effectiveY = toleranceY <= 0 ? 0 : toleranceY + bonus;
            positionDeviation = Math.Max(Math.Abs(deviationX), Math.Abs(deviationY));
            var useX = effectiveX > 0;
            var useY = effectiveY > 0;
            utilization = !useX && !useY
                ? 0
                : Math.Max(useX ? Math.Abs(deviationX) / effectiveX : 0, useY ? Math.Abs(deviationY) / effectiveY : 0);
            within = gateEnabled
                     && datumConnected
                     && (!useX || Math.Abs(deviationX) <= effectiveX + 1e-9)
                     && (!useY || Math.Abs(deviationY) <= effectiveY + 1e-9);
            effectiveTolerance = useX && useY ? Math.Min(effectiveX, effectiveY) : Math.Max(effectiveX, effectiveY);
        }

        var releaseAllowed = within && datumConnected && datumCalibrated;
        var evaluationState = !gateEnabled ? "measurement-only"
            : !datumConnected ? "not-evaluated-no-datum"
            : !datumCalibrated ? "not-evaluated-pixel-unit"
            : within ? "pass" : "fail";
        var basicTarget = GdtMath.FromDatum(datum, new VisionPoint2D(basicX, basicY));
        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("unit", unit), ("zoneType", zoneType), ("featureType", featureType),
            ("deviationX", deviationX), ("deviationY", deviationY),
            ("radialDeviation", radialDeviation), ("diametralDeviation", diametralDeviation),
            ("positionDeviation", positionDeviation), ("effectiveTolerance", effectiveTolerance),
            ("bonus", bonus), ("utilization", utilization), ("measuredSize", measuredSize),
            ("withinTolerance", within), ("datumApplied", datumConnected), ("datumSource", datumSource),
            ("calibrationSource", calibrationSource),
            ("datumAngleDeg", datum.ThetaDeg), ("zoneRotationSource", datumConnected ? "datum-axis" : "identity"),
            ("releaseAllowed", releaseAllowed), ("evaluationState", evaluationState),
            ("gateEnabled", gateEnabled), ("activeAxes", activeAxes), ("gateDisabledReason", gateDisabledReason));

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(true),
            ["withinTolerance"] = VisionValue.Boolean(within),
            ["deviationX"] = VisionValue.Double(deviationX),
            ["deviationY"] = VisionValue.Double(deviationY),
            ["radialDeviation"] = VisionValue.Double(radialDeviation),
            ["diametralDeviation"] = VisionValue.Double(diametralDeviation),
            ["positionDeviation"] = VisionValue.Double(positionDeviation),
            ["effectiveTolerance"] = VisionValue.Double(effectiveTolerance),
            ["bonus"] = VisionValue.Double(bonus),
            ["utilization"] = VisionValue.Double(utilization),
            ["gateEnabled"] = VisionValue.Boolean(gateEnabled),
            ["activeAxes"] = VisionValue.String(activeAxes),
            ["datumSource"] = VisionValue.String(datumSource),
            ["datumCalibrated"] = VisionValue.Boolean(datumCalibrated),
            ["calibrationSource"] = VisionValue.String(calibrationSource),
            ["releaseAllowed"] = VisionValue.Boolean(releaseAllowed),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (gateDisabledReason is not null)
            outputs["gateDisabledReason"] = VisionValue.String(gateDisabledReason);

        var overlays = new List<VisionOverlay>
        {
            new("position-basic", VisionOverlayType.Point, X: basicTarget.X, Y: basicTarget.Y, Label: "basic"),
            new("position-measured", VisionOverlayType.Point, X: feature.X, Y: feature.Y, Label: "measured"),
            new("position-deviation", VisionOverlayType.Line,
                X: basicTarget.X, Y: basicTarget.Y, X2: feature.X, Y2: feature.Y,
                Label: $"T={positionDeviation:0.###}")
        };
        if (zoneType == "diameter")
        {
            var zoneRadius = effectiveTolerance / 2;
            if (zoneRadius > 0)
                overlays.Add(new VisionOverlay("position-zone", VisionOverlayType.Circle,
                    X: basicTarget.X, Y: basicTarget.Y, Radius: zoneRadius, Label: $"Ø{effectiveTolerance:0.###}"));
        }
        else if (toleranceX > 0 || toleranceY > 0)
        {
            // 矩形公差带随基准轴旋转，而不是按图像轴对齐绘制。
            overlays.Add(new VisionOverlay("position-zone", VisionOverlayType.Rectangle,
                X: basicTarget.X, Y: basicTarget.Y,
                Width: 2 * toleranceX, Height: 2 * toleranceY, AngleDeg: datum.ThetaDeg,
                Label: $"±{toleranceX:0.###}/±{toleranceY:0.###} @ datum {datum.ThetaDeg:0.##}°"));
        }

        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["unit"] = unit, ["zoneType"] = zoneType, ["featureType"] = featureType,
                ["deviationX"] = deviationX, ["deviationY"] = deviationY,
                ["radialDeviation"] = radialDeviation, ["diametralDeviation"] = diametralDeviation,
                ["positionDeviation"] = positionDeviation, ["effectiveTolerance"] = effectiveTolerance,
                ["bonus"] = bonus, ["utilization"] = utilization, ["measuredSize"] = measuredSize,
                ["withinTolerance"] = within, ["datumApplied"] = datumConnected, ["datumSource"] = datumSource,
                ["calibrationSource"] = calibrationSource,
                ["releaseAllowed"] = releaseAllowed, ["evaluationState"] = evaluationState,
                ["datumCalibrated"] = datumCalibrated, ["gateEnabled"] = gateEnabled, ["activeAxes"] = activeAxes,
                ["gateDisabledReason"] = gateDisabledReason, ["diagnostics"] = diagnostics
            }, overlays));
    }
}

/// <summary>
/// 圆跳动 / 全跳动（tolerance.runout）：在基准坐标系里取径向或轴向的读数极差（FIM）。
/// radial 用于圆柱面（到基准轴的距离），axial 用于端面（沿基准轴方向的坐标）。
/// </summary>
