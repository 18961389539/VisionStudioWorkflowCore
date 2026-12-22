namespace VisionStudio.Api.Diagnostics;

/// <summary>
/// 一键现场诊断包的导出选项。
///
/// 默认值按"能安全转发"取舍：图片默认不带（可能含客户产品外观），脱敏默认开启；
/// 管理员在明确知道用途时才把 IncludeImages / Redact=false 打开。
/// </summary>
/// <param name="IncludeImages">是否把窗口内的 NG 留证图一起打包。</param>
/// <param name="Redact">是否对设备标识、路径、人员与网络地址做脱敏。</param>
/// <param name="WindowMinutes">故障回溯窗口（分钟）；0 表示不按时间过滤。</param>
/// <param name="WorkflowId">指定要快照的工作流；为空时取第一份已保存工作流。</param>
/// <param name="Note">现场工程师填写的现象描述，原样写入 Report.html（同样参与脱敏）。</param>
public sealed record FieldDiagnosticPackageRequest(
    bool IncludeImages = false,
    bool Redact = true,
    int WindowMinutes = 60,
    string? WorkflowId = null,
    string? Note = null);

/// <summary>规则引擎给出的一条诊断线索。</summary>
/// <param name="Severity">Critical / Warning / Info。</param>
/// <param name="Category">Camera / Algorithm / Workflow / Production / Environment。</param>
/// <param name="Title">一句话结论。</param>
/// <param name="Evidence">支撑该结论的实测数据，禁止写臆测值。</param>
/// <param name="SuggestedAction">现场可执行的下一步。</param>
public sealed record FieldDiagnosticFinding(
    string Severity,
    string Category,
    string Title,
    string Evidence,
    string SuggestedAction);

/// <summary>自动故障分析结果。</summary>
public sealed record FieldDiagnosticAnalysis(
    string GeneratedBy,
    string Summary,
    IReadOnlyList<FieldDiagnosticFinding> Findings);

/// <summary>单个数据源的采集结果，用于 Report.html 说明"哪些证据缺失"，避免把残缺当全量。</summary>
public sealed record FieldDiagnosticSourceStatus(string Name, bool Succeeded, string? Error);
