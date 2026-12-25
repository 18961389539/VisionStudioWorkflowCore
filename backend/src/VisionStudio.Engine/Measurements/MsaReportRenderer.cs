using System.Text;

namespace VisionStudio.Engine.Measurements;

public static class MsaReportRenderer
{
    /// <summary>自动生成测量验证报告（Markdown）。</summary>
    public static string RenderMarkdown(MsaReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(report.Title);
        sb.Append("Generated (UTC): ").AppendLine(report.GeneratedAtUtc.ToString("u"));
        sb.AppendLine();
        if (report.Grr is { } grr)
        {
            sb.AppendLine("## GR&R (ANOVA)");
            sb.AppendFormat("- Appraisers/Parts/Trials: {0}/{1}/{2}\n", grr.Appraisers, grr.Parts, grr.Trials);
            sb.AppendFormat("- Repeatability (EV): {0}  Reproducibility (AV): {1}  GRR: {2}\n", grr.Repeatability, grr.Reproducibility, grr.Grr);
            sb.AppendFormat("- %EV: {0}%  %AV: {1}%  %GRR: {2}%  %PV: {3}%\n", grr.PercentEv, grr.PercentAv, grr.PercentGrr, grr.PercentPv);
            sb.AppendFormat("- Distinct categories (ndc): {0}  Verdict: {1}\n", grr.DistinctCategories, grr.Verdict);
            sb.AppendLine();
        }
        if (report.Bias is { } bias)
        {
            sb.AppendLine("## Bias");
            sb.AppendFormat("- n: {0}  Reference: {1}  Mean: {2}  Bias: {3}  t: {4}\n", bias.Samples, bias.Reference, bias.Mean, bias.Bias, bias.TValue);
            sb.AppendFormat("- 95% CI: [{0}, {1}]  Significant: {2}\n", bias.CiLow, bias.CiHigh, bias.Significant);
            sb.AppendLine();
        }
        if (report.Linearity is { } linearity)
        {
            sb.AppendLine("## Linearity");
            sb.AppendFormat("- Slope: {0}  Intercept: {1}  R²: {2}  Linearity: {3}  {4}\n",
                linearity.Slope, linearity.Intercept, linearity.RSquared, linearity.Linearity, linearity.Verdict);
            sb.AppendLine();
        }
        if (report.Stability is { } stability)
        {
            sb.AppendLine("## Stability");
            sb.AppendFormat("- Subgroups: {0}  Grand mean: {1}  Slope/subgroup: {2}\n", stability.Subgroups, stability.GrandMean, stability.SlopePerSubgroup);
            sb.AppendFormat("- Control band: [{0}, {1}]  Out-of-control: {2}\n", stability.LowerControl, stability.UpperControl, stability.OutOfControlSubgroups);
            sb.AppendLine();
        }
        if (report.Capability is { } capability)
        {
            sb.AppendLine("## Capability");
            sb.AppendFormat("- Status: {0}  (estimated={1}, inSpec={2}, resolutionRisk={3})\n",
                capability.Verdict, capability.Estimated, capability.InSpec, capability.ResolutionRisk);
            if (capability.Estimated)
                sb.AppendFormat("- Cp: {0}  Cpk: {1}  Cpu: {2}  Cpl: {3}\n",
                    capability.Cp, capability.Cpk, capability.Cpu, capability.Cpl);
            else
                sb.AppendLine("- Capability indices not estimable (see note).");
            if (!string.IsNullOrWhiteSpace(capability.Message))
                sb.Append("- ").AppendLine(capability.Message);
            sb.AppendLine();
        }
        if (report.Resolution is { } resolution)
        {
            sb.AppendLine("## Resolution");
            sb.AppendFormat("- Distinct values: {0}  Estimated resolution: {1}  Adequate: {2}  Verdict: {3}\n",
                resolution.DistinctValues, resolution.EstimatedResolution, resolution.Adequate, resolution.Verdict);
            sb.Append("- ").AppendLine(resolution.Message);
            sb.AppendLine();
        }
        if (report.LoadingRepeatability is { } loading)
        {
            sb.AppendLine("## Loading Repeatability (fixture clamp/unclamp)");
            sb.AppendFormat("- Loads x Repeats: {0}x{1}  Within SD: {2}  Between SD: {3}  Total SD: {4}  Verdict: {5}\n",
                loading.Loads, loading.RepeatsPerLoad, loading.WithinLoadStdDev, loading.BetweenLoadStdDev, loading.TotalStdDev, loading.Verdict);
            sb.AppendLine();
        }
        if (report.GaugeCapability is { } gc)
        {
            sb.AppendLine("## Gauge Capability (Cg / Cgk)");
            sb.AppendFormat("- Status: {0}  (estimated={1}, resolutionRisk={2})\n", gc.Verdict, gc.Estimated, gc.ResolutionRisk);
            if (gc.Estimated)
                sb.AppendFormat("- Cg: {0}  Cgk: {1}  Bias: {2}  StdDev: {3}\n", gc.Cg, gc.Cgk, gc.Bias, gc.StdDev);
            if (!string.IsNullOrWhiteSpace(gc.Message))
                sb.Append("- ").AppendLine(gc.Message);
            sb.AppendLine();
        }
        if (report.UncertaintyBudget is { } budget)
        {
            sb.AppendLine("## Uncertainty Budget (GUM)");
            sb.AppendFormat("- Combined u_c: {0}  k: {1}  Expanded U: {2}  v_eff: {3}\n",
                budget.CombinedStandardUncertainty, budget.CoverageFactor, budget.ExpandedUncertainty, budget.EffectiveDegreesOfFreedom);
            sb.AppendFormat("- Type A: {0}%  Type B: {1}%\n", budget.TypeAVariancePercent, budget.TypeBVariancePercent);
            sb.AppendLine();
        }
        if (report.Guardband is { } gb)
        {
            sb.AppendLine("## Guardband Decision");
            sb.AppendFormat("- Rule: {0}  LSL/USL: [{1}, {2}]  Acceptance: [{3}, {4}]  TUR: {5}\n",
                gb.Rule, gb.Lsl, gb.Usl, gb.AcceptanceLower, gb.AcceptanceUpper, gb.Tur);
            if (!string.IsNullOrWhiteSpace(gb.Verdict))
                sb.AppendFormat("- Verdict: {0}  (Conformant={1}, Review={2}, NonConformant={3})\n",
                    gb.Verdict, gb.ConformantCount, gb.ReviewCount, gb.NonConformantCount);
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(report.Notes))
            sb.AppendLine(report.Notes);
        return sb.ToString();
    }
}
