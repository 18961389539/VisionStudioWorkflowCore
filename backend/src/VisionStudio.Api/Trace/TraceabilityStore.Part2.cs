using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api;

public sealed partial class TraceabilityStore
{

    private RunTraceRecord ToRecord(RunTraceEntity e, bool includeReports = true)
    {
        var nodeReports = includeReports
            ? JsonSerializer.Deserialize<List<NodeRunReport>>(e.NodeReportsJson, _json) ?? []
            : (IReadOnlyList<NodeRunReport>)Array.Empty<NodeRunReport>();
        var reviewHistory = string.IsNullOrWhiteSpace(e.ReviewHistoryJson)
            ? []
            : (JsonSerializer.Deserialize<List<TraceReviewEntry>>(e.ReviewHistoryJson, _json) ?? []);
        return new RunTraceRecord(
            e.RunId, e.StartedAt, e.Source, e.JobId, e.JobVersion, e.WorkflowId, e.WorkflowName,
            e.WorkflowHash, e.DependencyManifestHash, e.ExecutionStatus, e.Disposition,
            e.TotalDurationMs, e.NodeCount, e.OverlayCount, e.HasPreview, e.HasReplayInput,
            e.ReplaySourceNodeId, e.Error, e.Note, nodeReports, e.ErrorCode,
            e.InitialDisposition ?? (e.Disposition == "PENDING" ? null : e.Disposition),
            e.ReviewedDisposition, e.ReviewedAt, e.ReviewedBy, e.ReviewNote, reviewHistory,
            e.HasReplayFrameSet, e.ReplayFrameSetSourceNodeId);
    }

    private static string Sanitize(string id) => string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
}
