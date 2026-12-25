using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>
/// 节点调优顾问注册表：按 NodeType（含同族别名）路由到对应的 <see cref="INodeTuningAdvisor"/>。
/// 新算法节点只需实现 <see cref="INodeTuningAdvisor"/> 并加入注册表，即可接入通用诊断端点与前端面板。
/// </summary>
public sealed class NodeTuningAdvisorRegistry
{
    private readonly Dictionary<string, INodeTuningAdvisor> _byNodeType = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<NodeDiagnosisAdvisorDescriptor> _descriptors = [];

    public NodeTuningAdvisorRegistry()
        : this(CreateDefaultAdvisors())
    {
    }

    public NodeTuningAdvisorRegistry(IEnumerable<INodeTuningAdvisor> advisors)
    {
        ArgumentNullException.ThrowIfNull(advisors);
        var registered = new List<INodeTuningAdvisor>();
        foreach (var advisor in advisors)
        {
            if (advisor is null) continue;
            registered.Add(advisor);
            var nodeTypes = advisor is NodeDiagnosisAdvisorBase basis && basis.SupportedNodeTypes.Count > 0
                ? basis.SupportedNodeTypes
                : [advisor.NodeType];
            foreach (var nodeType in nodeTypes)
            {
                if (string.IsNullOrWhiteSpace(nodeType)) continue;
                if (_byNodeType.TryGetValue(nodeType, out var existing) && !ReferenceEquals(existing, advisor))
                    throw new InvalidOperationException($"Node diagnosis advisor for '{nodeType}' is already registered by '{existing.NodeType}'.");
                _byNodeType[nodeType] = advisor;
            }
            if (advisor is NodeDiagnosisAdvisorBase metadata)
            {
                _descriptors.Add(new NodeDiagnosisAdvisorDescriptor(
                    metadata.AdvisorId,
                    metadata.Family,
                    metadata.Title,
                    metadata.NodeType,
                    metadata.SupportedNodeTypes,
                    metadata.MetricHints,
                    metadata.ParameterHints,
                    metadata.Capabilities));
            }
            else
            {
                _descriptors.Add(new NodeDiagnosisAdvisorDescriptor(
                    advisor.NodeType, advisor.NodeType, advisor.NodeType, advisor.NodeType,
                    [advisor.NodeType], [], [], []));
            }
        }
        Advisors = registered;
        Descriptors = _descriptors;
    }

    public IReadOnlyList<INodeTuningAdvisor> Advisors { get; }
    public IReadOnlyList<NodeDiagnosisAdvisorDescriptor> Descriptors { get; }
    public IReadOnlyCollection<string> SupportedNodeTypes => _byNodeType.Keys;

    public static IReadOnlyList<INodeTuningAdvisor> CreateDefaultAdvisors() =>
    [
        new CaliperTuningAdvisor(),
        new LineFitTuningAdvisor(),
        new CircleFitTuningAdvisor(),
        new TemplateMatchTuningAdvisor(),
        new BlobAnalysisTuningAdvisor(),
        new ThresholdTuningAdvisor(),
        new ScratchDetectionTuningAdvisor(),
        new DefectCompareTuningAdvisor(),
        new OcrTuningAdvisor(),
        new OnnxDetectionTuningAdvisor(),
        new CameraAcquisitionTuningAdvisor(),
        new CalibrationTuningAdvisor(),
        new ThreeDMeasurementTuningAdvisor(),
        new MorphologyContourTuningAdvisor(),
        new ImageStitchingTuningAdvisor(),
        new ColorEnhancementTuningAdvisor(),
    ];

    public bool TryGetAdvisor(string nodeType, out INodeTuningAdvisor advisor)
    {
        if (string.IsNullOrWhiteSpace(nodeType))
        {
            advisor = null!;
            return false;
        }
        return _byNodeType.TryGetValue(nodeType.Trim(), out advisor!);
    }

    public INodeTuningAdvisor RequireAdvisor(string nodeType)
        => TryGetAdvisor(nodeType, out var advisor)
            ? advisor
            : throw new NotSupportedException(
                $"No node tuning advisor is registered for node type '{nodeType}'. Supported: {string.Join(", ", SupportedNodeTypes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}.");

    /// <summary>便捷入口：按 context.NodeType 路由并诊断；该类型没有顾问时抛 NotSupportedException。</summary>
    public Task<NodeDiagnosisResult> DiagnoseAsync(NodeDiagnosisContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return RequireAdvisor(context.NodeType).DiagnoseAsync(context, cancellationToken);
    }
}
