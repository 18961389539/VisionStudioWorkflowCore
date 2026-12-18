using System.Text.Json;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class SpurGearNode : IVisionNodeExecutor
{
    public string Type => "measure.gear";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        // module 为法向模数 m_n；直齿轮 β=0 时与端面模数相同。斜齿轮按 ISO 21771 在端面求解。
        var module = node.GetDouble("module", 1);
        if (!double.IsFinite(module) || module <= 0) throw new InvalidOperationException("measure.gear module must be finite and > 0.");
        var teeth = node.GetInt("teeth", 20);
        if (teeth is < 3 or > 2000) throw new InvalidOperationException("measure.gear teeth must be within 3..2000.");
        var alpha = node.GetDouble("pressureAngleDeg", 20) * Math.PI / 180;
        if (!double.IsFinite(alpha) || alpha <= 0 || alpha >= Math.PI / 2) throw new InvalidOperationException("measure.gear pressureAngleDeg must be within (0, 90).");
        var shift = node.GetDouble("profileShift", 0);
        if (!double.IsFinite(shift) || shift is < -2 or > 2) throw new InvalidOperationException("measure.gear profileShift must be within -2..2.");
        var pinParam = node.GetDouble("pinDiameter", 0);
        if (!double.IsFinite(pinParam) || pinParam < 0) throw new InvalidOperationException("measure.gear pinDiameter must be finite and >= 0 (0 derives 1.728*m).");
        var helixAngleDeg = node.GetDouble("helixAngleDeg", 0);
        if (!double.IsFinite(helixAngleDeg) || helixAngleDeg is < 0 or > 45)
            throw new InvalidOperationException("measure.gear helixAngleDeg must be within 0..45.");
        var helixHand = (node.GetString("helixHand", "right") ?? "right").Trim().ToLowerInvariant();
        if (helixHand is not ("right" or "left"))
            throw new InvalidOperationException("measure.gear helixHand must be right or left.");
        // module 与 pinDiameter 使用同一个 unit 契约，避免 mm 与 µm 混用造成 1000 倍量纲错误。
        var unit = (node.GetString("unit", "mm") ?? "mm").Trim();
        if (unit.Length is < 1 or > 16) throw new InvalidOperationException("measure.gear unit must be 1..16 characters.");
        var dimensionalUseAllowed = !string.Equals(unit, "px", StringComparison.OrdinalIgnoreCase);

        var beta = helixAngleDeg * Math.PI / 180;
        var cosBeta = Math.Cos(beta);
        var transverseModule = module / cosBeta;
        var alphaN = alpha;
        var alphaT = Math.Atan(Math.Tan(alphaN) / cosBeta);
        var cosAlphaT = Math.Cos(alphaT);
        var invAlphaT = Math.Tan(alphaT) - alphaT;
        var isHelical = helixAngleDeg > 1e-12;

        var d = transverseModule * teeth;
        var db = d * cosAlphaT;
        var da = d + 2 * module * (1 + shift);
        var df = d - 2 * module * (1.25 - shift);
        var circularPitch = Math.PI * transverseModule;
        var normalPitch = Math.PI * module;
        var k = (int)Math.Round(teeth * alphaT / Math.PI + .5);
        // 公法线长度在法向测量：W_k = m_n cos α_n [π(k-0.5) + z inv α_t] + 2 x m_n sin α_n。
        var span = module * Math.Cos(alphaN) * (Math.PI * (k - .5) + teeth * invAlphaT) + 2 * shift * module * Math.Sin(alphaN);
        // 端面基圆齿厚：s_bt = d_b [π/(2z) + inv α_t + 2 x tan α_n / z]。
        var baseTooth = db * (Math.PI / (2 * teeth) + invAlphaT + 2 * shift * Math.Tan(alphaN) / teeth);
        var pin = pinParam > 0 ? pinParam : 1.728 * module;
        // 跨棒/跨球距（ISO 21771）：inv α_Mt = inv α_t + D_M/d_b + 2 x tan α_n / z - π/(2z)。
        var invPin = invAlphaT + pin / db - Math.PI / (2 * teeth) + 2 * shift * Math.Tan(alphaN) / teeth;
        // 各参数单独合法不代表组合可加工：顶/根圆关系、跨齿数、反渐开线定义域都要先验证。
        if (df <= 0 || da <= d || df >= d || k < 1 || k > teeth ||
            !double.IsFinite(invPin) || invPin <= 0 || !double.IsFinite(span) || span <= 0 || !double.IsFinite(baseTooth))
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "invalid-gear-combination", new()
            {
                ["reason"] = VisionValue.String("invalid-gear-combination"),
                ["module"] = VisionValue.Double(module), ["teeth"] = VisionValue.Integer(teeth),
                ["profileShift"] = VisionValue.Double(shift), ["pressureAngleDeg"] = VisionValue.Double(alpha * 180 / Math.PI),
                ["helixAngleDeg"] = VisionValue.Double(helixAngleDeg), ["helixHand"] = VisionValue.String(isHelical ? helixHand : "none"),
                ["pitchDiameter"] = VisionValue.Double(d), ["outsideDiameter"] = VisionValue.Double(da),
                ["rootDiameter"] = VisionValue.Double(df), ["spanTeeth"] = VisionValue.Integer(k),
                ["pinDiameter"] = VisionValue.Double(pin), ["invPin"] = VisionValue.Double(invPin),
                ["unit"] = VisionValue.String(unit)
            }, nodeType: Type));
        var inverse = SolveInvolute(invPin);
        var alphaPin = inverse.Alpha;
        // 渐开线反解的定义域：v>0 且解角必须严格小于 90°；Newton 未收敛时不能把近似角当结果。
        var pinAngleWithinDomain = inverse.Converged && alphaPin > 0 && alphaPin < Math.PI / 2 - 1e-3;
        if (!pinAngleWithinDomain || !double.IsFinite(alphaPin))
        {
            var extra = new Dictionary<string, VisionValue>
            {
                ["reason"] = VisionValue.String("pin-angle-out-of-domain"),
                ["invPin"] = VisionValue.Double(invPin),
                ["converged"] = VisionValue.Boolean(inverse.Converged),
                ["iterations"] = VisionValue.Integer(inverse.Iterations),
                ["residual"] = VisionValue.Double(inverse.Residual),
                ["domainLimitDeg"] = VisionValue.Double(90)
            };
            if (double.IsFinite(alphaPin))
                extra["alphaPinDeg"] = VisionValue.Double(alphaPin * 180 / Math.PI);
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "pin-angle-out-of-domain", extra, nodeType: Type));
        }
        var overPins = d * cosAlphaT / Math.Cos(alphaPin) + pin;
        if (teeth % 2 == 1) overPins = d * cosAlphaT / Math.Cos(alphaPin) * Math.Cos(Math.PI / (2 * teeth)) + pin;
        if (!double.IsFinite(overPins))
        {
            var extra = new Dictionary<string, VisionValue>
            {
                ["reason"] = VisionValue.String("non-finite-gear-result"),
                ["alphaPinDeg"] = VisionValue.Double(alphaPin * 180 / Math.PI)
            };
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "non-finite-gear-result", extra, nodeType: Type));
        }
        var alphaPinDeg = alphaPin * 180 / Math.PI;
        var pinAngleAbovePressureAngle = alphaPin > alphaT;
        var formulaStandard = isHelical
            ? "ISO 21771 involute helical (normal module)"
            : "ISO 21771 simplified involute (2D spur)";
        var spanTeethSelection = isHelical
            ? "k=round(z*alphaT/pi+0.5)"
            : "k=round(z*alpha/pi+0.5)";
        var gearType = isHelical ? "helical" : "spur";

        // 齿轮公式审计：标准/版本、变位修正、跨齿数选择规则、螺旋角与端/法向换算全部随结果落盘。
        var formulaAuditJson = JsonSerializer.Serialize(new
        {
            standard = formulaStandard,
            formulaVersion = "gear-math-v1",
            gearType,
            helixAngleDeg,
            helixHand = isHelical ? helixHand : "none",
            helixAssumedZero = !isHelical,
            normalModule = module,
            transverseModule,
            profileShift = shift,
            profileShiftApplied = Math.Abs(shift) > 1e-12,
            spanTeeth = k,
            spanTeethSelection,
            module,
            teeth,
            pressureAngleDeg = alphaN * 180 / Math.PI,
            normalPressureAngleDeg = alphaN * 180 / Math.PI,
            transversePressureAngleDeg = alphaT * 180 / Math.PI,
            involuteFunction = invAlphaT,
            normalInvoluteFunction = Math.Tan(alphaN) - alphaN,
            pinDiameter = pin,
            pinDiameterSource = pinParam > 0 ? "parameter" : "auto-1.728m",
            pinFormula = "invAlphaMt=invAlphaT+Dm/db+2*x*tan(alphaN)/z-pi/(2*z)",
            inverseInvolute = new
            {
                alphaPinDeg,
                converged = inverse.Converged,
                iterations = inverse.Iterations,
                residual = inverse.Residual,
                derivative = inverse.Derivative,
                withinDomain = pinAngleWithinDomain,
                pinAngleAbovePressureAngle
            },
            terms = new
            {
                pitchDiameter = d, baseDiameter = db, outsideDiameter = da, rootDiameter = df,
                circularPitch, normalCircularPitch = normalPitch, transverseCircularPitch = circularPitch,
                involuteAlphaT = invAlphaT, spanLength = span, baseToothThickness = baseTooth,
                invPin, calculatedMeasurementOverPins = overPins
            }
        });
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("module", module), ("teeth", teeth),
            ("pressureAngleDeg", alphaN * 180 / Math.PI), ("profileShift", shift), ("spanTeeth", k),
            ("gearType", gearType), ("helixAngleDeg", helixAngleDeg), ("helixHand", isHelical ? helixHand : "none"),
            ("normalModule", module), ("transverseModule", transverseModule),
            ("transversePressureAngleDeg", alphaT * 180 / Math.PI),
            ("pitchDiameter", d), ("baseDiameter", db), ("outsideDiameter", da), ("rootDiameter", df),
            ("circularPitch", circularPitch), ("normalCircularPitch", normalPitch),
            ("pinDiameter", pin), ("pinDiameterSource", pinParam > 0 ? "parameter" : "auto"),
            ("formulaStandard", formulaStandard), ("formulaVersion", "gear-math-v1"),
            ("spanTeethSelection", spanTeethSelection), ("helixAssumedZero", !isHelical),
            ("involuteFunction", invAlphaT), ("alphaPinDeg", alphaPinDeg),
            ("inverseInvoluteConverged", inverse.Converged), ("inverseInvoluteIterations", inverse.Iterations),
            ("inverseInvoluteResidual", inverse.Residual), ("inverseInvoluteDerivative", inverse.Derivative),
            ("pinAngleWithinDomain", pinAngleWithinDomain), ("pinAngleAbovePressureAngle", pinAngleAbovePressureAngle),
            ("unit", unit), ("dimensionalUseAllowed", dimensionalUseAllowed));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["pitchDiameter"] = VisionValue.Double(d),
                ["baseDiameter"] = VisionValue.Double(db), ["outsideDiameter"] = VisionValue.Double(da),
                ["rootDiameter"] = VisionValue.Double(df), ["circularPitch"] = VisionValue.Double(circularPitch),
                ["normalCircularPitch"] = VisionValue.Double(normalPitch),
                ["transverseModule"] = VisionValue.Double(transverseModule),
                ["transversePressureAngleDeg"] = VisionValue.Double(alphaT * 180 / Math.PI),
                ["gearType"] = VisionValue.String(gearType),
                ["spanTeeth"] = VisionValue.Integer(k), ["spanLength"] = VisionValue.Double(span),
                ["pinDiameter"] = VisionValue.Double(pin), ["calculatedMeasurementOverPins"] = VisionValue.Double(overPins),
                ["overPinsIsMeasured"] = VisionValue.Boolean(false),
                ["baseToothThickness"] = VisionValue.Double(baseTooth),
                ["autoPinDiameter"] = VisionValue.Double(1.728 * module),
                ["pinDiameterSource"] = VisionValue.String(pinParam > 0 ? "parameter" : "auto"),
                ["formulaStandard"] = VisionValue.String(formulaStandard),
                ["formulaVersion"] = VisionValue.String("gear-math-v1"),
                ["spanTeethSelection"] = VisionValue.String(spanTeethSelection),
                ["profileShiftApplied"] = VisionValue.Boolean(Math.Abs(shift) > 1e-12),
                ["helixAngleDeg"] = VisionValue.Double(helixAngleDeg),
                ["helixHand"] = VisionValue.String(isHelical ? helixHand : "none"),
                ["helixAssumedZero"] = VisionValue.Boolean(!isHelical),
                ["involuteFunction"] = VisionValue.Double(invAlphaT), ["alphaPinDeg"] = VisionValue.Double(alphaPinDeg),
                ["inverseInvoluteConverged"] = VisionValue.Boolean(inverse.Converged),
                ["inverseInvoluteIterations"] = VisionValue.Integer(inverse.Iterations),
                ["inverseInvoluteResidual"] = VisionValue.Double(inverse.Residual),
                ["pinAngleWithinDomain"] = VisionValue.Boolean(pinAngleWithinDomain),
                ["pinAngleAbovePressureAngle"] = VisionValue.Boolean(pinAngleAbovePressureAngle),
                ["formulaAuditJson"] = VisionValue.String(formulaAuditJson),
                ["unit"] = VisionValue.String(unit), ["dimensionalUseAllowed"] = VisionValue.Boolean(dimensionalUseAllowed),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["pitchDiameter"] = d, ["baseDiameter"] = db, ["outsideDiameter"] = da,
                ["rootDiameter"] = df, ["circularPitch"] = circularPitch, ["normalCircularPitch"] = normalPitch,
                ["transverseModule"] = transverseModule,
                ["transversePressureAngleDeg"] = alphaT * 180 / Math.PI,
                ["gearType"] = gearType, ["spanTeeth"] = k, ["spanLength"] = span,
                ["pinDiameter"] = pin, ["calculatedMeasurementOverPins"] = overPins, ["overPinsIsMeasured"] = false,
                ["baseToothThickness"] = baseTooth,
                ["autoPinDiameter"] = 1.728 * module, ["pinDiameterSource"] = pinParam > 0 ? "parameter" : "auto",
                ["formulaStandard"] = formulaStandard, ["formulaVersion"] = "gear-math-v1",
                ["spanTeethSelection"] = spanTeethSelection, ["profileShiftApplied"] = Math.Abs(shift) > 1e-12,
                ["helixAngleDeg"] = helixAngleDeg, ["helixHand"] = isHelical ? helixHand : "none",
                ["helixAssumedZero"] = !isHelical, ["formulaAuditJson"] = formulaAuditJson,
                ["involuteFunction"] = invAlphaT, ["alphaPinDeg"] = alphaPinDeg,
                ["inverseInvoluteConverged"] = inverse.Converged, ["inverseInvoluteIterations"] = inverse.Iterations,
                ["inverseInvoluteResidual"] = inverse.Residual,
                ["pinAngleWithinDomain"] = pinAngleWithinDomain, ["pinAngleAbovePressureAngle"] = pinAngleAbovePressureAngle,
                ["unit"] = unit, ["dimensionalUseAllowed"] = dimensionalUseAllowed,
                ["module"] = module, ["teeth"] = teeth, ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));
    }

    /// <summary>渐开线函数求逆：solve tan(a)-a = v（Newton，返回收敛状态/残差/定义域证据）。</summary>
    private static (double Alpha, bool Converged, int Iterations, double Residual, double Derivative) SolveInvolute(double v)
    {
        if (v <= 0) return (0, true, 0, 0, 0);
        var a = Math.Cbrt(3 * v);
        for (var i = 1; i <= 40; i++)
        {
            var tangent = Math.Tan(a);
            var derivative = tangent * tangent;
            var residual = tangent - a - v;
            if (!double.IsFinite(derivative) || !double.IsFinite(residual) || derivative < 1e-12)
                return (a, false, i - 1, residual, derivative);
            var next = a - residual / derivative;
            if (!double.IsFinite(next) || next <= 0 || next >= Math.PI / 2)
                return (a, false, i, residual, derivative);
            var nextTangent = Math.Tan(next);
            var nextResidual = nextTangent - next - v;
            var step = Math.Abs(next - a);
            a = next;
            if (Math.Abs(nextResidual) < 1e-12 || step < 1e-13)
                return (a, true, i, nextResidual, nextTangent * nextTangent);
        }
        var finalResidual = Math.Tan(a) - a - v;
        return (a, Math.Abs(finalResidual) < 1e-9, 40, finalResidual, Math.Tan(a) * Math.Tan(a));
    }
}
