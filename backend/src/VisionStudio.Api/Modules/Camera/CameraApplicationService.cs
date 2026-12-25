using VisionStudio.Api.Contracts;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Optical;
using VisionStudio.Api.Security;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Modules.Camera;

public sealed class CameraApplicationService(
    CameraManager cameras,
    IEnumerable<ICameraAdapterProvider> adapterProviders,
    MediaLibraryService media,
    CameraFeatureProfileStore featureProfiles,
    CameraSynchronizationService syncService,
    GigENetworkDiagnosticsService gigeNetworkDiagnostics,
    CameraSynchronizationCommissioningService syncCommissioning,
    OpticalDebugSessionService opticalDebugSessions,
    OpticalTuningOptimizer opticalOptimizer,
    ProductionRuntimeService production,
    DeviceLeaseRegistry leases,
    DeviceActionAuthorizationService actionAuth,
    CameraValidator validator)
{
    public IReadOnlyList<CameraDescriptor> ListCameras() => cameras.List();

    public IReadOnlyList<object> ListAdapters() =>
        adapterProviders
            .OrderBy(x => x.Driver, StringComparer.OrdinalIgnoreCase)
            .Select(x => (object)new
            {
                x.Driver,
                x.Vendor,
                x.IsSdkAvailable,
                x.SdkError
            })
            .ToArray();

    public async Task<IReadOnlyList<CameraDiscoveredDevice>> DiscoverAsync(string? driver, CancellationToken ct)
    {
        var selected = string.IsNullOrWhiteSpace(driver)
            ? adapterProviders.ToArray()
            : adapterProviders.Where(x => string.Equals(x.Driver, driver, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selected.Length == 0)
            throw new ApiNotFoundException($"Camera adapter '{driver}' is not registered.");

        var result = new List<CameraDiscoveredDevice>();
        foreach (var provider in selected)
        {
            if (!provider.IsSdkAvailable)
            {
                if (!string.IsNullOrWhiteSpace(driver))
                    throw new ApiUnavailableException(provider.SdkError ?? $"Camera adapter '{provider.Driver}' SDK is unavailable.");
                continue;
            }
            result.AddRange(await provider.DiscoverAsync(ct));
        }

        return result.OrderBy(x => x.Driver).ThenBy(x => x.SerialNumber).ToArray();
    }

    public CameraDescriptor RegisterVendor(VendorCameraRegistrationRequest request)
    {
        validator.ValidateVendorRegistration(request);
        var provider = adapterProviders.FirstOrDefault(x => string.Equals(x.Driver, request.Driver, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiNotFoundException($"Camera adapter '{request.Driver}' is not registered.");
        if (!provider.IsSdkAvailable)
            throw new ApiUnavailableException(provider.SdkError ?? $"Camera adapter '{provider.Driver}' SDK is unavailable.");

        var device = provider.Create(new CameraAdapterRegistration(
            request.Id.Trim(), request.Name, request.SerialNumber, request.UserDefinedName, request.DeviceKey, request.Settings));
        cameras.Register(device, Math.Clamp(request.RingCapacity, 2, 64));
        return cameras.Get(request.Id.Trim());
    }

    public CameraDescriptor RegisterFile(FileCameraRegistrationRequest request)
    {
        var requestedSource = validator.ValidateFileRegistration(request);
        var source = media.ResolveSource(requestedSource);
        cameras.RegisterFile(
            request.Id.Trim(),
            string.IsNullOrWhiteSpace(request.Name) ? request.Id.Trim() : request.Name.Trim(),
            source.Source,
            source.PhysicalPath);
        return cameras.Get(request.Id.Trim());
    }

    public async Task<CameraDescriptor> OpenAsync(string id, CancellationToken ct)
    {
        await cameras.OpenAsync(id, ct);
        return cameras.Get(id);
    }

    public async Task<CameraDescriptor> CloseAsync(string id, CancellationToken ct)
    {
        await cameras.CloseAsync(id, ct);
        return cameras.Get(id);
    }

    public async Task<CameraDescriptor> StartAsync(string id, CancellationToken ct)
    {
        await cameras.StartAsync(id, ct);
        return cameras.Get(id);
    }

    public async Task<CameraDescriptor> StopAsync(string id, CancellationToken ct)
    {
        await cameras.StopAsync(id, ct);
        return cameras.Get(id);
    }

    public async Task<CameraDescriptor> UpdateSettingsAsync(string id, CameraSettings request, CancellationToken ct)
    {
        production.EnsureDependencyMutationAllowed("camera", id);
        await cameras.ApplySettingsAsync(id, request, ct);
        return cameras.Get(id);
    }

    public async Task<CameraDescriptor> TriggerAsync(string id, CancellationToken ct)
    {
        // 请求期硬件租约：触发期间独占该相机（TTL 仅作为释放路径丢失时的兜底）
        using var lease = leases.AcquireManualOrThrow("camera", id, $"Cannot trigger camera '{id}'");
        // A02：进入所有权环境——真实派发边界据此校验租约代次（失去所有权的旧调用被拒绝）。
        using var commandScope = DeviceCommandOwnership.Enter(lease);
        // R01：统一动作授权——触发会产出真实帧，属设备动作入口。
        using var intent = actionAuth.BeginManualIntent("camera.trigger", [], [], [id]);
        try
        {
            // R01（2026-10-11 复审整改）：等待**真实下发**返回才判定成功——"入队成功"不再被当成
            // "下发完成"（旧实现驱动仍在执行时接口已 200 且意图已闭合，进程中断即丢失核对记录）。
            await cameras.TriggerAsync(id, ct);
        }
        catch (CameraTriggerNotIssuedException)
        {
            // 校验拒绝（相机停止/外触发模式）：没有任何动作下发，安全清除意图。
            intent.AbortBeforeIssue();
            throw;
        }
        catch (Exception ex)
        {
            // 已入队但下发失败/被取消：动作结果未知——保留耐久记录，阻断后续动作直到人工核对。
            intent.MarkUnknown($"camera trigger dispatch did not confirm: {ex.Message}");
            throw;
        }
        // F02/R01：下发确认成功才解除意图（成帧属于采集阶段，由派发许可覆盖，不在本意图范围）。
        intent.Complete();
        return cameras.Get(id);
    }

    public CameraTransportTelemetry GetTransportTelemetry(string id)
        => cameras.GetTransportTelemetry(id);

    public async Task<byte[]> CapturePreviewJpegAsync(string id, int? maxWidth, int? quality, CancellationToken ct)
    {
        var preview = await cameras.CapturePreviewAsync(id, maxWidth ?? 960, quality ?? 80, ct);
        return preview.Jpeg;
    }

    public async Task<CameraCommissioningSnapshot> ReadCommissioningAsync(string id, CancellationToken ct)
    {
        var profile = await cameras.ReadCommissioningProfileAsync(id, ct);
        return new CameraCommissioningSnapshot(
            id,
            cameras.Get(id).Driver,
            cameras.GetCommissioningCapabilities(id),
            cameras.GetCommissioningProfileHash(id),
            profile);
    }

    public Task<IReadOnlyList<CameraFeatureDescriptor>> ListFeaturesAsync(string id, CancellationToken ct)
        => cameras.ListFeaturesAsync(id, ct);

    public Task<CameraCommissioningApplyResult> ApplyCommissioningAsync(string id, CameraCommissioningProfile request, CancellationToken ct)
    {
        production.EnsureDependencyMutationAllowed("camera", id);
        return cameras.ApplyCommissioningProfileAsync(id, request, ct);
    }

    public async Task<CameraFeatureUpdateResponse> SetFeatureAsync(string id, string key, CameraFeatureValueRequest request, CancellationToken ct)
    {
        validator.ValidateFeatureKey(key);
        production.EnsureDependencyMutationAllowed("camera", id);
        await cameras.SetFeatureAsync(id, key, request.Value, ct);
        return new CameraFeatureUpdateResponse(id, key, request.Value, cameras.GetCommissioningProfileHash(id));
    }

    public Task<IReadOnlyList<CameraFeatureProfileRecord>> ListFeatureProfilesAsync(string? driver, CancellationToken ct)
        => featureProfiles.ListAsync(driver, ct);

    public Task<CameraFeatureProfileRecord> GetFeatureProfileAsync(string id, CancellationToken ct)
        => featureProfiles.GetAsync(id, ct);

    public async Task<CameraFeatureProfileRecord> CaptureFeatureProfileAsync(CameraFeatureProfileCaptureRequest request, CancellationToken ct)
    {
        var camera = cameras.Get(request.CameraId);
        var profile = await cameras.ReadCommissioningProfileAsync(request.CameraId, ct);
        return await featureProfiles.UpsertAsync(request.Id, request.Name, camera.Driver, profile, request.CameraId, ct);
    }

    public Task<CameraFeatureProfileRecord> ImportFeatureProfileAsync(CameraFeatureProfileImportRequest request, CancellationToken ct)
        => featureProfiles.UpsertAsync(request.Id, request.Name, request.Driver, request.Profile, request.SourceCameraId, ct);

    public async Task<CameraFeatureProfileApplyResponse> ApplyFeatureProfileAsync(string profileId, string cameraId, CancellationToken ct)
    {
        production.EnsureDependencyMutationAllowed("camera", cameraId);
        var saved = await featureProfiles.GetAsync(profileId, ct);
        var camera = cameras.Get(cameraId);
        validator.ValidateProfileDriverMatch(profileId, saved.Driver, cameraId, camera.Driver);
        var result = await cameras.ApplyCommissioningProfileAsync(cameraId, saved.Profile, ct);
        return new CameraFeatureProfileApplyResponse(saved, result);
    }

    public Task DeleteFeatureProfileAsync(string id, CancellationToken ct)
        => featureProfiles.DeleteAsync(id, ct);

    public Task<IReadOnlyList<CameraSynchronizationGroup>> ListSyncGroupsAsync(CancellationToken ct)
        => syncService.ListAsync(ct);

    public Task<CameraSynchronizationGroup> GetSyncGroupAsync(string id, CancellationToken ct)
        => syncService.GetAsync(id, ct);

    public Task<CameraSynchronizationGroupStatus> GetSyncGroupStatusAsync(string id, CancellationToken ct)
        => syncService.GetStatusAsync(id, ct);

    public Task<IReadOnlyList<CameraSynchronizationRunRecord>> ListSyncRunsAsync(string? groupId, int? limit, CancellationToken ct)
        => syncService.ListRunsAsync(groupId, limit ?? 50, ct);

    public Task<CameraSynchronizationRunRecord> GetSyncRunAsync(string runId, CancellationToken ct)
        => syncService.GetRunAsync(runId, ct);

    public Task<CameraSynchronizationStatistics> GetSyncStatisticsAsync(string id, int? limit, int? minimumSamples, CancellationToken ct)
        => syncService.GetStatisticsAsync(id, limit ?? 100, minimumSamples ?? 20, ct);

    public Task<CameraSynchronizationPtpDiagnostics> GetSyncPtpDiagnosticsAsync(string id, int? limit, CancellationToken ct)
        => syncService.GetPtpDiagnosticsAsync(id, limit ?? 100, ct);

    public Task<GigENetworkDiagnostics> GetGigeNetworkDiagnosticsAsync(string id, int? limit, CancellationToken ct)
        => gigeNetworkDiagnostics.GetGroupAsync(id, limit ?? 100, ct);

    public Task<CameraSynchronizationCommissioningTest> StartGigeNetworkTestAsync(string id, GigENetworkCommissioningTestRequest request, CancellationToken ct)
        => gigeNetworkDiagnostics.StartNetworkTestAsync(id, request, ct);

    public Task<GigENetworkCommissioningReport> GetGigeNetworkTestReportAsync(string testId, CancellationToken ct)
        => gigeNetworkDiagnostics.GetNetworkTestReportAsync(testId, ct);

    public Task<IReadOnlyList<CameraSynchronizationCommissioningTest>> ListSyncCommissioningTestsAsync(string id, int? limit, CancellationToken ct)
        => syncCommissioning.ListAsync(id, limit ?? 20, ct);

    public Task<CameraSynchronizationCommissioningTest> StartSyncCommissioningTestAsync(string id, CameraSynchronizationCommissioningTestRequest request, CancellationToken ct)
        => syncCommissioning.StartAsync(id, request, ct);

    public Task<CameraSynchronizationCommissioningTest> GetSyncCommissioningTestAsync(string testId, CancellationToken ct)
        => syncCommissioning.GetAsync(testId, ct);

    public Task<CameraSynchronizationCommissioningTest> CancelSyncCommissioningTestAsync(string testId, CancellationToken ct)
        => syncCommissioning.CancelAsync(testId, ct);

    public Task<CameraSynchronizationCommissioningReport> GetSyncCommissioningReportAsync(string testId, CancellationToken ct)
        => syncCommissioning.GetReportAsync(testId, ct);

    public Task<string> GetSyncCommissioningReportHtmlAsync(string testId, CancellationToken ct)
        => syncCommissioning.GetReportHtmlAsync(testId, ct);

    public async Task<object> ValidateSyncGroupAsync(string id, CancellationToken ct)
    {
        var group = await syncService.GetAsync(id, ct);
        await syncService.ValidateOrThrowAsync(group, scheduled: false, ct);
        return new { valid = true, groupId = id };
    }

    public Task<CameraSynchronizationGroup> SaveSyncGroupAsync(string id, CameraSynchronizationGroupRequest request, CancellationToken ct)
    {
        request = request with { Id = id };
        foreach (var cameraId in request.CameraIds)
            production.EnsureDependencyMutationAllowed("camera", cameraId);
        return syncService.SaveAsync(request, ct);
    }

    public async Task DeleteSyncGroupAsync(string id, CancellationToken ct)
    {
        var group = await syncService.GetAsync(id, ct);
        foreach (var cameraId in group.CameraIds)
            production.EnsureDependencyMutationAllowed("camera", cameraId);
        await syncService.DeleteAsync(id, ct);
    }

    public async Task<CameraSynchronizationCaptureResult> TriggerSyncGroupAsync(string id, CameraSynchronizationTriggerRequest request, CancellationToken ct)
    {
        // 请求期硬件租约：立即触发路径在请求内等待成帧，租约覆盖组内全部相机
        using var lease = await AcquireGroupLeaseAsync(id, "trigger", ct);
        // A02：进入所有权环境——真实派发边界据此校验租约代次（失去所有权的旧调用被拒绝）。
        using var commandScope = DeviceCommandOwnership.Enter(lease);
        // N08：组触发是真实物理动作入口——与单相机触发共用同一授权与意图契约（此前只有租约）。
        using var intent = actionAuth.BeginManualIntent("camera.sync.trigger", [], [],
            lease.Resources.Where(x => x.Kind == DeviceLeaseResourceKinds.Camera).Select(x => x.Id).ToArray());
        var result = await syncService.TriggerAsync(id, request with { Scheduled = false }, ct);
        // 立即触发在请求内等待成帧：成帧成功（调用返回）才解除意图。
        intent.Complete();
        return result;
    }

    public async Task<CameraSynchronizationCaptureResult> ScheduleSyncGroupAsync(string id, CameraSynchronizationTriggerRequest request, CancellationToken ct)
    {
        // 调度触发同样在请求内等待目标时刻成帧（lead time 最长 60s），故用同一请求期租约
        using var lease = await AcquireGroupLeaseAsync(id, "schedule", ct);
        // A02：进入所有权环境——真实派发边界据此校验租约代次（失去所有权的旧调用被拒绝）。
        using var commandScope = DeviceCommandOwnership.Enter(lease);
        // N08：调度触发与立即触发同一契约——取消/超时/未成帧都保留意图供核对。
        using var intent = actionAuth.BeginManualIntent("camera.sync.schedule", [], [],
            lease.Resources.Where(x => x.Kind == DeviceLeaseResourceKinds.Camera).Select(x => x.Id).ToArray());
        var result = await syncService.TriggerAsync(id, request with { Scheduled = true }, ct);
        intent.Complete();
        return result;
    }

    public IReadOnlyList<OpticalDebugSessionInfo> ListOpticalSessions()
        => opticalDebugSessions.ListSessions();

    public Task<OpticalDebugSessionInfo> StartOpticalSessionAsync(StartOpticalDebugSessionRequest request, string actor, CancellationToken ct)
        => opticalDebugSessions.StartAsync(request, actor, ct);

    public OpticalDebugSessionInfo GetOpticalSession(string sessionId)
        => opticalDebugSessions.GetSession(sessionId);

    public Task<OpticalTrialOutcome> EvaluateOpticalCandidateAsync(string sessionId, OpticalEvaluateCandidateRequest request, CancellationToken ct)
        => opticalDebugSessions.ApplyAndEvaluateAsync(
            sessionId,
            string.IsNullOrWhiteSpace(request.Stage) ? "Manual" : request.Stage,
            request.Config,
            request.Weights,
            request.TargetRoi,
            request.BackgroundRoi,
            request.DefectObservation,
            ct);

    public Task<OpticalAutoTuneResult> AutoOptimizeOpticalSessionAsync(string sessionId, OpticalAutoTuneRequest request, CancellationToken ct)
        => opticalOptimizer.RunAsync(sessionId, request, ct);

    public Task<OpticalDebugSessionInfo> ConfirmOpticalManualAsync(string sessionId, OpticalManualConfirmRequest request, CancellationToken ct)
        => opticalDebugSessions.ConfirmManualStepAsync(
            sessionId, request.FocusPositionMm, request.PolarizerMode, request.PolarizerAngleDeg, ct);

    public Task<OpticalDebugSessionInfo> RestoreOpticalBaselineAsync(string sessionId, CancellationToken ct)
        => opticalDebugSessions.RestoreBaselineAsync(sessionId, ct);

    public Task<OpticalDebugSessionInfo> CloseOpticalSessionAsync(string sessionId, bool? restoreBaseline, CancellationToken ct)
        => opticalDebugSessions.CloseAsync(sessionId, restoreBaseline ?? false, ct);

    /// <summary>Request-scoped manual lease covering every camera of one synchronization group.</summary>
    private async Task<DeviceLease> AcquireGroupLeaseAsync(string groupId, string operation, CancellationToken ct)
    {
        var group = await syncService.GetAsync(groupId, ct);
        return leases.AcquireManualOrThrow(
            group.CameraIds.Select(cameraId => new DeviceLeaseResource(DeviceLeaseResourceKinds.Camera, cameraId)).ToArray(),
            $"Cannot {operation} camera synchronization group '{groupId}'");
    }
}
