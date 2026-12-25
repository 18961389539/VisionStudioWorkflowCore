using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Shared calibration and physical-unit conversion helper for caliper &amp; edge measurement nodes.
/// Supports an optional <c>calibration</c> (<see cref="VisionTransform2D"/>) input port as well as
/// <c>mmPerPixel</c> / <c>calibrationId</c> parameter fallback. When uncalibrated, keeps <c>px</c>.
/// </summary>
internal sealed record CaliperCalibrationContext(
    VisionTransform2D? Transform,
    double ScaleToUnit,
    string Unit,
    bool IsCalibrated,
    string? CalibrationId,
    string? CalibrationVersion,
    string CalibrationSource)
{
    public static CaliperCalibrationContext Resolve(NodeExecutionContext context, NodeDefinition node, string nodeType)
    {
        var paramCalId = NonEmpty(node.GetString("calibrationId", "")) ?? NonEmpty(node.GetString("calibrationAsset", ""));
        var paramCalVersion = NonEmpty(node.GetString("calibrationVersion", ""));

        if (context.TryGetValue("calibration", out var calValue))
        {
            var transform = calValue.Require<VisionTransform2D>("calibration");
            var isFinite =
                double.IsFinite(transform.H00) && double.IsFinite(transform.H01) && double.IsFinite(transform.H02) &&
                double.IsFinite(transform.H10) && double.IsFinite(transform.H11) && double.IsFinite(transform.H12) &&
                double.IsFinite(transform.H20) && double.IsFinite(transform.H21) && double.IsFinite(transform.H22);
            if (!isFinite)
                throw new InvalidOperationException($"{nodeType} calibration transform contains non-finite entries.");
            var det = transform.H00 * transform.H11 - transform.H01 * transform.H10;
            if (Math.Abs(det) <= 1e-12)
                throw new InvalidOperationException($"{nodeType} calibration transform is singular (determinant ~ 0).");
            var targetUnit = string.IsNullOrWhiteSpace(transform.TargetUnit) ? "mm" : transform.TargetUnit.Trim();
            var scale = 0.5 * (MeasurementMath.Hypot(transform.H00, transform.H10) + MeasurementMath.Hypot(transform.H01, transform.H11));
            if (!double.IsFinite(scale) || scale <= 0)
                throw new InvalidOperationException($"{nodeType} calibration transform has non-positive scale.");

            return new CaliperCalibrationContext(
                transform,
                scale,
                targetUnit,
                true,
                paramCalId,
                paramCalVersion,
                $"transform:{transform.SourceFrame}->{transform.TargetFrame}");
        }

        var mmPerPixel = node.GetDouble("mmPerPixel", 0);
        if (!double.IsFinite(mmPerPixel) || mmPerPixel < 0)
            throw new InvalidOperationException($"{nodeType} mmPerPixel must be finite and non-negative (0 disables).");
        if (mmPerPixel > 0)
        {
            var unit = NonEmpty(node.GetString("physicalUnit", "")) ?? "mm";
            return new CaliperCalibrationContext(
                null,
                mmPerPixel,
                unit,
                true,
                paramCalId,
                paramCalVersion,
                "parameter:mmPerPixel");
        }

        return new CaliperCalibrationContext(
            null,
            1.0,
            "px",
            false,
            paramCalId,
            paramCalVersion,
            "pixel-uncalibrated");
    }

    public double ConvertLength(double pxValue) => pxValue * ScaleToUnit;

    public double MeasureDistance(VisionPoint2D aPx, VisionPoint2D bPx)
    {
        if (Transform is not null)
        {
            var a = Transform.Apply(aPx);
            var b = Transform.Apply(bPx);
            return MeasurementMath.Hypot(b.X - a.X, b.Y - a.Y);
        }
        return MeasurementMath.Hypot(bPx.X - aPx.X, bPx.Y - aPx.Y) * ScaleToUnit;
    }

    public VisionPoint2D ConvertPoint(VisionPoint2D pxPoint)
        => Transform is not null
            ? Transform.Apply(pxPoint)
            : new VisionPoint2D(pxPoint.X * ScaleToUnit, pxPoint.Y * ScaleToUnit);

    public void WriteTo(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary)
    {
        outputs["unit"] = VisionValue.String(Unit);
        outputs["isCalibrated"] = VisionValue.Boolean(IsCalibrated);
        outputs["calibrationSource"] = VisionValue.String(CalibrationSource);
        outputs["scaleToUnit"] = VisionValue.Double(ScaleToUnit);
        summary["unit"] = Unit;
        summary["isCalibrated"] = IsCalibrated;
        summary["calibrationSource"] = CalibrationSource;
        summary["scaleToUnit"] = ScaleToUnit;
        if (!string.IsNullOrWhiteSpace(CalibrationId))
        {
            outputs["calibrationId"] = VisionValue.String(CalibrationId);
            summary["calibrationId"] = CalibrationId;
        }
        if (!string.IsNullOrWhiteSpace(CalibrationVersion))
        {
            outputs["calibrationVersion"] = VisionValue.String(CalibrationVersion);
            summary["calibrationVersion"] = CalibrationVersion;
        }
    }

    private static string? NonEmpty(string? s)
        => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
