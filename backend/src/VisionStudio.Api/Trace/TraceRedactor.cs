using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Engine;

namespace VisionStudio.Api;

/// <summary>
/// 追溯数据脱敏器：在导出/调试包生成时对产品码、工位、操作员、备注、节点报告中的路径/IP/条码等敏感信息进行掩码。
/// </summary>
public static class TraceRedactor
{
    public static RunTraceRecord Redact(RunTraceRecord record, JsonSerializerOptions jsonOptions)
    {
        var redactedReports = RedactNodeReports(record.NodeReports, jsonOptions);
        var redactedHistory = record.ReviewHistory?
            .Select(h => h with
            {
                ReviewedBy = string.IsNullOrWhiteSpace(h.ReviewedBy) ? h.ReviewedBy : "[REDACTED-USER]",
                Note = string.IsNullOrWhiteSpace(h.Note) ? h.Note : DiagnosticRedactor.RedactText(h.Note)
            })
            .ToArray();

        return record with
        {
            StationId = string.IsNullOrWhiteSpace(record.StationId) ? record.StationId : "[REDACTED-STATION]",
            ProductCode = string.IsNullOrWhiteSpace(record.ProductCode) ? record.ProductCode : "[REDACTED-PRODUCT]",
            ReviewedBy = string.IsNullOrWhiteSpace(record.ReviewedBy) ? record.ReviewedBy : "[REDACTED-USER]",
            Note = string.IsNullOrWhiteSpace(record.Note) ? record.Note : DiagnosticRedactor.RedactText(record.Note),
            ReviewNote = string.IsNullOrWhiteSpace(record.ReviewNote) ? record.ReviewNote : DiagnosticRedactor.RedactText(record.ReviewNote),
            Error = string.IsNullOrWhiteSpace(record.Error) ? record.Error : DiagnosticRedactor.RedactText(record.Error),
            NodeReports = redactedReports,
            ReviewHistory = redactedHistory
        };
    }

    public static JsonNode? RedactJson(JsonNode? node) => DiagnosticRedactor.Redact(node);

    private static IReadOnlyList<NodeRunReport> RedactNodeReports(IReadOnlyList<NodeRunReport> reports, JsonSerializerOptions jsonOptions)
    {
        if (reports.Count == 0) return reports;
        try
        {
            var node = JsonSerializer.SerializeToNode(reports, jsonOptions);
            var redacted = DiagnosticRedactor.Redact(node);
            return redacted?.Deserialize<List<NodeRunReport>>(jsonOptions) ?? [];
        }
        catch
        {
            return reports.Select(r => r with
            {
                Error = string.IsNullOrWhiteSpace(r.Error) ? r.Error : DiagnosticRedactor.RedactText(r.Error)
            }).ToArray();
        }
    }
}
