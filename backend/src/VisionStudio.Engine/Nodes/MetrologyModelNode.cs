using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 综合计量模型。JLVision 的 <c>measure.metrology</c> 仍负责在图像上提取圆/线等特征；
/// 本节点接收这些特征（或任何已拟合几何），建立基准并给出统一的尺寸、公差和不确定度结果。
/// </summary>
public sealed class MetrologyModelNode : IVisionNodeExecutor
{
    public string Type => "measure.metrologyModel";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = Choice(node, "mode", "evaluate", "evaluate", "check");
        var propagation = Choice(node, "propagation", "gum", "gum", "monteCarlo");
        var coverage = node.GetDouble("coverageFactor", 2);
        var confidence = node.GetDouble("confidenceLevel", 0.95);
        var samples = node.GetInt("monteCarloSamples", 200);
        var maxFitError = node.GetDouble("maxFitError", 0);
        var minSupport = node.GetDouble("minSupportLength", 0);
        if (!double.IsFinite(coverage) || coverage is < 0.1 or > 10)
            throw new InvalidOperationException("measure.metrologyModel coverageFactor must be between 0.1 and 10.");
        if (!double.IsFinite(confidence) || confidence is < 0.5 or > 0.999)
            throw new InvalidOperationException("measure.metrologyModel confidenceLevel must be between 0.5 and 0.999.");
        if (samples is < 20 or > 2000)
            throw new InvalidOperationException("measure.metrologyModel monteCarloSamples must be between 20 and 2000.");
        if (!double.IsFinite(maxFitError) || maxFitError < 0)
            throw new InvalidOperationException("measure.metrologyModel maxFitError must be finite and >= 0.");
        if (!double.IsFinite(minSupport) || minSupport < 0)
            throw new InvalidOperationException("measure.metrologyModel minSupportLength must be finite and >= 0.");

        var report = MetrologyModelEngine.Evaluate(new MetrologyEvaluationRequest
        {
            ModelJson = node.GetString("modelJson", ""),
            FeaturesJson = Optional(context, "features"),
            CacheJson = Optional(context, "cache"),
            HistoryJson = Optional(context, "history"),
            PreviousModelJson = Optional(context, "previousModel"),
            GoldenJson = BlankToNull(node.GetString("goldenJson", "")),
            Mode = mode,
            Propagation = propagation,
            MonteCarloSamples = samples,
            CoverageFactor = coverage,
            ConfidenceLevel = confidence,
            GuardBand = node.GetBool("guardBand", true),
            RequireFullyConstrained = node.GetBool("requireFullyConstrained", true),
            RequireQualityGate = node.GetBool("requireQualityGate", true),
            Require3D = node.GetBool("require3D", false),
            MaxFitError = maxFitError,
            MinSupportLength = minSupport,
            ChangedFeatureIds = node.GetString("changedFeatureIds", "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        });

        var found = mode == "check" ? report.ModelValid : report.Computed || report.Items.Any(item => item.Computed);
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(found),
            ["computed"] = VisionValue.Boolean(report.Computed),
            ["qualityPassed"] = VisionValue.Boolean(report.QualityPassed == true),
            ["overallStatus"] = VisionValue.String(report.OverallStatus),
            ["datumStatus"] = VisionValue.String(report.DatumStatus),
            ["remainingDegreesOfFreedom"] = VisionValue.Integer(report.RemainingDegreesOfFreedom),
            ["coordinateFrame"] = VisionValue.String(report.CoordinateFrameJson),
            ["datumDiagnostics"] = VisionValue.String(report.DatumDiagnosticsJson),
            ["items"] = VisionValue.String(report.ItemsJson),
            ["report"] = VisionValue.String(report.ReportJson),
            ["spc"] = VisionValue.String(report.SpcJson),
            ["diagnostics"] = VisionValue.String(report.DiagnosticsJson),
            ["assumptionsJson"] = VisionValue.String(report.AssumptionsJson),
            ["spatialScope"] = VisionValue.String("planar-projection"),
            ["projectionAssumption"] = VisionValue.String("2d-planar-projection"),
            ["cmmEquivalent"] = VisionValue.Boolean(false),
            ["threeDSupported"] = VisionValue.Boolean(false),
            ["cache"] = VisionValue.String(report.CacheJson),
            ["instanceCount"] = VisionValue.Integer(report.InstanceCount)
        };
        var summary = new Dictionary<string, object?>
        {
            ["found"] = found,
            ["computed"] = report.Computed,
            ["qualityPassed"] = report.QualityPassed,
            ["overallStatus"] = report.OverallStatus,
            ["datumStatus"] = report.DatumStatus,
            ["remainingDegreesOfFreedom"] = report.RemainingDegreesOfFreedom,
            ["spatialScope"] = "planar-projection",
            ["projectionAssumption"] = "2d-planar-projection",
            ["cmmEquivalent"] = false,
            ["threeDSupported"] = false,
            ["instanceCount"] = report.InstanceCount,
            ["errorCodes"] = report.Issues.Where(issue => issue.Severity == "error").Select(issue => issue.Code).Distinct().ToArray()
        };
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, report.Overlays));
    }

    private static string Choice(NodeDefinition node, string name, string fallback, params string[] allowed)
    {
        var value = node.GetString(name, fallback);
        if (!allowed.Contains(value, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"measure.metrologyModel {name} must be one of: {string.Join(", ", allowed)}.");
        return allowed.First(option => option.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    private static string? Optional(NodeExecutionContext context, string port) =>
        context.TryGetValue(port, out var value) ? value.Require<string>(port) : null;

    private static string? BlankToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
