namespace VisionStudio.Abstractions;

/// <summary>
/// 统一算法判定状态（与 success/found 语义独立）。
/// Pass 合格；Fail 不合格；Uncertain 结果不确定；Invalid 输入或检测条件无效；Error 程序执行错误；Skipped 未执行。
/// </summary>
public enum AlgorithmOutcome
{
    Pass,
    Fail,
    Uncertain,
    Invalid,
    Error,
    Skipped
}

/// <summary>
/// 生产模式对六种算法结果的默认处置。必检项 Skipped 一律禁止放行（BlockRelease），
/// Invalid 报警或复检，Error 走异常处理，避免"没执行/无效"被当成"合格放行"。
/// </summary>
public enum ProductionDisposition
{
    /// <summary>Pass 合格 → 放行。</summary>
    Release,
    /// <summary>Fail 不合格 → 剔除。</summary>
    Reject,
    /// <summary>Uncertain 不确定 → 复检。</summary>
    Reinspect,
    /// <summary>Invalid 检测条件无效 → 报警或复检。</summary>
    AlarmOrReinspect,
    /// <summary>Error 执行异常 → 异常处理。</summary>
    ErrorHandling,
    /// <summary>Skipped 未执行 → 必检项禁止放行。</summary>
    BlockRelease
}

/// <summary>
/// 统一算法返回结果标准：测量/定位/检测/校正类节点应逐步统一为该结构。
/// 关键语义：success（算法是否执行成功）、found（是否找到目标）、verdict（最终判定）三者相互独立，
/// “执行成功”“没有找到目标”“产品检测合格”不可混为一谈。
/// </summary>
public sealed record AlgorithmResult
{
    /// <summary>算法是否执行成功（IO/依赖/内部错误时为 false）。</summary>
    public bool Success { get; init; }

    /// <summary>是否找到目标；与 Success 独立（成功执行但无目标 = Success=true, Found=false）。</summary>
    public bool Found { get; init; }

    /// <summary>最终判定状态；与 Success/Found 独立。</summary>
    public AlgorithmOutcome Verdict { get; init; } = AlgorithmOutcome.Uncertain;

    /// <summary>置信度 0..1（可选）。</summary>
    public double? Confidence { get; init; }

    /// <summary>结果质量 0..1（可选）。</summary>
    public double? Quality { get; init; }

    /// <summary>测量不确定度（可选，单位随节点）。</summary>
    public double? Uncertainty { get; init; }

    /// <summary>稳定的机器可读原因代码。</summary>
    public string ReasonCode { get; init; } = "none";

    /// <summary>面向人的可读原因。</summary>
    public string Reason { get; init; } = "none";

    /// <summary>执行耗时（毫秒，可选）。</summary>
    public double? ElapsedMs { get; init; }

    /// <summary>实际算法后端（例如 managed / opencv / jlvision）。</summary>
    public string Backend { get; init; } = "unknown";

    /// <summary>是否使用了降级/回退算法。</summary>
    public bool FallbackUsed { get; init; }

    /// <summary>算法版本。</summary>
    public string AlgorithmVersion { get; init; } = "unknown";

    /// <summary>置信区间下界（可选）。</summary>
    public double? ConfidenceIntervalLower { get; init; }

    /// <summary>置信区间上界（可选）。</summary>
    public double? ConfidenceIntervalUpper { get; init; }

    /// <summary>置信水平（例如 0.95，可选）。</summary>
    public double? ConfidenceLevel { get; init; }

    /// <summary>是否阻断放行（低置信度/低分匹配/未通过校验时为 true）。</summary>
    public bool ReleaseBlocked { get; init; }

    /// <summary>失败分类码（如 low_contrast / overexposed_glare / pointcloud_missing / registration_failed）。</summary>
    public string? FailureCategory { get; init; }

    /// <summary>关联模型版本（可选）。</summary>
    public string? ModelVersion { get; init; }

    /// <summary>关联模板版本（可选）。</summary>
    public string? TemplateVersion { get; init; }

    /// <summary>关联阈值版本（可选）。</summary>
    public string? ThresholdVersion { get; init; }
}