namespace VisionStudio.Engine.Measurements;

public static class MsaUncertaintyAndGuardband
{
    /// <summary>
    /// GUM 测量不确定度预算：汇总 Type A 与 Type B 分量，计算合成标准不确定度 u_c、
    /// Welch-Satterthwaite 有效自由度 ν_eff、包含因子 k 与扩展不确定度 U。
    /// </summary>
    public static UncertaintyBudgetResult UncertaintyBudget(
        IReadOnlyList<UncertaintyBudgetComponentInput> components,
        double? coverageFactor = null)
    {
        ArgumentNullException.ThrowIfNull(components);
        if (components.Count == 0)
            throw new InvalidOperationException("Uncertainty budget requires at least 1 component.");
        if (coverageFactor is { } kOverride && (!double.IsFinite(kOverride) || kOverride <= 0))
            throw new InvalidOperationException("Coverage factor must be positive and finite.");

        var results = new List<UncertaintyBudgetComponentResult>(components.Count);
        double totalVariance = 0;
        double typeAVariance = 0;
        double typeBVariance = 0;
        double wsDenominator = 0;

        foreach (var comp in components)
        {
            if (string.IsNullOrWhiteSpace(comp.Name))
                throw new InvalidOperationException("Every uncertainty component requires a non-empty Name.");
            if (!double.IsFinite(comp.HalfWidthOrStdDev) || comp.HalfWidthOrStdDev < 0)
                throw new InvalidOperationException($"Component '{comp.Name}' HalfWidthOrStdDev must be finite and >= 0.");
            if (!double.IsFinite(comp.SensitivityCoefficient))
                throw new InvalidOperationException($"Component '{comp.Name}' SensitivityCoefficient must be finite.");
            var degreesOfFreedom = comp.DegreesOfFreedom ?? double.PositiveInfinity;
            if (degreesOfFreedom <= 0 || double.IsNaN(degreesOfFreedom))
                throw new InvalidOperationException($"Component '{comp.Name}' DegreesOfFreedom must be > 0 (or +Infinity).");

            var divisor = comp.Divisor > 0 && double.IsFinite(comp.Divisor)
                ? comp.Divisor
                : comp.Distribution switch
                {
                    UncertaintyDistribution.Normal => 1.0,
                    UncertaintyDistribution.Rectangular => Math.Sqrt(3.0),
                    UncertaintyDistribution.Triangular => Math.Sqrt(6.0),
                    UncertaintyDistribution.UShaped => Math.Sqrt(2.0),
                    _ => 1.0
                };

            var ui = Math.Abs(comp.SensitivityCoefficient) * (comp.HalfWidthOrStdDev / divisor);
            var vi = ui * ui;
            totalVariance += vi;

            var isTypeA = string.Equals(comp.Category?.Trim(), "TypeA", StringComparison.OrdinalIgnoreCase)
                || string.Equals(comp.Category?.Trim(), "A", StringComparison.OrdinalIgnoreCase);
            if (isTypeA) typeAVariance += vi;
            else typeBVariance += vi;

            if (double.IsFinite(degreesOfFreedom))
                wsDenominator += (vi * vi) / degreesOfFreedom;

            results.Add(new UncertaintyBudgetComponentResult(
                comp.Name.Trim(),
                isTypeA ? "TypeA" : "TypeB",
                comp.Distribution,
                MsaMath.Round(comp.HalfWidthOrStdDev),
                MsaMath.Round(divisor),
                MsaMath.Round(comp.SensitivityCoefficient),
                MsaMath.Round(ui),
                vi,
                0,
                double.IsFinite(degreesOfFreedom) ? degreesOfFreedom : null));
        }

        var uc = Math.Sqrt(totalVariance);
        var effectiveDf = wsDenominator > 0 && uc > 0
            ? Math.Pow(uc, 4) / wsDenominator
            : double.PositiveInfinity;

        var k = coverageFactor ?? (double.IsFinite(effectiveDf)
            ? MsaMath.TCritical95((int)Math.Clamp(Math.Floor(effectiveDf), 1, int.MaxValue))
            : 2.0);
        var expanded = k * uc;

        var finalized = results.Select(r => r with
        {
            VarianceContribution = MsaMath.Round(r.VarianceContribution),
            ContributionPercent = totalVariance > 0 ? MsaMath.Round(r.VarianceContribution / totalVariance * 100.0) : 0.0
        }).ToArray();

        return new UncertaintyBudgetResult(
            MsaMath.Round(uc),
            double.IsFinite(effectiveDf) ? MsaMath.Round(effectiveDf) : double.PositiveInfinity,
            MsaMath.Round(k),
            MsaMath.Round(expanded),
            totalVariance > 0 ? MsaMath.Round(typeAVariance / totalVariance * 100.0) : 0.0,
            totalVariance > 0 ? MsaMath.Round(typeBVariance / totalVariance * 100.0) : 0.0,
            finalized);
    }

    /// <summary>
    /// 临界尺寸保护带判定（ISO 14253-1 / ASME B89.7.3.1 / ILAC-G8）：
    /// 依据扩展不确定度 U 与保护带倍率收紧合格接收限 [LSL+g, USL-g] 并放宽拒收限 [LSL-g, USL+g]。
    /// </summary>
    public static GuardbandResult EvaluateGuardband(
        double lsl,
        double usl,
        double expandedUncertainty,
        double? measurement = null,
        GuardbandRule rule = GuardbandRule.Iso14253_1,
        double customMultiplier = 1.0)
    {
        if (!double.IsFinite(lsl) || !double.IsFinite(usl) || !(usl > lsl))
            throw new InvalidOperationException("Guardband requires finite LSL < USL.");
        if (!double.IsFinite(expandedUncertainty) || expandedUncertainty < 0)
            throw new InvalidOperationException("Guardband requires finite expandedUncertainty >= 0.");
        if (!double.IsFinite(customMultiplier) || customMultiplier < 0)
            throw new InvalidOperationException("Guardband customMultiplier must be finite and >= 0.");
        if (measurement is { } m && !double.IsFinite(m))
            throw new InvalidOperationException("Guardband measurement must be finite.");

        var multiplier = rule switch
        {
            GuardbandRule.SimpleAcceptance => 0.0,
            GuardbandRule.Iso14253_1 => 1.0,
            GuardbandRule.IlacG8 => 1.0,
            GuardbandRule.AsmeB89_7_3_1 => customMultiplier,
            GuardbandRule.CustomMultiplier => customMultiplier,
            _ => 1.0
        };

        var guardbandWidth = multiplier * expandedUncertainty;
        var acceptanceLower = lsl + guardbandWidth;
        var acceptanceUpper = usl - guardbandWidth;
        var rejectionLower = lsl - guardbandWidth;
        var rejectionUpper = usl + guardbandWidth;
        var tur = expandedUncertainty > 0 ? (usl - lsl) / (2.0 * expandedUncertainty) : double.PositiveInfinity;

        string? verdict = null;
        int conformant = 0, review = 0, nonConformant = 0;
        if (measurement is { } val)
        {
            verdict = ClassifyGuardband(val, acceptanceLower, acceptanceUpper, rejectionLower, rejectionUpper);
            if (verdict == "Conformant") conformant = 1;
            else if (verdict == "NonConformant") nonConformant = 1;
            else review = 1;
        }

        return new GuardbandResult(
            MsaMath.Round(lsl),
            MsaMath.Round(usl),
            MsaMath.Round(expandedUncertainty),
            rule,
            MsaMath.Round(multiplier),
            MsaMath.Round(guardbandWidth),
            MsaMath.Round(acceptanceLower),
            MsaMath.Round(acceptanceUpper),
            MsaMath.Round(rejectionLower),
            MsaMath.Round(rejectionUpper),
            double.IsFinite(tur) ? MsaMath.Round(tur) : double.PositiveInfinity,
            measurement is { } mv ? MsaMath.Round(mv) : null,
            verdict,
            measurement is null ? 0 : 1,
            conformant,
            review,
            nonConformant);
    }

    /// <summary>批量样本的保护带判定统计。</summary>
    public static GuardbandResult EvaluateGuardbandBatch(
        IReadOnlyList<double> measurements,
        double lsl,
        double usl,
        double expandedUncertainty,
        GuardbandRule rule = GuardbandRule.Iso14253_1,
        double customMultiplier = 1.0)
    {
        ArgumentNullException.ThrowIfNull(measurements);
        if (measurements.Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException("Guardband batch requires finite measurements.");

        var baseResult = EvaluateGuardband(lsl, usl, expandedUncertainty, null, rule, customMultiplier);
        int conformant = 0, review = 0, nonConformant = 0;
        foreach (var val in measurements)
        {
            var v = ClassifyGuardband(val, baseResult.AcceptanceLower, baseResult.AcceptanceUpper,
                baseResult.RejectionLower, baseResult.RejectionUpper);
            if (v == "Conformant") conformant++;
            else if (v == "NonConformant") nonConformant++;
            else review++;
        }

        var overallVerdict = measurements.Count == 0
            ? null
            : nonConformant > 0
                ? "NonConformant"
                : review > 0
                    ? "GuardbandReview"
                    : "Conformant";

        return baseResult with
        {
            Verdict = overallVerdict,
            TotalSamples = measurements.Count,
            ConformantCount = conformant,
            ReviewCount = review,
            NonConformantCount = nonConformant
        };
    }

    private static string ClassifyGuardband(
        double value,
        double acceptanceLower,
        double acceptanceUpper,
        double rejectionLower,
        double rejectionUpper)
    {
        if (acceptanceLower <= acceptanceUpper && value >= acceptanceLower && value <= acceptanceUpper)
            return "Conformant";
        if (value < rejectionLower || value > rejectionUpper)
            return "NonConformant";
        return "GuardbandReview";
    }
}
