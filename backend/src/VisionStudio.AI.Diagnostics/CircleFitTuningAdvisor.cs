using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>
/// 圆拟合诊断（通用接口适配器）：把 <see cref="NodeDiagnosisContext"/> 映射到既有
/// <see cref="CircleTuningAdvisor"/> 规则，保持圆拟合诊断（圆弧覆盖率、边缘质量、残差）行为一致。
/// </summary>
public sealed class CircleFitTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "measure.caliperCircle";
    public override string AdvisorId => "circle-fit";
    public override string Title => "圆拟合诊断";
    public override IReadOnlyList<string> SupportedNodeTypes =>
        ["measure.caliperCircle", "measure.fitCircle", "measure.fitCircleFixedRadius", "measure.arcFit"];
    public override IReadOnlyList<string> MetricHints =>
        ["fitError", "validCaliperCount", "caliperCount", "meanEdgeContrast", "coverageDeg", "overexposedRatio"];
    public override IReadOnlyList<string> ParameterHints =>
        ["minContrast", "radialBand", "sigma", "caliperCount", "maxFitOutliers", "fitOutlierThreshold", "radius", "minAngleCoverageDeg"];
    public override IReadOnlyList<string> Capabilities => ["arc-coverage", "edge-quality", "fit-residual", "overexposure"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var samples = context.Samples?.Select(sample => new AiSampleSummary(
            sample.SampleId,
            sample.Outcome,
            FitError: sample.Metrics is not null && sample.Metrics.TryGetValue("fitError", out var fit) ? fit : null,
            ValidPointCount: sample.Metrics is not null && sample.Metrics.TryGetValue("validPointCount", out var points) ? (int)points : null,
            MeanContrast: sample.Metrics is not null && sample.Metrics.TryGetValue("meanContrast", out var contrast) ? contrast : null,
            Radius: sample.Metrics is not null && sample.Metrics.TryGetValue("radius", out var radius) ? radius : null,
            Note: sample.Note)).ToArray();
        var nodeType = string.IsNullOrWhiteSpace(context.NodeType) ? NodeType : context.NodeType;
        var validCalipers = Metric(context, "validCaliperCount")
            ?? Metric(context, "inlierCount")
            ?? Metric(context, "sampleCount")
            ?? Metric(context, "pointCount");
        var maxGapDeg = Metric(context, "maxGapDeg")
            ?? (string.Equals(nodeType, "measure.caliperCircle", StringComparison.OrdinalIgnoreCase)
                ? null
                : Metric(context, "maxAngularGapDeg"));
        var found = Metric(context, "found") is { } foundMetric
            ? foundMetric > 0.5
            : (Text(context, "found") is { } foundText && bool.TryParse(foundText, out var parsedFound)
                ? parsedFound
                : true);
        var input = new CircleDiagnosticInput(
            NodeId: context.NodeId,
            NodeType: nodeType,
            NominalRadius: Number(context, "radius", Metric(context, "nominalRadius", 100)),
            FittedRadius: Metric(context, "fittedRadius") ?? Metric(context, "radius"),
            FitError: Metric(context, "fitError") ?? Metric(context, "fitResidual") ?? Metric(context, "rmsError"),
            RobustRms: Metric(context, "robustRms"),
            MaxResidual: Metric(context, "maxResidual") ?? Metric(context, "maxError"),
            CaliperCount: (int)Math.Round(Number(context, "caliperCount", Metric(context, "caliperCount", 72))),
            ValidCaliperCount: validCalipers is { } v ? (int)Math.Round(v) : null,
            CandidateCount: (int)Math.Round(Metric(context, "candidateCount") ?? 0),
            IgnoredCount: (int)Math.Round(Metric(context, "ignoredCount") ?? Metric(context, "outlierCount") ?? 0),
            MinContrast: Number(context, "minContrast", Metric(context, "minContrast", 8)),
            MeanEdgeContrast: Metric(context, "meanEdgeContrast"),
            RadialBand: Number(context, "radialBand", Metric(context, "radialBand", 8)),
            Sigma: Number(context, "sigma", Metric(context, "sigma", 1)),
            MaxFitOutliers: (int)Math.Round(Number(context, "maxFitOutliers", 2)),
            FitOutlierThreshold: Number(context, "fitOutlierThreshold", Metric(context, "outlierThreshold", 2)),
            CoverageDeg: Metric(context, "coverageDeg") ?? Metric(context, "angleCoverageDeg"),
            MaxAngularGapDeg: maxGapDeg,
            MinCoverageDegLimit: Number(context, "minCoverageDeg", Metric(context, "minCoverageDeg", 0)),
            MaxAngularGapLimitDeg: Number(context, "maxAngularGapDeg", Metric(context, "maxAngularGapDeg", 0)),
            OverexposedRatio: Metric(context, "overexposedRatio"),
            MeanGradient: Metric(context, "meanGradient"),
            MaxFitErrorLimit: Number(context, "maxFitError", Metric(context, "maxFitError", 0)),
            FitRadiusTolerance: Number(context, "fitRadiusTolerance", Metric(context, "fitRadiusTolerance", 0)),
            AcceptanceMetric: Text(context, "acceptanceMetric") ?? "all",
            Found: found,
            FailureReason: Text(context, "failureReason"),
            SuccessfulSamples: samples is { Length: > 0 } ? samples : null,
            RecentFailures: context.Samples is { Count: > 0 }
                && context.Samples.Any(sample => string.Equals(sample.Outcome, "NG", StringComparison.OrdinalIgnoreCase))
                && samples is { Length: > 0 }
                ? samples.Where(sample => string.Equals(sample.Outcome, "NG", StringComparison.OrdinalIgnoreCase)).ToArray()
                : null);

        var analysis = CircleTuningAdvisor.Advise(input);
        var draft = NewDraft();
        foreach (var finding in analysis.Findings)
            draft.Finding(finding.ReasonCode, finding.Severity, finding.Message);
        foreach (var recommendation in analysis.Recommendations)
            draft.Recommend(recommendation.Parameter, recommendation.CurrentValue, recommendation.RecommendedValue,
                recommendation.Reason, recommendation.Confidence, recommendation.Risk);
        foreach (var evidence in analysis.Evidence) draft.Observe(evidence);
        return new NodeDiagnosisResult(
            context.NodeId,
            input.NodeType,
            AdvisorId,
            Family,
            analysis.Severity,
            analysis.Summary,
            analysis.Findings.Select(finding => new NodeDiagnosisFinding(finding.ReasonCode, finding.Severity, finding.Message)).ToArray(),
            analysis.Recommendations.Select(recommendation => new NodeDiagnosisRecommendation(
                recommendation.Parameter, recommendation.CurrentValue, recommendation.RecommendedValue,
                recommendation.Reason, recommendation.Confidence, recommendation.Risk)).ToArray(),
            analysis.Evidence);
    }
}
