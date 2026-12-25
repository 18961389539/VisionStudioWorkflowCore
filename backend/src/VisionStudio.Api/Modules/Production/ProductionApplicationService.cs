using Microsoft.Extensions.Options;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Modules.Production;

public sealed class ProductionApplicationService(
    ProductionRuntimeService production,
    JobStore jobs,
    ProductRecipeStore productRecipes,
    RecipeParameterStore recipeParameters,
    RecipeRolloutService rollout,
    OperatorLayoutStore layouts,
    ProductionFleet fleet,
    AlarmStore alarms,
    TraceabilityStore traces,
    ProductionOperatorConsoleService console,
    OperatorHandoffNoteStore notes,
    DeviceActionAuthorizationService deviceAuthorization,
    FrameDropTelemetryService telemetry,
    TaskStatusService tasks,
    RuntimeDependencyManifestService dependencies,
    WorkflowModuleExpander modules,
    VisionNodeRegistry nodes,
    IVisionWorkflowRunner runner,
    RunStore runStore,
    RunTraceRecorder recorder,
    IOptions<ProductionFleetOptions> fleetOptions,
    ProductionValidator validator)
{
    public ProductionRuntimeStatus GetStatus() => production.Status;

    public async Task<(ProductionRuntimeConfig Config, string ETag)> GetConfigAsync(CancellationToken ct)
    {
        var config = await production.GetConfigAsync(ct);
        return (config, ProductionRuntimeConfigStore.RevisionOf(config));
    }

    public ProductionPtpGuardSnapshot? GetPtpGuard() => production.Status.PtpGuard;

    public ProductionSynchronizationGuardSnapshot? GetSynchronizationGuard() => production.Status.SynchronizationGuard;

    public async Task<(bool Forbidden, ProductionRuntimeConfig? Saved, string? ETag)> UpdateConfigAsync(
        ProductionRuntimeConfig request,
        string expectedRevision,
        bool isAdministrator,
        CancellationToken ct)
    {
        var existing = await production.GetConfigAsync(ct);
        if (request.AllowUnapprovedNodesInProduction != existing.AllowUnapprovedNodesInProduction && !isAdministrator)
            return (true, null, null);

        var saved = await production.UpdateConfigAsync(request, ct, expectedRevision);
        return (false, saved, ProductionRuntimeConfigStore.RevisionOf(saved));
    }

    public async Task<ProductionRuntimeConfig> UpdateMaturityPolicyAsync(
        ProductionMaturityPolicyRequest request,
        CancellationToken ct)
    {
        var current = string.IsNullOrWhiteSpace(request.StationId)
            ? await production.GetConfigAsync(ct)
            : await production.GetConfigAsync(request.StationId, ct);
        var etag = ProductionRuntimeConfigStore.RevisionOf(current);
        var updated = current with { AllowUnapprovedNodesInProduction = request.AllowUnapprovedNodesInProduction };
        return string.IsNullOrWhiteSpace(request.StationId)
            ? await production.UpdateConfigAsync(updated, ct, etag)
            : await production.UpdateConfigAsync(request.StationId, updated, ct, etag);
    }

    public Task<ProductionRuntimeStatus> StartAsync(ProductionStartRequest request, HttpContext http, CancellationToken ct)
        => tasks.TrackAsync("production.start", http, request.JobId, () => production.StartAsync(request.JobId, ct, request.BatchId), ct);

    public FrameDropQueryResult QueryFrameDrops(FrameDropQuery query) => telemetry.QueryDrops(query);

    public BatchFrameLifecycleStats? GetBatchFrameStats(string batchId, string? stationId, string? cameraId, string? productId)
        => telemetry.GetBatchStats(batchId, stationId, cameraId, productId);

    public Task<ProductionRuntimeStatus> StopAsync(HttpContext http, CancellationToken ct)
        => tasks.TrackAsync("production.stop", http, null, () => production.StopAsync(ct), ct);

    public Task<ProductionRuntimeStatus> RecoverAsync(CancellationToken ct) => production.RecoverAsync(ct);

    public Task<ProductionRuntimeStatus> ResetConsecutiveNgAsync(string actor, string? reason, CancellationToken ct)
        => production.ResetConsecutiveNgAsync(actor, reason, ct);

    public async Task<(string AuditTarget, ProductionRuntimeStatus Status)> ResolveDeviceActionsAsync(
        DeviceActionResolutionRequest request,
        string? operatorName,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(request.ManualIntentId))
        {
            deviceAuthorization.ResolveManualIntent(
                request.ManualIntentId,
                operatorName ?? string.Empty,
                string.IsNullOrWhiteSpace(request.Reason) ? "manual reconciliation" : request.Reason,
                request.Evidence,
                request.DeviceIdentityEvidence);
            return (request.ManualIntentId, production.Status);
        }

        await production.ResolveUnknownDeviceActionsAsync(request, operatorName ?? string.Empty, ct);
        return (request.RunId, production.Status);
    }

    public object? GetPendingDeviceActions()
    {
        var state = production.DeviceActionResolutionState;
        var manual = deviceAuthorization.UnresolvedManualIntents()
            .Select(x => new
            {
                x.RunId,
                x.Action,
                x.DeviceIds,
                x.RobotIds,
                x.CameraIds,
                x.SetAt,
                State = x.State.ToString(),
                x.ClosedReason
            })
            .ToArray();
        if (state is null && manual.Length == 0)
            return null;

        return new
        {
            state?.RunId,
            state?.ManifestHash,
            state?.DeviceIds,
            state?.RobotIds,
            state?.DeviceFingerprints,
            state?.Phase,
            state?.SetAt,
            state?.Reason,
            state?.Unreadable,
            ManualIntents = manual
        };
    }

    public async Task<(IReadOnlyList<AlarmRecord> Items, long Total)> ListAlarmsAsync(
        string? stationId,
        bool? activeOnly,
        bool? pendingOnly,
        int? skip,
        int? take,
        CancellationToken ct)
    {
        var source = AlarmSourceForStation(stationId);
        var page = await alarms.ListAsync(activeOnly ?? false, skip ?? 0, take ?? AlarmStore.DefaultPageSize, ct, pendingOnly ?? false, source);
        return (page.Items, page.Total);
    }

    public Task<AlarmSummary> GetAlarmSummaryAsync(string? stationId, CancellationToken ct)
        => alarms.GetSummaryAsync(ct, AlarmSourceForStation(stationId));

    public Task<AlarmRecord> AcknowledgeAlarmAsync(string id, CancellationToken ct)
        => alarms.AcknowledgeAsync(id, ct);

    public Task<AlarmRecord> UnacknowledgeAlarmAsync(string id, CancellationToken ct)
        => alarms.UnacknowledgeAsync(id, ct);

    public async Task<(string AuditTarget, AlarmRecord Record)> RaiseOperatorCallAsync(OperatorCallRequest request, CancellationToken ct)
    {
        var message = validator.NormalizeOperatorCallMessage(request.Message);
        var source = AlarmSourceForStation(request.StationId) ?? "ProductionRuntime";
        var record = await alarms.RaiseAsync("OPERATOR-CALL", AlarmSeverity.Error, source, message, null, ct);
        return (message, record);
    }

    public async Task<string> ResolveOperatorCallAsync(OperatorCallRequest request, CancellationToken ct)
    {
        var source = AlarmSourceForStation(request.StationId) ?? "ProductionRuntime";
        await alarms.RecoverAsync("OPERATOR-CALL", source, ct);
        return source;
    }

    public Task<IReadOnlyList<OperatorHandoffNoteRecord>> ListHandoffNotesAsync(string? stationId, int? take, CancellationToken ct)
        => notes.ListAsync(stationId, take ?? 20, ct);

    public Task<OperatorHandoffNoteRecord> CreateHandoffNoteAsync(HandoffNoteRequest request, string actor, CancellationToken ct)
        => notes.CreateAsync(request.StationId, request.Note ?? string.Empty, request.Shift, actor, ct);

    public IReadOnlyList<ProductionStationRuntimeStatus> ListRuntimeStatuses() => production.ListStatuses();

    public ProductionStationRuntimeStatus GetRuntimeStatus(string stationId) => production.GetStatus(stationId);

    public async Task<(ProductionRuntimeConfig Config, string ETag)> GetStationConfigAsync(string stationId, CancellationToken ct)
    {
        var config = await production.GetConfigAsync(stationId, ct);
        return (config, ProductionRuntimeConfigStore.RevisionOf(config));
    }

    public async Task<(bool Forbidden, ProductionRuntimeConfig? Saved, string? ETag)> UpdateStationConfigAsync(
        string stationId,
        ProductionRuntimeConfig request,
        string expectedRevision,
        bool isAdministrator,
        CancellationToken ct)
    {
        var existing = await production.GetConfigAsync(stationId, ct);
        if (request.AllowUnapprovedNodesInProduction != existing.AllowUnapprovedNodesInProduction && !isAdministrator)
            return (true, null, null);

        var saved = await production.UpdateConfigAsync(stationId, request, ct, expectedRevision);
        return (false, saved, ProductionRuntimeConfigStore.RevisionOf(saved));
    }

    public Task<ProductionStationRuntimeStatus> StartStationAsync(string stationId, ProductionStartRequest request, HttpContext http, CancellationToken ct)
        => tasks.TrackAsync("production.start", http, $"{stationId}:{request.JobId}", () => production.StartAsync(stationId, request.JobId, ct), ct);

    public Task<ProductionStationRuntimeStatus> StopStationAsync(string stationId, HttpContext http, CancellationToken ct)
        => tasks.TrackAsync("production.stop", http, stationId, () => production.StopAsync(stationId, ct), ct);

    public Task<ProductionStationRuntimeStatus> RecoverStationAsync(string stationId, CancellationToken ct)
        => production.RecoverAsync(stationId, ct);

    public Task<ProductionStationRuntimeStatus> ResetStationConsecutiveNgAsync(string stationId, string actor, string? reason, CancellationToken ct)
        => production.ResetConsecutiveNgAsync(stationId, actor, reason, ct);

    public (string? TriggerId, ProductionStationRuntimeStatus Status) TriggerStation(string stationId, string? eventId)
    {
        var accepted = production.Trigger(stationId, eventId);
        return (accepted?.Event.EventId, production.GetStatus(stationId));
    }

    public IReadOnlyList<ProductionTriggerEvent> ListStationTriggers(string stationId)
        => production.ListTriggers(stationId);

    public ProductionStationResultSnapshot? GetStationLatestResult(string stationId)
        => production.GetLatestResult(stationId);

    public Task RemoveStationAsync(string stationId, CancellationToken ct)
        => production.RemoveStationAsync(stationId, ct);

    public Task<IReadOnlyList<ProductionStationRuntimeStatus>> StartAllStationsAsync(HttpContext http, CancellationToken ct)
        => tasks.TrackAsync("production.start-all", http, "all", () => production.StartAllAsync(ct), ct);

    public Task<IReadOnlyList<ProductionStationRuntimeStatus>> StopAllStationsAsync(HttpContext http, CancellationToken ct)
        => tasks.TrackAsync("production.stop-all", http, "all", () => production.StopAllAsync(ct), ct);

    public ProductionDeviceActionPendingState? GetStationPendingDeviceActions(string stationId)
        => production.GetDeviceActionResolutionState(stationId);

    public async Task<ProductionStationRuntimeStatus> ResolveStationDeviceActionsAsync(
        string stationId,
        DeviceActionResolutionRequest request,
        string? operatorName,
        CancellationToken ct)
    {
        await production.ResolveUnknownDeviceActionsAsync(stationId, request, operatorName ?? string.Empty, ct);
        return production.GetStatus(stationId);
    }

    // --- Workstation ---

    public async Task<(OperatorLayout Layout, string ETag)> GetOperatorLayoutAsync(string jobId, CancellationToken ct)
    {
        await RequireJobAsync(jobId, ct);
        var layout = await layouts.GetAsync(jobId, ct);
        return (layout, OperatorLayoutStore.RevisionOf(layout));
    }

    public async Task<(OperatorLayout Layout, string ETag)> SaveOperatorLayoutAsync(
        string jobId,
        OperatorLayout request,
        string expectedRevision,
        CancellationToken ct)
    {
        await RequireJobAsync(jobId, ct);
        var layout = await layouts.SaveAsync(jobId, request, expectedRevision, ct);
        return (layout, OperatorLayoutStore.RevisionOf(layout));
    }

    public IReadOnlyList<ProductionStationOverview> GetFleetSnapshot() => fleet.Snapshot();

    public Task<StationProductionControlBatch> ControlFleetAsync(StationProductionControlRequest request, CancellationToken ct)
        => fleet.ControlAsync(request, ct);

    public async Task<ProductionStationStatus?> GetLocalStationStatusAsync(CancellationToken ct)
    {
        if (fleetOptions.Value.StationId is not { } stationId)
            return null;

        var runtime = production.Status;
        var job = runtime.JobId is { Length: > 0 } jobId ? await jobs.GetStationJobAsync(jobId, ct) : null;
        var alarm = await alarms.GetSummaryAsync(ct);
        return new ProductionStationStatus(
            stationId,
            runtime.State,
            runtime.JobId,
            job,
            runtime.LockedJobVersion,
            runtime.LockedWorkflowHash,
            runtime.CycleCount,
            runtime.OkCount,
            runtime.NgCount,
            runtime.LastDisposition,
            runtime.LastCycleAt,
            alarm.ActiveCount,
            alarm.CriticalCount,
            alarm.PendingCount);
    }

    public async Task<ProductionOperatorPreview?> GetOperatorPreviewAsync(string? stationId, bool? ngOnly, CancellationToken ct)
    {
        var state = string.IsNullOrWhiteSpace(stationId) ? production.Status : ToRuntimeStatus(production.GetStatus(stationId));
        if (!state.ProductionLocked || state.JobId is not { } jobId || state.LockedJobVersion is not { } version ||
            state.StartedAt is not { } startedAt)
            return null;

        var source = string.IsNullOrWhiteSpace(stationId)
            ? "ProductionRuntime"
            : $"ProductionRuntime:{ProductionRuntimeStationIds.Normalize(stationId)}";
        var preview = await traces.GetOperatorPreviewAsync(jobId, version, startedAt, ct, ngOnly == true, source);
        var current = string.IsNullOrWhiteSpace(stationId) ? production.Status : ToRuntimeStatus(production.GetStatus(stationId));
        if (preview is null || !current.ProductionLocked || current.StartedAt != startedAt || current.JobId != jobId || current.LockedJobVersion != version)
            return null;

        return preview;
    }

    public Task<ProductionOperatorConsoleSnapshot> GetOperatorConsoleAsync(string? stationId, CancellationToken ct)
        => console.GetSnapshotAsync(stationId, ct);

    public Task<ProductionRecipeSwitchCheck> CheckRecipeSwitchAsync(ProductionRecipeSwitchRequest request, CancellationToken ct)
        => console.CheckSwitchAsync(request.StationId, request.JobId, ct);

    public Task<ProductionRecipeSwitchResult> SwitchRecipeAsync(ProductionRecipeSwitchRequest request, CancellationToken ct)
        => console.SwitchAsync(request.StationId, request.JobId, ct);

    // --- Jobs ---

    public Task<IReadOnlyList<JobDescriptor>> ListJobsAsync(CancellationToken ct) => jobs.ListAsync(ct);

    public async Task<JobDescriptor> CreateJobAsync(CreateJobRequest request, CancellationToken ct)
    {
        await validator.ValidateWorkflowAsync(request.Workflow, ct);
        return await jobs.CreateAsync(request, ct);
    }

    public Task<JobDescriptor?> GetJobAsync(string id, CancellationToken ct) => jobs.GetAsync(id, ct);

    public async Task<JobVersionSnapshot> AddJobVersionAsync(string id, SaveJobVersionRequest request, CancellationToken ct)
    {
        await validator.ValidateWorkflowAsync(request.Workflow, ct);
        return await jobs.AddVersionAsync(id, request, ct);
    }

    public Task<JobVersionSnapshot?> GetJobVersionAsync(string id, int version, CancellationToken ct)
        => jobs.GetVersionAsync(id, version, ct);

    public async Task<PublishVersionOutcome> PublishVersionAsync(
        string id,
        int version,
        bool? acknowledgeMaturityNodes,
        DateTimeOffset? expectedUpdatedAt,
        HttpContext http,
        CancellationToken ct)
    {
        var snapshot = await jobs.GetVersionAsync(id, version, ct)
            ?? throw new ApiNotFoundException($"Version {version} does not exist for job '{id}'.");
        await validator.ValidateWorkflowAsync(snapshot.Workflow, ct);

        var findings = NodeMaturityGate.Scan(snapshot.Workflow);
        if (findings.Count > 0)
        {
            var allowUnapproved = (await production.GetConfigAsync(ct)).AllowUnapprovedNodesInProduction;

            if (NodeMaturityGate.HasUnapprovedExperimental(findings) && !allowUnapproved)
            {
                return new PublishVersionOutcome(
                    Conflict: new NodeMaturityGate.AcknowledgementRequired(
                        NodeMaturityGate.AcknowledgementRequired.AdminOverrideRequiredCode,
                        "该版本包含未批准的 Experimental 节点，生产工程禁止直接使用，除非管理员显式开启允许开关（AllowUnapprovedNodesInProduction）。",
                        findings));
            }

            if (acknowledgeMaturityNodes != true)
            {
                return new PublishVersionOutcome(
                    Conflict: new NodeMaturityGate.AcknowledgementRequired(
                        NodeMaturityGate.AcknowledgementRequired.ResponseCode,
                        $"该版本包含 {findings.Count} 个未达到 Stable 的节点（Experimental/Preview）。确认继续后才会发布，确认记录进入审计。",
                        findings));
            }

            AuditContext.SetTarget(http, $"{id}@v{version} {NodeMaturityGate.Describe(findings)}");
        }

        var manifest = await dependencies.CaptureAsync(snapshot.Workflow, ct);
        var published = await jobs.PublishAsync(id, version, "Publish", manifest, ct, expectedUpdatedAt);
        return new PublishVersionOutcome(Published: published);
    }

    public async Task<JobDescriptor> RollbackJobAsync(
        string id,
        int version,
        DateTimeOffset? expectedUpdatedAt,
        CancellationToken ct)
    {
        var snapshot = await jobs.GetVersionAsync(id, version, ct)
            ?? throw new ApiNotFoundException($"Version {version} does not exist for job '{id}'.");
        await validator.ValidateWorkflowAsync(snapshot.Workflow, ct);
        var manifest = await dependencies.CaptureAsync(snapshot.Workflow, ct);
        return await jobs.PublishAsync(id, version, "Rollback", manifest, ct, expectedUpdatedAt);
    }

    public async Task<RuntimeDependencyManifest> GetJobDependenciesAsync(string id, CancellationToken ct)
    {
        var snapshot = await jobs.GetPublishedSnapshotAsync(id, ct);
        return snapshot.DependencyManifest;
    }

    public async Task<RuntimeDependencyValidation> ValidateJobDependenciesAsync(string id, CancellationToken ct)
    {
        var snapshot = await jobs.GetPublishedSnapshotAsync(id, ct);
        return await dependencies.ValidateAsync(snapshot.DependencyManifest, snapshot.Workflow, ct);
    }

    public async Task<WorkflowRunResult> RunPublishedJobAsync(string id, CancellationToken ct)
    {
        var snapshot = await jobs.GetPublishedSnapshotAsync(id, ct);
        await dependencies.ValidateOrThrowAsync(snapshot.DependencyManifest, snapshot.Workflow, ct);
        var context = new RunTraceContext("PublishedJob", id, snapshot.Version, snapshot.WorkflowHash, DependencyManifestHash: snapshot.DependencyManifest.ManifestHash);
        var runId = RunTraceRecorder.NewRunId();
        using var lease = await production.AcquireRunLeaseAsync(runId, snapshot.Workflow, $"Cannot run job '{id}'", ct);
        using var commandScope = DeviceCommandOwnership.Enter(lease);

        var effectiveWorkflow = (await modules.ExpandAsync(snapshot.Workflow, ct)).Workflow;
        var hasSideEffects = DeviceSideEffectClassifier.HasDeviceSideEffects(effectiveWorkflow, nodes);
        using var actionIntent = hasSideEffects
            ? await deviceAuthorization.BeginWorkflowIntentAsync("workflow.run.publishedJob", effectiveWorkflow, runId, ct)
            : null;
        if (hasSideEffects)
            await recorder.BeginStrictAsync(runId, DateTimeOffset.UtcNow, snapshot.Workflow, context);
        else
            await recorder.BeginAsync(runId, DateTimeOffset.UtcNow, snapshot.Workflow, context);

        var result = await runner.RunAsync(snapshot.Workflow, new VisionRunOptions(DebugRunMode.Full, CaptureNodeImages: true), runId, ct);
        await recorder.FinalizeAsync(result, snapshot.Workflow, context);

        if (actionIntent is not null)
        {
            if (result.Success && !DeviceSideEffectClassifier.RequiresManualReconciliation(effectiveWorkflow, result, nodes))
                actionIntent.Complete();
            else if (result.Success)
                actionIntent.MarkUnknown("the published job returned success but an unconfirmed device action still awaits completion or manual reconciliation");
        }

        return result;
    }

    public void StoreRunResult(WorkflowRunResult result) => runStore.Put(result);

    // --- Product Recipes ---

    public async Task<JobDescriptor> CreateRecipeAsync(CreateRecipeRequest request, CancellationToken ct)
    {
        await validator.ValidateWorkflowAsync(request.Workflow, ct);
        return await jobs.CreateAsync(new CreateJobRequest(
            request.Id ?? $"recipe-{Guid.NewGuid():N}",
            request.Name,
            request.Description,
            request.Workflow,
            request.ChangeNote ?? "Initial recipe version",
            ParameterBindings: request.ParameterBindings,
            RequiresValidation: true), ct);
    }

    public Task<JobDescriptor> CloneRecipeAsync(string id, CopyRecipeRequest request, CancellationToken ct)
        => productRecipes.CloneRecipeAsync(
            id,
            new CloneRecipeRequest(request.NewId ?? $"recipe-{Guid.NewGuid():N}", null, null, request.Name, request.Description, request.SourceVersion),
            ct);

    public Task<JobVersionDiff> DiffRecipeAsync(string id, int fromVersion, int toVersion, CancellationToken ct)
        => productRecipes.DiffAsync(id, fromVersion, toVersion, ct);

    public Task<IReadOnlyList<ValidationCandidateInfo>> ListValidationCandidatesAsync(string id, int version, CancellationToken ct)
        => productRecipes.ValidationCandidatesAsync(id, version, ct);

    public Task<JobVersionValidationInfo> LinkRecipeValidationAsync(string id, int version, LinkRecipeValidationRequest request, CancellationToken ct)
        => productRecipes.LinkValidationAsync(id, version, request, ct);

    // --- Recipe Parameters ---

    public Task<ParameterValueSet> GetRecipeParametersAsync(string id, CancellationToken ct)
        => recipeParameters.GetRecipeAsync(id, ct);

    public Task<ParameterValueSet> ReplaceRecipeParametersAsync(string id, ReplaceParameterValuesRequest request, CancellationToken ct)
        => recipeParameters.ReplaceRecipeAsync(id, request, ct);

    public Task<ResolvedRecipeParameterization> ResolveRecipeParametersAsync(string id, ResolveRecipeParametersRequest request, CancellationToken ct)
        => recipeParameters.ResolveForJobAsync(id, request.Workflow, request.Bindings, ct);

    public async Task<object> GetJobVersionParameterizationAsync(string id, int version, CancellationToken ct)
    {
        var snapshot = await jobs.GetVersionAsync(id, version, ct)
            ?? throw new ApiNotFoundException($"Recipe '{id}' V{version} does not exist.");
        return new
        {
            snapshot.JobId,
            snapshot.Version,
            snapshot.BaseWorkflowHash,
            snapshot.WorkflowHash,
            snapshot.BaseWorkflow,
            effectiveWorkflow = snapshot.Workflow,
            parameterBindings = snapshot.ParameterBindings,
            parameterSnapshot = snapshot.ParameterSnapshot,
            bindingCount = snapshot.ParameterBindings?.Count ?? 0
        };
    }

    // --- Recipe Delivery ---

    public Task<IReadOnlyList<RecipeRolloutBatch>> ListRecipeRolloutsAsync(CancellationToken ct)
        => rollout.ListAsync(ct);

    public Task<IReadOnlyList<StationRecipeRollout>> LatestRecipeRolloutsByStationAsync(CancellationToken ct)
        => rollout.LatestByStationAsync(ct);

    public Task<RecipeRolloutBatch> SendRecipeRolloutAsync(string id, RecipeRolloutRequest request, CancellationToken ct)
        => rollout.SendAsync(id, request, ct);

    public Task<IReadOnlyList<RecipeDeliveryReceipt>> ListRecipeDeliveriesAsync(CancellationToken ct)
        => jobs.ListRecipeDeliveriesAsync(ct);

    public Task<RecipeDeliveryReceipt> ReceiveRecipeDeliveryAsync(StationRecipeDelivery request, CancellationToken ct)
    {
        validator.ValidateDeliveryTarget(request, fleetOptions.Value.StationId);
        return jobs.ReceiveDeliveryAsync(request, ct);
    }

    public async Task<(string AuditTarget, PublishVersionOutcome Outcome)> PublishRecipeDeliveryAsync(
        string id,
        PublishRecipeDeliveryRequest request,
        HttpContext http,
        CancellationToken ct)
    {
        var receipt = await jobs.GetRecipeDeliveryAsync(id, ct)
            ?? throw new ApiNotFoundException("The staged recipe delivery was not found.");
        validator.ValidateDeliveryPublishRevision(request.ExpectedUpdatedAt);
        var auditTarget = $"{receipt.JobId}@v{receipt.LocalVersion}/delivery-{id}";
        AuditContext.SetTarget(http, auditTarget);
        var outcome = await PublishVersionAsync(
            receipt.JobId,
            receipt.LocalVersion,
            request.AcknowledgeMaturityNodes,
            request.ExpectedUpdatedAt,
            http,
            ct);
        return (auditTarget, outcome);
    }

    // --- Tasks ---

    public Task<TaskPageDto> ListTasksAsync(
        int? offset,
        int? limit,
        string? status,
        string? type,
        string? correlationId,
        string? actor,
        CancellationToken ct)
        => tasks.ListAsync(offset ?? 0, limit ?? 50, status, type, correlationId, actor, ct);

    public Task<TaskStatusDto?> GetTaskAsync(string taskId, CancellationToken ct)
        => tasks.GetAsync(taskId, ct);

    private async Task RequireJobAsync(string jobId, CancellationToken ct)
    {
        if (await jobs.GetStationJobAsync(jobId, ct) is null)
            throw new ApiNotFoundException($"Job '{jobId}' does not exist.");
    }

    private static ProductionRuntimeStatus ToRuntimeStatus(ProductionStationRuntimeStatus status) => new(
        status.State, status.JobId, status.LockedJobVersion, status.LockedWorkflowHash, status.LockedDependencyManifestHash,
        status.StartedAt, status.LastCycleAt, status.CurrentRunId, status.CycleCount, status.OkCount, status.NgCount,
        status.ErrorCount, status.ConsecutiveFailures, status.WatchdogTrips, status.LastDurationMs, status.LastDisposition,
        status.LastError, status.ProductionLocked, status.PtpGuard, status.SynchronizationGuard, status.PendingTraceCount,
        status.TraceQueueCapacity, status.RecoveryAttempts, status.HasDeviceSideEffects, status.StatusEpoch, status.StatusVersion,
        status.ConsecutiveNgCount, status.MaxConsecutiveNgCount, status.ConsecutiveErrorCount, status.LastOkAt, status.LastNgAt,
        status.ConsecutiveNgWarning, status.ConsecutiveNgStopRequested, status.ConsecutiveNgStopReason,
        status.ConsecutiveDefects, status.LastNgRecovery, status.SessionId);

    private static string? AlarmSourceForStation(string? stationId)
        => string.IsNullOrWhiteSpace(stationId) || ProductionRuntimeStationIds.IsDefault(stationId)
            ? null
            : $"ProductionRuntime:{ProductionRuntimeStationIds.Normalize(stationId)}";
}
