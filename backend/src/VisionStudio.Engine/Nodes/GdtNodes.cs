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

internal static class GdtMath
{
    private const double MaxCoordinate = 100_000_000;

    internal static void Finite(params double[] values)
    {
        if (values.Any(value => !double.IsFinite(value) || Math.Abs(value) > MaxCoordinate))
            throw new InvalidOperationException("GD&T coordinates and lengths must be finite within +/-100000000.");
    }

    /// <summary>归一化到 (-180, 180]，与 geometry.angle / coordinate.* 的口径一致。</summary>
    internal static double NormalizeAngle(double degrees)
    {
        var normalized = degrees % 360.0;
        if (normalized <= -180.0) normalized += 360.0;
        if (normalized > 180.0) normalized -= 360.0;
        return normalized;
    }

    /// <summary>图像坐标 → 基准坐标：绕基准原点逆旋转 theta。</summary>
    internal static VisionPoint2D ToDatum(VisionPose2D datum, VisionPoint2D point)
    {
        var radians = datum.ThetaDeg * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var dx = point.X - datum.X;
        var dy = point.Y - datum.Y;
        return new VisionPoint2D(cos * dx + sin * dy, -sin * dx + cos * dy);
    }

    /// <summary>基准坐标 → 图像坐标，供叠加层还原图纸上的基本尺寸点。</summary>
    internal static VisionPoint2D FromDatum(VisionPose2D datum, VisionPoint2D point)
    {
        var radians = datum.ThetaDeg * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        return new VisionPoint2D(
            datum.X + cos * point.X - sin * point.Y,
            datum.Y + sin * point.X + cos * point.Y);
    }

    internal static VisionPose2D ReadDatum(NodeExecutionContext context, string port, string nodeType)
    {
        var datum = context.Require<VisionPose2D>(port);
        Finite(datum.X, datum.Y, datum.ThetaDeg);
        if (Math.Abs(datum.ThetaDeg) > 3600)
            throw new InvalidOperationException($"{nodeType} datum theta must be within +/-3600 degrees.");
        return datum;
    }

    internal static string RequireUnit(NodeDefinition node, string nodeType)
    {
        var unit = node.GetString("unit", "px").Trim();
        if (unit.Length is < 1 or > 16)
            throw new InvalidOperationException($"{nodeType} unit must be 1..16 characters (label only; no conversion is applied).");
        return CoordinateValidation.RequirePixelOrMechanicalUnit(unit, $"{nodeType} unit");
    }
}

/// <summary>
/// 基准系（tolerance.datum）：基准 A（拟合直线）+ 可选基准 B（点）→ 原点 + X 轴位姿。
/// 原点取"基准 B 在该直线上的投影"，这是 2D 图纸里最常见的 A|B 组合；没有 B 时退化为直线中点。
/// </summary>
public sealed class DatumFrameNode : IVisionNodeExecutor
{
    public string Type => "tolerance.datum";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var unit = GdtMath.RequireUnit(node, Type);
        var datumName = node.GetString("datumName", "A").Trim();
        if (datumName.Length is < 1 or > 16)
            throw new InvalidOperationException("tolerance.datum datumName must be 1..16 characters.");
        var flipAxis = node.GetBool("flipAxis", false);
        var maxFitRms = node.GetDouble("maxFitRms", 0);
        var minSupportLength = node.GetDouble("minSupportLength", 0);
        if (!double.IsFinite(maxFitRms) || maxFitRms < 0 || !double.IsFinite(minSupportLength) || minSupportLength < 0)
            throw new InvalidOperationException("tolerance.datum maxFitRms/minSupportLength must be finite and >= 0 (0 disables each).");
        DatumFitQuality? quality = null;
        if (context.TryGetValue("quality", out var qualityValue))
        {
            var qualityJson = qualityValue.Require<string>("quality");
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(qualityJson);
                if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                    throw new InvalidOperationException("tolerance.datum quality must be a JSON object with fitRms/supportLength/sampleCount.");
                double? parsedFitRms = null; double? supportLength = null; int? sampleCount = null;
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    var key = property.Name;
                    if (key.Equals("fitRms", StringComparison.OrdinalIgnoreCase) || key.Equals("rmsError", StringComparison.OrdinalIgnoreCase))
                        parsedFitRms = property.Value.GetDouble();
                    else if (key.Equals("supportLength", StringComparison.OrdinalIgnoreCase) || key.Equals("length", StringComparison.OrdinalIgnoreCase))
                        supportLength = property.Value.GetDouble();
                    else if (key.Equals("sampleCount", StringComparison.OrdinalIgnoreCase) || key.Equals("inlierCount", StringComparison.OrdinalIgnoreCase))
                        sampleCount = property.Value.GetInt32();
                }
                if (parsedFitRms is < 0 || supportLength is < 0 || sampleCount is < 0)
                    throw new InvalidOperationException("tolerance.datum quality values must be non-negative.");
                quality = new DatumFitQuality(parsedFitRms, supportLength, sampleCount);
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new InvalidOperationException("tolerance.datum quality is not valid JSON: " + ex.Message, ex);
            }
        }

        var line = context.Require<VisionLine2D>("primary");
        GdtMath.Finite(line.Start.X, line.Start.Y, line.End.X, line.End.Y);
        var dx = line.End.X - line.Start.X;
        var dy = line.End.Y - line.Start.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-9)
            throw new InvalidOperationException("tolerance.datum primary datum line must have non-zero length.");

        // 图纸轴（未翻转）与显示轴（可翻转）分开保存：翻转只改变 +X 指向，
        // 不改变基准要素相对图纸轴的侧向符号，否则同一物理偏置会随 flipAxis 变号。
        var ux0 = dx / length;
        var uy0 = dy / length;
        var sign = flipAxis ? -1 : 1;
        var ux = sign * ux0;
        var uy = sign * uy0;

        VisionPoint2D origin;
        double? secondaryOffset = null;
        double? absoluteOffset = null;
        string? secondarySide = null;
        VisionPoint2D? secondaryPoint = null;
        double? projectionT = null;
        var outsideSupport = false;
        var allowOriginExtrapolation = node.GetBool("allowOriginExtrapolation", false);
        if (context.TryGetValue("secondary", out var secondaryValue))
        {
            secondaryPoint = secondaryValue.Require<VisionPoint2D>("secondary");
            GdtMath.Finite(secondaryPoint.Value.X, secondaryPoint.Value.Y);
            var rx = secondaryPoint.Value.X - line.Start.X;
            var ry = secondaryPoint.Value.Y - line.Start.Y;
            var along = rx * ux + ry * uy;
            projectionT = along / length;
            outsideSupport = projectionT < -1e-9 || projectionT > 1 + 1e-9;
            origin = new VisionPoint2D(line.Start.X + along * ux, line.Start.Y + along * uy);
            // 有符号垂距相对“未翻转的图纸轴”定义，正值 = 落在轴 +90° 法向一侧
            // （右向轴时即图像下方，Y 向下）。flipAxis 只翻转 +X 指向，不改变本符号。
            secondaryOffset = ry * ux0 - rx * uy0;
            absoluteOffset = Math.Abs(secondaryOffset.Value);
            secondarySide = secondaryOffset.Value >= 0 ? "positive" : "negative";
        }
        else
        {
            origin = new VisionPoint2D((line.Start.X + line.End.X) / 2, (line.Start.Y + line.End.Y) / 2);
        }

        var angleDeg = GdtMath.NormalizeAngle(Math.Atan2(uy, ux) * 180.0 / Math.PI);
        var pose = new VisionPose2D(origin.X, origin.Y, angleDeg);
        // 基准线很短或拟合很差时，位姿数值仍然“看起来正常”：datumQuality 让这一风险显式可见。
        var datumQuality = quality is null ? "unknown"
            : maxFitRms > 0 && (quality.FitRms is null || quality.FitRms > maxFitRms) ? "insufficient"
            : minSupportLength > 0 && (quality.SupportLength is null || quality.SupportLength < minSupportLength) ? "insufficient"
            : "ok";

        // 原点不确定度：基准线拟合残差，叠加 B 点投影离支撑中点的杠杆放大。
        var originUncertainty = quality?.FitRms is { } fitRms
            ? fitRms * (1 + (projectionT is { } t ? 2 * Math.Abs(t - 0.5) : 0))
            : (double?)null;
        var datumJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            name = datumName,
            unit,
            origin = new { x = origin.X, y = origin.Y },
            axis = new { x = ux, y = uy },
            drawingAxis = new { x = ux0, y = uy0 },
            angleDeg,
            length,
            offsetConvention = "signedDistanceFromDrawingAxis; positive=+90degNormalSide; independentOfFlipAxis",
            projectionT,
            outsideSupport,
            allowOriginExtrapolation,
            originUncertainty,
            originUncertaintyKind = "fitRms*lever(projectionT)",
            datumQuality,
            quality = quality is null
                ? null
                : new { fitRms = quality.FitRms, supportLength = quality.SupportLength, sampleCount = quality.SampleCount, status = datumQuality },
            secondary = secondaryPoint is null
                ? null
                : new
                {
                    x = secondaryPoint.Value.X, y = secondaryPoint.Value.Y, offset = secondaryOffset,
                    absoluteOffset, side = secondarySide
                }
        });

        // 质量未知/不足或仍用像素单位时，位姿只保留作诊断，不能作为下游放行依据。
        var originWithinSupport = !outsideSupport || allowOriginExtrapolation;
        var datumValid = datumQuality == "ok" && originWithinSupport;
        var datumCalibrated = !string.Equals(unit, "px", StringComparison.OrdinalIgnoreCase);
        var releaseAllowed = datumValid && datumCalibrated;
        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("datum", datumName), ("unit", unit), ("originX", origin.X), ("originY", origin.Y),
            ("angleDeg", angleDeg), ("length", length), ("secondaryOffset", secondaryOffset),
            ("projectionT", projectionT), ("outsideSupport", outsideSupport),
            ("originWithinSupport", originWithinSupport), ("allowOriginExtrapolation", allowOriginExtrapolation),
            ("originUncertainty", originUncertainty), ("originUncertaintyKind", "fitRms*lever(projectionT)"),
            ("absoluteOffset", absoluteOffset), ("side", secondarySide), ("flipAxis", flipAxis),
            ("datumQuality", datumQuality), ("datumValid", datumValid), ("datumCalibrated", datumCalibrated),
            ("releaseAllowed", releaseAllowed),
            ("fitRms", quality?.FitRms), ("supportLength", quality?.SupportLength),
            ("qualitySampleCount", quality?.SampleCount), ("maxFitRms", maxFitRms), ("minSupportLength", minSupportLength));

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(true),
            ["pose"] = VisionValue.Pose(pose),
            ["origin"] = VisionValue.Point(origin),
            ["axisAngleDeg"] = VisionValue.Double(angleDeg),
            ["length"] = VisionValue.Double(length),
            ["unit"] = VisionValue.String(unit),
            ["datumQuality"] = VisionValue.String(datumQuality),
            ["datumValid"] = VisionValue.Boolean(datumValid),
            ["releaseAllowed"] = VisionValue.Boolean(releaseAllowed),
            ["datumJson"] = VisionValue.String(datumJson),
            ["projectionT"] = VisionValue.Double(projectionT ?? 0),
            ["outsideSupport"] = VisionValue.Boolean(outsideSupport),
            ["originWithinSupport"] = VisionValue.Boolean(originWithinSupport),
            ["originUncertainty"] = VisionValue.Double(originUncertainty ?? 0),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (quality?.FitRms is { } qualityFitRms) outputs["fitRms"] = VisionValue.Double(qualityFitRms);
        if (quality?.SupportLength is { } qualitySupportLength) outputs["supportLength"] = VisionValue.Double(qualitySupportLength);
        if (quality?.SampleCount is { } qualityCount) outputs["qualitySampleCount"] = VisionValue.Integer(qualityCount);
        if (secondaryOffset is { } offset)
        {
            outputs["secondaryOffset"] = VisionValue.Double(offset);
            outputs["absoluteOffset"] = VisionValue.Double(absoluteOffset!.Value);
            outputs["side"] = VisionValue.String(secondarySide!);
        }

        var overlays = new List<VisionOverlay>
        {
            new($"datum-{datumName}", VisionOverlayType.Line, X: line.Start.X, Y: line.Start.Y,
                X2: line.End.X, Y2: line.End.Y, Label: $"datum {datumName}"),
            new("datum-origin", VisionOverlayType.Point, X: origin.X, Y: origin.Y, Label: "origin")
        };
        if (secondaryPoint is { } point)
            overlays.Add(new VisionOverlay("datum-secondary", VisionOverlayType.Point,
                X: point.X, Y: point.Y, Label: "datum B"));

        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["datum"] = datumName, ["unit"] = unit, ["originX"] = origin.X, ["originY"] = origin.Y,
                ["angleDeg"] = angleDeg, ["length"] = length, ["secondaryOffset"] = secondaryOffset,
                ["absoluteOffset"] = absoluteOffset, ["side"] = secondarySide,
                ["flipAxis"] = flipAxis, ["datumQuality"] = datumQuality,
                ["datumValid"] = datumValid, ["datumCalibrated"] = datumCalibrated, ["releaseAllowed"] = releaseAllowed,
                ["fitRms"] = quality?.FitRms, ["supportLength"] = quality?.SupportLength,
                ["qualitySampleCount"] = quality?.SampleCount, ["diagnostics"] = diagnostics
            }, overlays));
    }

    /// <summary>上游基准线拟合的可选质量证据：缺省表示未提供，不等于质量合格。</summary>
    private sealed record DatumFitQuality(double? FitRms, double? SupportLength, int? SampleCount);
}

/// <summary>
/// 位置度（tolerance.position）：被测要素中心相对基准系里的基本尺寸，输出图纸标注的 Ø 偏差。
/// 支持 Ø 圆形公差带与 ±X/±Y 矩形公差带，以及 MMC 最大实体补偿（孔/轴两种方向）。
/// </summary>
