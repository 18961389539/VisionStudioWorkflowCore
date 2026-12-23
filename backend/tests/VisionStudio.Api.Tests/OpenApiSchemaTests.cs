using System.Text.Json;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using VisionStudio.Abstractions;
using VisionStudio.AI.Workflow;
using VisionStudio.Api;
using VisionStudio.Api.Optical;
using VisionStudio.Api.Operations;
using VisionStudio.Api.Shadow;
using VisionStudio.Engine;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Reporting;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 契约相关守卫：这些 DTO 通过 <c>Produces&lt;T&gt;()</c> 进入 OpenAPI 文档（P1-4 契约单一真相源）。
/// System.Text.Json 的 schema 导出器对某些构造参数默认值会抛异常（已知坑：非 nullable struct 参数
/// 写 <c>= default</c> 时元数据里默认值为 null，导出器用非 nullable 的 T 去 unbox）。
/// 一旦某个 DTO 无法生成 schema，<c>/openapi/v1.json</c> 会整体 400，前端类型生成与契约测试全断。
/// 因此这里逐个类型直接导出 schema——失败时能立刻指出是哪个类型，而不是只看到整份文档 500。
/// </summary>
public class OpenApiSchemaTests
{
    public static IEnumerable<object[]> ExposedDtos() =>
    [
        [typeof(DeviceDescriptor)],
        [typeof(NodeCatalogItem)],
        [typeof(RobotDescriptor)],
        [typeof(JobDescriptor)],
        [typeof(AlarmRecord)],
        [typeof(RunTraceRecord)],
        [typeof(TracePage)],
        [typeof(WorkflowRunResult)],
        [typeof(NodeContractMetadata)],
        [typeof(UpgradePreflightBundle)],
        [typeof(ContractMigrationExecutionResult)],
        [typeof(FieldObservabilityReport)],
        [typeof(ResultTraceChain)],
        // 以下 DTO 在 2026-12-23 交付中新增/修改后进入 OpenAPI；一旦某个结构体默认值
        // 让 schema 导出抛异常，整份 /openapi/v1.json 会 400，在这里能直接定位到类型。
        [typeof(AcceptanceReport)],
        [typeof(FailureAnalysisRecord)],
        [typeof(ShadowValidationReport)],
        [typeof(OpticalCandidateConfig)],
        [typeof(OpticalHardwareReadback)],
        [typeof(OpticalTrialRecord)],
        [typeof(OpticalTrialOutcome)],
        [typeof(OpticalDebugSessionInfo)],
        [typeof(OpticalAutoTuneResult)],
        [typeof(SolutionProposalSession)],
        [typeof(SolutionProposalReport)]
    ];

    [Theory]
    [MemberData(nameof(ExposedDtos))]
    public void Dto_CanProduceJsonSchema(Type type)
    {
        // JsonSchemaExporter 要求 options 显式带 TypeInfoResolver（否则 ValidateOptions 直接抛）。
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };
        var node = JsonSchemaExporter.GetJsonSchemaAsNode(options, type);
        Assert.NotNull(node);
    }
}
