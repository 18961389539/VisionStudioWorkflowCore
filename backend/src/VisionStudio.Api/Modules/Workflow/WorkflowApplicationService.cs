using Microsoft.AspNetCore.SignalR;
using VisionStudio.Abstractions;
using VisionStudio.Api.Contracts;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;
using VisionStudio.Engine.Scripting;
using VisionStudio.Scripting;

namespace VisionStudio.Api.Modules.Workflow;

public sealed class WorkflowApplicationService(
    VisionWorkflowCompiler compiler,
    WorkflowModuleExpander modules,
    CommercialLicenseService license,
    IVisionWorkflowRunner runner,
    RunStore runStore,
    RunTraceRecorder recorder,
    ProductionRuntimeService production,
    DeviceActionAuthorizationService deviceAuthorization,
    RuntimeDependencyManifestService dependencies,
    VisionNodeRegistry nodes,
    IHubContext<DiagnosticsHub> diagnosticsHub,
    IHubContext<RunsHub> runsHub,
    WorkflowModuleStore moduleStore,
    WorkflowModuleAuthoringService moduleAuthoring,
    WorkflowStore workflowStore,
    IVisionStudioDbFactory dbFactory,
    EngineeringTemplateStore templates,
    UpgradeCompatibilityService upgradeCompatibility,
    DebugSessionService debugSessions,
    FileScriptApprovalStore scriptApprovals,
    ParameterTuningService parameterTuning,
    WorkflowValidator validator)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, NodeIntermediateCache> _crossRunDebugCaches =
        new(StringComparer.OrdinalIgnoreCase);

    // --- Execution ---

    public async Task<WorkflowCompileResponse> CompileAsync(WorkflowDefinition workflow, string actor, CancellationToken ct)
    {
        try
        {
            var expanded = await modules.ExpandAsync(workflow, ct);
            await license.EnforceWorkflowNodesAsync(expanded.Workflow.Nodes.Select(x => x.Type), expanded.Workflow.Nodes.Count, actor, ct);
            var compiled = compiler.Compile(expanded.Workflow);
            return new WorkflowCompileResponse(
                compiled.WorkflowCoreId,
                compiled.Version,
                compiled.OrderedNodeIds,
                compiled.PipelineSegments,
                compiled.PipelineSegments.Count,
                compiled.ControlRegions,
                compiled.ControlRegions.Count,
                compiled.Warnings,
                expanded.Dependencies,
                expanded.Workflow.Nodes.Count,
                compiled.DslJson);
        }
        catch (InvalidOperationException ex)
        {
            throw new ApiValidationException(ex.Message, ex);
        }
    }

    public async Task<(WorkflowValidationSuccess? Success, WorkflowValidationFailure? Failure)> ValidateAsync(
        WorkflowDefinition workflow,
        CancellationToken ct)
    {
        try
        {
            var expanded = await modules.ExpandAsync(workflow, ct);
            var compiled = compiler.Compile(expanded.Workflow);
            return (new WorkflowValidationSuccess(
                true,
                compiled.WorkflowCoreId,
                compiled.OrderedNodeIds,
                compiled.PipelineSegments,
                compiled.PipelineSegments.Count,
                compiled.ControlRegions,
                compiled.ControlRegions.Count,
                compiled.Warnings,
                expanded.Dependencies,
                expanded.Workflow.Nodes.Count,
                expanded.Workflow.Nodes.Select(x => x.Type).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()), null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or ApiProblemException)
        {
            return (null, new WorkflowValidationFailure(false, ex.Message));
        }
    }

    public async Task<WorkflowRunResult> RunAdhocAsync(WorkflowDefinition workflow, CancellationToken ct)
    {
        var context = new RunTraceContext("AdHoc");
        var runId = RunTraceRecorder.NewRunId();
        using var lease = await production.AcquireRunLeaseAsync(runId, workflow, $"Cannot run workflow '{workflow.Id}'", ct);
        using var commandScope = DeviceCommandOwnership.Enter(lease);

        var effectiveWorkflow = (await modules.ExpandAsync(workflow, ct)).Workflow;
        await dependencies.ValidateCalibrationBindingsAsync(effectiveWorkflow, ct);
        var hasSideEffects = DeviceSideEffectClassifier.HasDeviceSideEffects(effectiveWorkflow, nodes);
        using var actionIntent = hasSideEffects
            ? await deviceAuthorization.BeginWorkflowIntentAsync("workflow.run.adhoc", effectiveWorkflow, runId, ct)
            : null;
        if (hasSideEffects)
            await recorder.BeginStrictAsync(runId, DateTimeOffset.UtcNow, workflow, context);
        else
            await recorder.BeginAsync(runId, DateTimeOffset.UtcNow, workflow, context);

        var completedCount = 0;
        var runOptions = new VisionRunOptions(
            DebugRunMode.Full,
            CaptureNodeImages: true,
            ProgressObserver: evt =>
            {
                if (evt.State is "ok" or "error") Volatile.Write(ref completedCount, evt.CompletedCount);
                _ = BroadcastNodeProgressAsync(evt);
            });
        WorkflowRunResult result;
        try
        {
            result = await runner.RunAsync(workflow, runOptions, runId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await BroadcastNodeProgressAsync(
                new NodeRunProgressEvent(runId, workflow.Id, string.Empty, "canceled", Volatile.Read(ref completedCount), workflow.Nodes.Count, false));
            throw;
        }
        await recorder.FinalizeAsync(RedactTrainingModelAssets(result), workflow, context);

        if (actionIntent is not null)
        {
            if (result.Success && !DeviceSideEffectClassifier.RequiresManualReconciliation(effectiveWorkflow, result, nodes))
                actionIntent.Complete();
            else if (result.Success)
                actionIntent.MarkUnknown("the run returned success but an unconfirmed device action still awaits completion or manual reconciliation");
        }

        return result;
    }

    public async Task<WorkflowRunResult> RunDebugAsync(DebugRunRequest request, CancellationToken ct)
    {
        var completedCount = 0;
        var baseOptions = request.Options ?? new VisionRunOptions();
        var options = baseOptions with
        {
            CaptureNodeImages = true,
            IntermediateCache = baseOptions.IntermediateCache ?? (baseOptions.Mode != DebugRunMode.Full
                ? _crossRunDebugCaches.GetOrAdd(request.Workflow.Id, _ => new NodeIntermediateCache(128))
                : null),
            ProgressObserver = evt =>
            {
                if (evt.State is "ok" or "error") Volatile.Write(ref completedCount, evt.CompletedCount);
                _ = BroadcastNodeProgressAsync(evt);
            }
        };
        var context = new RunTraceContext("Debug", DebugMode: options.Mode.ToString());
        var runId = RunTraceRecorder.NewRunId();
        using var lease = await production.AcquireRunLeaseAsync(runId, request.Workflow, $"Cannot debug-run workflow '{request.Workflow.Id}'", ct);
        using var commandScope = DeviceCommandOwnership.Enter(lease);

        var effectiveWorkflow = (await modules.ExpandAsync(request.Workflow, ct)).Workflow;
        await dependencies.ValidateCalibrationBindingsAsync(effectiveWorkflow, ct);
        var hasSideEffects = DeviceSideEffectClassifier.HasDeviceSideEffects(effectiveWorkflow, options, nodes);
        using var actionIntent = hasSideEffects
            ? await deviceAuthorization.BeginWorkflowIntentAsync("workflow.run.debug", effectiveWorkflow, runId, ct)
            : null;
        if (hasSideEffects)
            await recorder.BeginStrictAsync(runId, DateTimeOffset.UtcNow, request.Workflow, context);
        else
            await recorder.BeginAsync(runId, DateTimeOffset.UtcNow, request.Workflow, context);

        WorkflowRunResult result;
        try
        {
            result = await runner.RunAsync(request.Workflow, options, runId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await BroadcastNodeProgressAsync(
                new NodeRunProgressEvent(runId, request.Workflow.Id, string.Empty, "canceled", Volatile.Read(ref completedCount), request.Workflow.Nodes.Count, false));
            throw;
        }
        await recorder.FinalizeAsync(RedactTrainingModelAssets(result), request.Workflow, context);
        if (actionIntent is not null)
        {
            if (result.Success && !DeviceSideEffectClassifier.RequiresManualReconciliation(effectiveWorkflow, result, nodes))
                actionIntent.Complete();
            else if (result.Success)
                actionIntent.MarkUnknown("the debug run returned success but an unconfirmed device action still awaits completion or manual reconciliation");
        }

        return result;
    }

    public bool TryGetRunArtifact(string runId, out RunArtifact artifact)
        => runStore.TryGet(runId, out artifact);

    // --- Modules ---

    public Task<IReadOnlyList<WorkflowModuleDescriptor>> ListModulesAsync(CancellationToken ct)
        => moduleStore.ListAsync(ct);

    public Task<ExtractWorkflowModuleResult> ExtractModuleAsync(ExtractWorkflowModuleRequest request, CancellationToken ct)
        => moduleAuthoring.ExtractAsync(request, ct);

    public Task<WorkflowModuleDescriptor?> GetModuleAsync(string id, CancellationToken ct)
        => moduleStore.GetAsync(id, ct);

    public Task<WorkflowModuleVersion?> GetModuleVersionAsync(string id, int version, CancellationToken ct)
        => moduleStore.GetVersionAsync(id, version, ct);

    public Task<WorkflowModuleVersion> AddModuleVersionAsync(string id, SaveWorkflowModuleVersionRequest request, CancellationToken ct)
        => moduleAuthoring.AddVersionAsync(id, request, ct);

    public async Task<object> ExpandModulesAsync(ExpandWorkflowModulesRequest request, CancellationToken ct)
    {
        var expanded = await modules.ExpandAsync(request.Workflow, ct);
        return new { expanded.Workflow, expanded.Dependencies, expandedNodeCount = expanded.Workflow.Nodes.Count };
    }

    public async Task<(bool Valid, object Payload)> ValidateModulesAsync(ExpandWorkflowModulesRequest request, CancellationToken ct)
    {
        try
        {
            var expanded = await modules.ExpandAsync(request.Workflow, ct);
            var compiled = compiler.Compile(expanded.Workflow);
            return (true, new
            {
                valid = true,
                expanded.Dependencies,
                expandedNodeCount = expanded.Workflow.Nodes.Count,
                compiled.OrderedNodeIds,
                compiled.PipelineSegments,
                compiled.ControlRegions
            });
        }
        catch (Exception ex)
        {
            return (false, new { valid = false, error = ex.Message });
        }
    }

    // --- Workflow Store ---

    public Task<IReadOnlyList<WorkflowDocumentSummary>> ListWorkflowsAsync(CancellationToken ct)
        => workflowStore.ListAsync(ct);

    public Task<LegacyNodeMigrationReport> ExecuteLegacyNodeMigrationAsync(bool write, CancellationToken ct)
        => LegacyNodeMigrationService.ExecuteAsync(workflowStore, dbFactory, write, ct);

    public async Task<string> SaveWorkflowAsync(string id, WorkflowDefinition workflow, string? expectedRevision, CancellationToken ct)
    {
        validator.ValidateExpectedRevision(expectedRevision);
        var outcome = await workflowStore.SaveAsync(id, workflow, ct, expectedRevision);
        return outcome.Revision;
    }

    public async Task<(string Reason, string Revision)> ForceOverwriteWorkflowAsync(
        string id,
        WorkflowForceOverwriteRequest request,
        CancellationToken ct)
    {
        var reason = validator.ValidateForceOverwriteReason(request.Reason);
        var outcome = await workflowStore.SaveAsync(id, request.Workflow, ct, expectedRevision: null);
        return (reason, outcome.Revision);
    }

    public Task<(WorkflowDefinition Workflow, string? Revision)?> LoadWorkflowWithRevisionAsync(string id, CancellationToken ct)
        => workflowStore.LoadWithRevisionAsync(id, ct);

    public Task<bool> DeleteWorkflowAsync(string id, CancellationToken ct)
        => workflowStore.DeleteAsync(id, ct);

    public Task<IReadOnlyList<WorkflowStore.WorkflowVersionSummary>> ListWorkflowVersionsAsync(string id, CancellationToken ct)
        => workflowStore.ListVersionsAsync(id, ct);

    public async Task<string> RestoreWorkflowVersionAsync(string id, string versionId, CancellationToken ct)
    {
        var outcome = await workflowStore.RestoreVersionAsync(id, versionId, ct);
        return outcome.Revision;
    }

    // --- Engineering Templates ---

    public Task<IReadOnlyList<EngineeringTemplateSummary>> ListTemplatesAsync(CancellationToken ct)
        => templates.ListAsync(ct);

    public Task<EngineeringTemplateDetail> CreateTemplateAsync(CreateEngineeringTemplateRequest request, string actor, CancellationToken ct)
        => templates.CreateAsync(request, actor, ct);

    public Task<EngineeringTemplateDetail> GetTemplateAsync(string templateId, CancellationToken ct)
        => templates.GetAsync(templateId, ct);

    public Task<EngineeringTemplateVersionDetail> GetTemplateVersionAsync(string templateId, int version, CancellationToken ct)
        => templates.GetVersionAsync(templateId, version, ct);

    public Task<EngineeringTemplateVersionDetail> AppendTemplateVersionAsync(
        string templateId,
        AppendEngineeringTemplateVersionRequest request,
        string actor,
        CancellationToken ct)
        => templates.AppendVersionAsync(templateId, request, actor, ct);

    public Task<TemplatePreflightResult> PreflightTemplateAsync(
        string templateId,
        int version,
        IReadOnlyList<DeviceOverrideEntry>? deviceOverrides,
        CancellationToken ct)
        => templates.PreflightAsync(templateId, version, deviceOverrides, ct);

    public Task<InstantiateEngineeringTemplateResult> InstantiateTemplateAsync(
        string templateId,
        int version,
        InstantiateEngineeringTemplateRequest request,
        string actor,
        CancellationToken ct)
        => templates.InstantiateAsync(templateId, version, request, actor, ct);

    public Task<TemplateDiffResult> DiffTemplateVersionsAsync(string templateId, int fromVersion, int toVersion, CancellationToken ct)
        => templates.DiffVersionsAsync(templateId, fromVersion, toVersion, ct);

    public Task<TemplateDiffResult> DiffTemplateAgainstProjectAsync(
        string templateId,
        int version,
        string jobId,
        int? jobVersion,
        CancellationToken ct)
        => templates.DiffAgainstProjectAsync(templateId, version, jobId, jobVersion, ct);

    public Task<IReadOnlyList<EngineeringProjectSnapshotInfo>> ListTemplateProjectSnapshotsAsync(string jobId, CancellationToken ct)
        => templates.ListProjectSnapshotsAsync(jobId, ct);

    public Task<JobVersionSnapshot> RollbackTemplateProjectAsync(string jobId, string snapshotId, string actor, CancellationToken ct)
        => templates.RollbackProjectAsync(jobId, snapshotId, actor, ct);

    // --- Upgrade & Contracts ---

    public IReadOnlyList<NodeContractMetadata> ListNodeContracts()
        => nodes.Catalog
            .Select(NodeContractCatalog.Resolve)
            .OrderBy(c => c.NodeType, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public NodeContractMetadata GetNodeContract(string nodeType)
    {
        var canonical = NodeTypeMigration.CanonicalType(nodeType);
        var item = nodes.Catalog.FirstOrDefault(x => x.Type.Equals(nodeType, StringComparison.OrdinalIgnoreCase))
            ?? (canonical is not null
                ? nodes.Catalog.FirstOrDefault(x => x.Type.Equals(canonical, StringComparison.OrdinalIgnoreCase))
                : null);
        if (item is null)
            throw new ApiNotFoundException($"Node contract for '{nodeType}' was not found.");
        return NodeContractCatalog.Resolve(item);
    }

    public Task<UpgradePreflightBundle> GenerateUpgradePreflightAsync(UpgradePreflightRequest? request, CancellationToken ct)
        => upgradeCompatibility.GeneratePreflightAsync(request ?? new UpgradePreflightRequest(), ct);

    public Task<IReadOnlyList<UpgradePreflightSummary>> ListUpgradeReportsAsync(CancellationToken ct)
        => upgradeCompatibility.ListReportsAsync(ct);

    public Task<UpgradePreflightBundle?> GetUpgradeReportAsync(string bundleId, CancellationToken ct)
        => upgradeCompatibility.GetReportAsync(bundleId, ct);

    public Task<ContractMigrationExecutionResult> ExecuteWorkflowContractMigrationAsync(
        ContractMigrationExecutionRequest? request,
        CancellationToken ct)
        => upgradeCompatibility.ExecuteWorkflowContractMigrationAsync(request ?? new ContractMigrationExecutionRequest(), ct);

    // --- Debug Sessions ---

    public async Task<(string SessionId, WorkflowRunResult Result)> CreateDebugSessionAsync(
        DebugSessionCreateRequest request,
        CancellationToken ct)
    {
        await production.EnsureWorkflowRunAllowedAsync(request.Workflow, ct);
        return await debugSessions.CreateAsync(request.Workflow, request.Options, ct);
    }

    public Task<WorkflowRunResult> ContinueDebugSessionAsync(string sessionId, CancellationToken ct)
        => debugSessions.ContinueAsync(sessionId, ct);

    public Task<WorkflowRunResult> RunDebugSessionNodeAsync(string sessionId, string nodeId, CancellationToken ct)
        => debugSessions.RunNodeAsync(sessionId, nodeId, ct);

    public async Task<DebugSessionSnapshotResponse> GetDebugSessionSnapshotAsync(string sessionId, CancellationToken ct)
    {
        var snapshot = await debugSessions.SnapshotAsync(sessionId, ct);
        return new DebugSessionSnapshotResponse(
            snapshot.SessionId,
            snapshot.State,
            snapshot.HaltNodeId,
            snapshot.HaltReason,
            snapshot.QualityDisposition,
            snapshot.Error,
            snapshot.Reports.Count,
            snapshot.Reports,
            snapshot.Overlays,
            snapshot.PreviewWidth,
            snapshot.PreviewHeight,
            snapshot.ExecutedNodeIds,
            snapshot.CreatedAt,
            snapshot.LastActivityAt);
    }

    public Task<bool> DeleteDebugSessionAsync(string sessionId)
        => debugSessions.DeleteAsync(sessionId);

    // --- Scripts ---

    public ScriptValidationResult ValidateScript(string source, CancellationToken ct)
        => ScriptEditorService.Validate(source, ct);

    public IReadOnlyList<ScriptCompletionItem> CompleteScript(string source, int offset, IReadOnlyList<string>? ports)
        => ScriptEditorService.Complete(source, offset, ports);

    public ScriptFormatResult FormatScript(string source, CancellationToken ct)
        => ScriptEditorService.Format(source, ct);

    public Task<IReadOnlyList<ScriptApprovalRecord>> ListScriptApprovalsAsync(CancellationToken ct)
        => scriptApprovals.ListAsync(ct);

    public Task<ScriptApprovalRecord> ApproveScriptAsync(ScriptApprovalRequest request, string approver, CancellationToken ct)
        => scriptApprovals.ApproveAsync(request.SourceSha256, approver, request.Role, request.Note, ct);

    public Task<ScriptApprovalRecord?> RevokeScriptAsync(string sourceSha256, string revoker, string? reason, CancellationToken ct)
        => scriptApprovals.RevokeAsync(sourceSha256, revoker, reason, ct);

    // --- Parameter Tuning ---

    public Task<ParameterTuningPreviewResult> PreviewTuningAsync(ParameterTuningPreviewRequest request, CancellationToken ct)
        => parameterTuning.PreviewAsync(request, ct);

    private async Task BroadcastNodeProgressAsync(NodeRunProgressEvent evt)
    {
        try
        {
            await Task.WhenAll(
                runsHub.Clients.All.SendAsync("runNodeProgress", evt, CancellationToken.None),
                diagnosticsHub.Clients.All.SendAsync("runNodeProgress", evt, CancellationToken.None));
        }
        catch
        {
            // SignalR 连接异常不应影响工作流主执行
        }
    }

    private static WorkflowRunResult RedactTrainingModelAssets(WorkflowRunResult result) => result with
    {
        NodeReports = result.NodeReports.Select(report =>
            report.Summary.ContainsKey("trainingModelData") || report.Summary.ContainsKey("trainingImageData") || report.Summary.ContainsKey("referenceImage")
                ? report with { Summary = report.Summary.Where(pair => pair.Key is not ("trainingModelData" or "trainingPreviewImage" or "trainingImageData" or "referenceImage")).ToDictionary(pair => pair.Key, pair => pair.Value) }
                : report).ToArray()
    };
}
