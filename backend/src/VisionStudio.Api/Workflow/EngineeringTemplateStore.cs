using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Api;

public sealed record TemplateParameterDefinition(
    string Name,
    string Type,
    JsonElement? DefaultValue = null,
    bool Required = false,
    double? Min = null,
    double? Max = null,
    string? BindingTarget = null,
    string? Description = null);

public sealed record TemplateDeviceSlot(
    string SlotId,
    string DeviceKind,
    string? DefaultDeviceId = null,
    string? ParameterKey = null,
    string? Description = null,
    bool Required = true);

public sealed record TemplateEnvironmentRequirements(
    IReadOnlyList<string>? RequiredPlugins = null,
    IReadOnlyList<string>? RequiredNodeTypes = null,
    IReadOnlyList<string>? RequiredFeatures = null,
    int? MinCameras = null,
    int? MinLights = null,
    int? MinRobots = null);

public sealed record EngineeringTemplateSummary(
    string Id,
    string Name,
    string Description,
    string Category,
    int LatestVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string CreatedBy);

public sealed record EngineeringTemplateVersionDetail(
    string TemplateId,
    int Version,
    string TemplateHash,
    WorkflowDefinition Workflow,
    IReadOnlyList<TemplateParameterDefinition> ParametersSchema,
    IReadOnlyDictionary<string, JsonElement> DefaultParameters,
    IReadOnlyList<TemplateDeviceSlot> DeviceSlots,
    TemplateEnvironmentRequirements EnvironmentRequirements,
    string Note,
    DateTimeOffset CreatedAt,
    string CreatedBy);

public sealed record EngineeringTemplateDetail(
    EngineeringTemplateSummary Summary,
    IReadOnlyList<EngineeringTemplateVersionDetail> Versions);

public sealed record CreateEngineeringTemplateRequest(
    string Id,
    string Name,
    string? Description,
    string? Category,
    WorkflowDefinition Workflow,
    IReadOnlyList<TemplateParameterDefinition>? ParametersSchema = null,
    Dictionary<string, JsonElement>? DefaultParameters = null,
    IReadOnlyList<TemplateDeviceSlot>? DeviceSlots = null,
    TemplateEnvironmentRequirements? EnvironmentRequirements = null,
    string? Note = null);

public sealed record AppendEngineeringTemplateVersionRequest(
    WorkflowDefinition Workflow,
    IReadOnlyList<TemplateParameterDefinition>? ParametersSchema = null,
    Dictionary<string, JsonElement>? DefaultParameters = null,
    IReadOnlyList<TemplateDeviceSlot>? DeviceSlots = null,
    TemplateEnvironmentRequirements? EnvironmentRequirements = null,
    string? Note = null);

public sealed record DeviceOverrideEntry(
    string SlotId,
    string TargetDeviceId,
    Dictionary<string, JsonElement>? ParameterOverrides = null);

public sealed record TemplatePreflightCheckItem(
    string Name,
    bool Passed,
    bool Blocking,
    string Detail);

public sealed record TemplatePreflightResult(
    string TemplateId,
    int Version,
    bool Passed,
    IReadOnlyList<TemplatePreflightCheckItem> Checks);

public sealed record InstantiateEngineeringTemplateRequest(
    string TargetJobId,
    string? TargetJobName = null,
    string StationId = "Station-1",
    Dictionary<string, JsonElement>? Parameters = null,
    IReadOnlyList<DeviceOverrideEntry>? DeviceOverrides = null,
    bool AbortOnPreflightFailure = true,
    string? Note = null);

public sealed record InstantiateEngineeringTemplateResult(
    string SnapshotId,
    string TemplateId,
    int TemplateVersion,
    string JobId,
    int JobVersion,
    string WorkflowHash,
    IReadOnlyDictionary<string, JsonElement> AppliedParameters,
    IReadOnlyList<DeviceOverrideEntry> AppliedDeviceOverrides,
    TemplatePreflightResult Preflight);

public sealed record EngineeringProjectSnapshotInfo(
    string SnapshotId,
    string JobId,
    string? TemplateId,
    int? TemplateVersion,
    string StationId,
    int? PreviousJobVersion,
    int? RestoredJobVersion,
    string Note,
    DateTimeOffset CreatedAt,
    string CreatedBy);

public sealed record TemplateNodeDiffItem(
    string NodeId,
    string ChangeKind,
    string? NodeType,
    string Detail);

public sealed record TemplateDiffResult(
    string SourceLabel,
    string TargetLabel,
    IReadOnlyList<TemplateNodeDiffItem> NodeChanges,
    IReadOnlyList<string> ParameterChanges,
    IReadOnlyList<string> DeviceSlotChanges);

public sealed class EngineeringTemplateStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SqliteMetadataDatabase _db;
    private readonly JobStore _jobs;
    private readonly PluginManager _plugins;
    private readonly CameraManager _cameras;
    private readonly LightControllerManager _lights;
    private readonly RobotManager _robots;
    private readonly CommercialLicenseService _license;

    public EngineeringTemplateStore(
        SqliteMetadataDatabase db,
        JobStore jobs,
        PluginManager plugins,
        CameraManager cameras,
        LightControllerManager lights,
        RobotManager robots,
        CommercialLicenseService license)
    {
        _db = db;
        _jobs = jobs;
        _plugins = plugins;
        _cameras = cameras;
        _lights = lights;
        _robots = robots;
        _license = license;
    }

    public async Task<IReadOnlyList<EngineeringTemplateSummary>> ListAsync(CancellationToken ct = default)
    {
        var list = new List<EngineeringTemplateSummary>();
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, description, category, latest_version, created_at, updated_at, created_by FROM engineering_templates ORDER BY updated_at DESC;";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new EngineeringTemplateSummary(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetInt32(4), DateTimeOffset.Parse(r.GetString(5)), DateTimeOffset.Parse(r.GetString(6)), r.GetString(7)));
        }
        return list;
    }

    public async Task<EngineeringTemplateDetail> GetAsync(string templateId, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        EngineeringTemplateSummary? summary = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name, description, category, latest_version, created_at, updated_at, created_by FROM engineering_templates WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", templateId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                summary = new EngineeringTemplateSummary(
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetInt32(4), DateTimeOffset.Parse(r.GetString(5)), DateTimeOffset.Parse(r.GetString(6)), r.GetString(7));
            }
        }
        if (summary is null)
            throw new ApiNotFoundException($"Engineering template '{templateId}' was not found.");

        var versions = new List<EngineeringTemplateVersionDetail>();
        await using (var vcmd = conn.CreateCommand())
        {
            vcmd.CommandText = """
SELECT template_id, version, template_hash, workflow_json, parameters_schema_json, default_parameters_json,
       device_slots_json, environment_requirements_json, note, created_at, created_by
FROM engineering_template_versions
WHERE template_id = $id
ORDER BY version DESC;
""";
            vcmd.Parameters.AddWithValue("$id", templateId);
            await using var r = await vcmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                versions.Add(ReadVersion(r));
        }

        return new EngineeringTemplateDetail(summary, versions);
    }

    public async Task<EngineeringTemplateVersionDetail> GetVersionAsync(string templateId, int version, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
SELECT template_id, version, template_hash, workflow_json, parameters_schema_json, default_parameters_json,
       device_slots_json, environment_requirements_json, note, created_at, created_by
FROM engineering_template_versions
WHERE template_id = $id AND version = $ver;
""";
        cmd.Parameters.AddWithValue("$id", templateId);
        cmd.Parameters.AddWithValue("$ver", version);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            throw new ApiNotFoundException($"Engineering template '{templateId}' v{version} was not found.");
        return ReadVersion(r);
    }

    public async Task<EngineeringTemplateDetail> CreateAsync(CreateEngineeringTemplateRequest request, string actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Id) || string.IsNullOrWhiteSpace(request.Name))
            throw new ApiValidationException("Template Id and Name are required.");

        await _license.EnforceFeatureAsync("engineering_templates", actor, ct);

        var id = request.Id.Trim();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var schema = request.ParametersSchema ?? [];
        var defaults = request.DefaultParameters ?? new Dictionary<string, JsonElement>();
        var slots = request.DeviceSlots ?? [];
        var envReq = request.EnvironmentRequirements ?? new TemplateEnvironmentRequirements();
        ValidateParameters(schema, defaults);

        var templateHash = ComputeTemplateHash(request.Workflow, schema, defaults, slots, envReq);

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = conn.BeginTransaction();

        await using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(1) FROM engineering_templates WHERE id = $id;";
            check.Parameters.AddWithValue("$id", id);
            if (Convert.ToInt32(await check.ExecuteScalarAsync(ct)) > 0)
                throw new ApiConflictException($"Engineering template '{id}' already exists.");
        }

        await using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
INSERT INTO engineering_templates(id, name, description, category, latest_version, created_at, updated_at, created_by)
VALUES($id, $name, $desc, $cat, 1, $now, $now, $by);
""";
            ins.Parameters.AddWithValue("$id", id);
            ins.Parameters.AddWithValue("$name", request.Name.Trim());
            ins.Parameters.AddWithValue("$desc", request.Description?.Trim() ?? string.Empty);
            ins.Parameters.AddWithValue("$cat", string.IsNullOrWhiteSpace(request.Category) ? "General" : request.Category.Trim());
            ins.Parameters.AddWithValue("$now", now);
            ins.Parameters.AddWithValue("$by", actor);
            await ins.ExecuteNonQueryAsync(ct);
        }

        await InsertVersionAsync(conn, tx, id, 1, templateHash, request.Workflow, schema, defaults, slots, envReq, request.Note ?? "Initial template version", now, actor, ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    public async Task<EngineeringTemplateVersionDetail> AppendVersionAsync(
        string templateId,
        AppendEngineeringTemplateVersionRequest request,
        string actor,
        CancellationToken ct = default)
    {
        await _license.EnforceFeatureAsync("engineering_templates", actor, ct);
        var schema = request.ParametersSchema ?? [];
        var defaults = request.DefaultParameters ?? new Dictionary<string, JsonElement>();
        var slots = request.DeviceSlots ?? [];
        var envReq = request.EnvironmentRequirements ?? new TemplateEnvironmentRequirements();
        ValidateParameters(schema, defaults);

        var now = DateTimeOffset.UtcNow.ToString("O");
        var templateHash = ComputeTemplateHash(request.Workflow, schema, defaults, slots, envReq);

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = conn.BeginTransaction();
        int nextVer;
        await using (var getVer = conn.CreateCommand())
        {
            getVer.Transaction = tx;
            getVer.CommandText = "SELECT latest_version FROM engineering_templates WHERE id = $id;";
            getVer.Parameters.AddWithValue("$id", templateId);
            var obj = await getVer.ExecuteScalarAsync(ct);
            if (obj is null || obj == DBNull.Value)
                throw new ApiNotFoundException($"Engineering template '{templateId}' was not found.");
            nextVer = Convert.ToInt32(obj) + 1;
        }

        await using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE engineering_templates SET latest_version = $ver, updated_at = $now WHERE id = $id;";
            upd.Parameters.AddWithValue("$ver", nextVer);
            upd.Parameters.AddWithValue("$now", now);
            upd.Parameters.AddWithValue("$id", templateId);
            await upd.ExecuteNonQueryAsync(ct);
        }

        await InsertVersionAsync(conn, tx, templateId, nextVer, templateHash, request.Workflow, schema, defaults, slots, envReq, request.Note ?? $"Template v{nextVer}", now, actor, ct);
        await tx.CommitAsync(ct);
        return await GetVersionAsync(templateId, nextVer, ct);
    }

    public async Task<TemplatePreflightResult> PreflightAsync(
        string templateId,
        int version,
        IReadOnlyList<DeviceOverrideEntry>? deviceOverrides = null,
        CancellationToken ct = default)
    {
        var ver = await GetVersionAsync(templateId, version, ct);
        var checks = new List<TemplatePreflightCheckItem>();

        // 1) License check
        var lic = await _license.GetCurrentStatusAsync(ct);
        var licMode = lic.EffectiveMode;
        var licOk = licMode == LicenseEnforcementMode.Disabled || lic.Valid;
        checks.Add(new TemplatePreflightCheckItem(
            "CommercialLicense",
            licOk,
            licMode == LicenseEnforcementMode.Strict,
            lic.Valid ? $"Licensed to {lic.Customer} ({lic.Tier})." : (lic.Error ?? "No valid license.")));

        // 2) Required plugins
        var loadedPlugins = _plugins.Plugins.Where(p => p.Enabled).Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var reqPlugin in ver.EnvironmentRequirements.RequiredPlugins ?? [])
        {
            var ok = loadedPlugins.Contains(reqPlugin);
            checks.Add(new TemplatePreflightCheckItem($"Plugin:{reqPlugin}", ok, true, ok ? "Plugin enabled." : $"Required plugin '{reqPlugin}' is not loaded/enabled."));
        }

        // 3) Camera / Light / Robot counts
        var cams = _cameras.List();
        var lights = await _lights.ListAsync(ct);
        var robots = _robots.List();
        if (ver.EnvironmentRequirements.MinCameras is { } minCams)
            checks.Add(new TemplatePreflightCheckItem("CameraCount", cams.Count >= minCams, true, $"Available cameras={cams.Count}, required>={minCams}."));
        if (ver.EnvironmentRequirements.MinLights is { } minLights)
            checks.Add(new TemplatePreflightCheckItem("LightCount", lights.Count >= minLights, true, $"Available lights={lights.Count}, required>={minLights}."));
        if (ver.EnvironmentRequirements.MinRobots is { } minRobots)
            checks.Add(new TemplatePreflightCheckItem("RobotCount", robots.Count >= minRobots, true, $"Available robots={robots.Count}, required>={minRobots}."));

        // 4) Required device slots
        var overrideMap = (deviceOverrides ?? []).ToDictionary(x => x.SlotId, StringComparer.OrdinalIgnoreCase);
        foreach (var slot in ver.DeviceSlots.Where(s => s.Required))
        {
            var targetId = overrideMap.TryGetValue(slot.SlotId, out var ov) ? ov.TargetDeviceId : slot.DefaultDeviceId;
            var hasTarget = !string.IsNullOrWhiteSpace(targetId);
            checks.Add(new TemplatePreflightCheckItem(
                $"DeviceSlot:{slot.SlotId}",
                hasTarget,
                true,
                hasTarget ? $"Mapped {slot.DeviceKind} slot '{slot.SlotId}' -> '{targetId}'." : $"Required device slot '{slot.SlotId}' ({slot.DeviceKind}) has no target mapping."));
        }

        var passed = checks.Where(c => c.Blocking).All(c => c.Passed);
        return new TemplatePreflightResult(templateId, version, passed, checks);
    }

    public async Task<InstantiateEngineeringTemplateResult> InstantiateAsync(
        string templateId,
        int version,
        InstantiateEngineeringTemplateRequest request,
        string actor,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.TargetJobId))
            throw new ApiValidationException("TargetJobId is required.");

        await _license.EnforceFeatureAsync("engineering_templates", actor, ct);
        var ver = await GetVersionAsync(templateId, version, ct);
        var preflight = await PreflightAsync(templateId, version, request.DeviceOverrides, ct);
        if (request.AbortOnPreflightFailure && !preflight.Passed)
        {
            var failed = string.Join("; ", preflight.Checks.Where(c => c.Blocking && !c.Passed).Select(c => c.Detail));
            throw new ApiValidationException($"Environment preflight failed: {failed}");
        }

        var mergedParams = new Dictionary<string, JsonElement>(ver.DefaultParameters, StringComparer.Ordinal);
        if (request.Parameters is not null)
        {
            foreach (var (k, v) in request.Parameters)
                mergedParams[k] = v;
        }
        ValidateParameters(ver.ParametersSchema, mergedParams);

        var overrides = request.DeviceOverrides ?? [];
        var effectiveWorkflow = ApplyParametersAndOverrides(ver.Workflow, ver.ParametersSchema, mergedParams, ver.DeviceSlots, overrides);

        await _license.EnforceWorkflowNodesAsync(
            effectiveWorkflow.Nodes.Select(n => n.Type),
            effectiveWorkflow.Nodes.Count,
            actor,
            ct);

        var existingJob = await _jobs.GetAsync(request.TargetJobId.Trim(), ct);
        int? previousJobVer = existingJob?.LatestVersion;
        WorkflowDefinition snapshotWorkflow = effectiveWorkflow;
        if (existingJob is not null && previousJobVer.HasValue)
        {
            var prevSnap = await _jobs.GetVersionAsync(existingJob.Id, previousJobVer.Value, ct);
            if (prevSnap is not null)
                snapshotWorkflow = prevSnap.Workflow;
        }

        var snapshotId = $"snap-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var note = request.Note ?? $"Instantiated from template '{templateId}' v{version} for station '{request.StationId}'";

        JobVersionSnapshot jobSnap;
        if (existingJob is null)
        {
            var created = await _jobs.CreateAsync(new CreateJobRequest(
                Id: request.TargetJobId.Trim(),
                Name: string.IsNullOrWhiteSpace(request.TargetJobName) ? $"{templateId} ({request.StationId})" : request.TargetJobName.Trim(),
                Description: $"Instantiated from engineering template {templateId} v{version}",
                Workflow: effectiveWorkflow,
                Note: note), ct);
            jobSnap = (await _jobs.GetVersionAsync(created.Id, created.LatestVersion, ct))!;
        }
        else
        {
            jobSnap = await _jobs.AddVersionAsync(existingJob.Id, new SaveJobVersionRequest(effectiveWorkflow, note), ct);
        }

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var ins = conn.CreateCommand();
        ins.CommandText = """
INSERT INTO engineering_project_snapshots(
    snapshot_id, job_id, template_id, template_version, station_id, previous_job_version, restored_job_version,
    workflow_json, parameter_values_json, device_overrides_json, note, created_at, created_by)
VALUES($sid, $jid, $tid, $tver, $station, $prev, NULL, $wf, $pvals, $devs, $note, $at, $by);
""";
        ins.Parameters.AddWithValue("$sid", snapshotId);
        ins.Parameters.AddWithValue("$jid", jobSnap.JobId);
        ins.Parameters.AddWithValue("$tid", templateId);
        ins.Parameters.AddWithValue("$tver", version);
        ins.Parameters.AddWithValue("$station", request.StationId);
        ins.Parameters.AddWithValue("$prev", (object?)previousJobVer ?? DBNull.Value);
        ins.Parameters.AddWithValue("$wf", JsonSerializer.Serialize(snapshotWorkflow, Json));
        ins.Parameters.AddWithValue("$pvals", JsonSerializer.Serialize(mergedParams, Json));
        ins.Parameters.AddWithValue("$devs", JsonSerializer.Serialize(overrides, Json));
        ins.Parameters.AddWithValue("$note", note);
        ins.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        ins.Parameters.AddWithValue("$by", actor);
        await ins.ExecuteNonQueryAsync(ct);

        return new InstantiateEngineeringTemplateResult(
            snapshotId, templateId, version, jobSnap.JobId, jobSnap.Version, jobSnap.WorkflowHash,
            mergedParams, overrides, preflight);
    }

    public async Task<IReadOnlyList<EngineeringProjectSnapshotInfo>> ListProjectSnapshotsAsync(string jobId, CancellationToken ct = default)
    {
        var list = new List<EngineeringProjectSnapshotInfo>();
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
SELECT snapshot_id, job_id, template_id, template_version, station_id, previous_job_version, restored_job_version, note, created_at, created_by
FROM engineering_project_snapshots
WHERE job_id = $jid
ORDER BY created_at DESC;
""";
        cmd.Parameters.AddWithValue("$jid", jobId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new EngineeringProjectSnapshotInfo(
                r.GetString(0), r.GetString(1),
                r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetInt32(3),
                r.GetString(4),
                r.IsDBNull(5) ? null : r.GetInt32(5),
                r.IsDBNull(6) ? null : r.GetInt32(6),
                r.GetString(7),
                DateTimeOffset.Parse(r.GetString(8)),
                r.GetString(9)));
        }
        return list;
    }

    public async Task<JobVersionSnapshot> RollbackProjectAsync(string jobId, string snapshotId, string actor, CancellationToken ct = default)
    {
        WorkflowDefinition? snapWf = null;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT workflow_json FROM engineering_project_snapshots WHERE snapshot_id = $sid AND job_id = $jid;";
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            cmd.Parameters.AddWithValue("$jid", jobId);
            var wfJson = await cmd.ExecuteScalarAsync(ct) as string;
            if (string.IsNullOrWhiteSpace(wfJson))
                throw new ApiNotFoundException($"Project snapshot '{snapshotId}' for job '{jobId}' was not found.");
            snapWf = JsonSerializer.Deserialize<WorkflowDefinition>(wfJson, Json);
        }

        if (snapWf is null)
            throw new ApiValidationException($"Snapshot '{snapshotId}' workflow payload is empty.");

        var restored = await _jobs.AddVersionAsync(
            jobId,
            new SaveJobVersionRequest(snapWf, $"Rollback to snapshot '{snapshotId}' by {actor}"),
            ct);

        await using (var conn = await _db.OpenConnectionAsync(ct))
        {
            await using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE engineering_project_snapshots SET restored_job_version = $ver WHERE snapshot_id = $sid;";
            upd.Parameters.AddWithValue("$ver", restored.Version);
            upd.Parameters.AddWithValue("$sid", snapshotId);
            await upd.ExecuteNonQueryAsync(ct);
        }

        return restored;
    }

    public async Task<TemplateDiffResult> DiffVersionsAsync(string templateId, int fromVersion, int toVersion, CancellationToken ct = default)
    {
        var from = await GetVersionAsync(templateId, fromVersion, ct);
        var to = await GetVersionAsync(templateId, toVersion, ct);

        var nodeChanges = DiffWorkflowNodes(from.Workflow, to.Workflow);
        var paramChanges = new List<string>();
        var fromParams = from.ParametersSchema.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var toParams = to.ParametersSchema.ToDictionary(p => p.Name, StringComparer.Ordinal);

        foreach (var k in toParams.Keys.Except(fromParams.Keys, StringComparer.Ordinal))
            paramChanges.Add($"Added parameter '{k}' ({toParams[k].Type})");
        foreach (var k in fromParams.Keys.Except(toParams.Keys, StringComparer.Ordinal))
            paramChanges.Add($"Removed parameter '{k}'");
        foreach (var k in fromParams.Keys.Intersect(toParams.Keys, StringComparer.Ordinal))
        {
            if (!string.Equals(JsonSerializer.Serialize(fromParams[k], Json), JsonSerializer.Serialize(toParams[k], Json), StringComparison.Ordinal))
                paramChanges.Add($"Modified parameter '{k}'");
        }

        var slotChanges = new List<string>();
        var fromSlots = from.DeviceSlots.ToDictionary(s => s.SlotId, StringComparer.Ordinal);
        var toSlots = to.DeviceSlots.ToDictionary(s => s.SlotId, StringComparer.Ordinal);
        foreach (var k in toSlots.Keys.Except(fromSlots.Keys, StringComparer.Ordinal))
            slotChanges.Add($"Added device slot '{k}' ({toSlots[k].DeviceKind})");
        foreach (var k in fromSlots.Keys.Except(toSlots.Keys, StringComparer.Ordinal))
            slotChanges.Add($"Removed device slot '{k}'");
        foreach (var k in fromSlots.Keys.Intersect(toSlots.Keys, StringComparer.Ordinal))
        {
            if (!string.Equals(JsonSerializer.Serialize(fromSlots[k], Json), JsonSerializer.Serialize(toSlots[k], Json), StringComparison.Ordinal))
                slotChanges.Add($"Modified device slot '{k}'");
        }

        return new TemplateDiffResult($"{templateId}@v{fromVersion}", $"{templateId}@v{toVersion}", nodeChanges, paramChanges, slotChanges);
    }

    public async Task<TemplateDiffResult> DiffAgainstProjectAsync(string templateId, int version, string jobId, int? jobVersion, CancellationToken ct = default)
    {
        var tmpl = await GetVersionAsync(templateId, version, ct);
        var job = await _jobs.GetAsync(jobId, ct) ?? throw new ApiNotFoundException($"Job '{jobId}' not found.");
        var targetVer = jobVersion ?? job.LatestVersion;
        var snap = await _jobs.GetVersionAsync(jobId, targetVer, ct) ?? throw new ApiNotFoundException($"Job '{jobId}' v{targetVer} not found.");
        var nodeChanges = DiffWorkflowNodes(tmpl.Workflow, snap.Workflow);
        return new TemplateDiffResult($"{templateId}@v{version}", $"{jobId}@v{targetVer}", nodeChanges, [], []);
    }

    private static List<TemplateNodeDiffItem> DiffWorkflowNodes(WorkflowDefinition from, WorkflowDefinition to)
    {
        var changes = new List<TemplateNodeDiffItem>();
        var fromNodes = from.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var toNodes = to.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);

        foreach (var id in toNodes.Keys.Except(fromNodes.Keys, StringComparer.Ordinal))
            changes.Add(new TemplateNodeDiffItem(id, "Added", toNodes[id].Type, $"Added node '{toNodes[id].Name}' ({toNodes[id].Type})"));
        foreach (var id in fromNodes.Keys.Except(toNodes.Keys, StringComparer.Ordinal))
            changes.Add(new TemplateNodeDiffItem(id, "Removed", fromNodes[id].Type, $"Removed node '{fromNodes[id].Name}' ({fromNodes[id].Type})"));
        foreach (var id in fromNodes.Keys.Intersect(toNodes.Keys, StringComparer.Ordinal))
        {
            var a = JsonSerializer.Serialize(fromNodes[id], Json);
            var b = JsonSerializer.Serialize(toNodes[id], Json);
            if (!string.Equals(a, b, StringComparison.Ordinal))
                changes.Add(new TemplateNodeDiffItem(id, "Modified", toNodes[id].Type, $"Node '{toNodes[id].Name}' configuration changed"));
        }
        return changes;
    }

    private static WorkflowDefinition ApplyParametersAndOverrides(
        WorkflowDefinition baseWorkflow,
        IReadOnlyList<TemplateParameterDefinition> schema,
        IReadOnlyDictionary<string, JsonElement> values,
        IReadOnlyList<TemplateDeviceSlot> slots,
        IReadOnlyList<DeviceOverrideEntry> overrides)
    {
        var nodes = baseWorkflow.Nodes.Select(n => n with
        {
            Parameters = n.Parameters is null
                ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(n.Parameters, StringComparer.Ordinal)
        }).ToDictionary(n => n.Id, StringComparer.Ordinal);

        var schemaByName = schema.ToDictionary(s => s.Name, StringComparer.Ordinal);
        foreach (var (paramName, val) in values)
        {
            if (schemaByName.TryGetValue(paramName, out var def) && !string.IsNullOrWhiteSpace(def.BindingTarget))
            {
                ApplyBinding(nodes, def.BindingTarget!, val);
            }
            else if (paramName.Contains('.', StringComparison.Ordinal))
            {
                ApplyBinding(nodes, paramName, val);
            }
        }

        var slotMap = slots.ToDictionary(s => s.SlotId, StringComparer.OrdinalIgnoreCase);
        foreach (var ov in overrides)
        {
            if (!slotMap.TryGetValue(ov.SlotId, out var slot)) continue;
            var paramKey = slot.ParameterKey ?? (slot.DeviceKind.ToLowerInvariant() switch
            {
                "camera" => "cameraId",
                "light" => "lightId",
                "robot" => "robotId",
                _ => "deviceId"
            });

            foreach (var node in nodes.Values)
            {
                if (node.Parameters is null) continue;
                if (node.Parameters.TryGetValue(paramKey, out var cur) &&
                    cur.ValueKind == JsonValueKind.String &&
                    (string.Equals(cur.GetString(), slot.SlotId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(cur.GetString(), slot.DefaultDeviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    node.Parameters[paramKey] = JsonSerializer.SerializeToElement(ov.TargetDeviceId, Json);
                    if (ov.ParameterOverrides is not null)
                    {
                        foreach (var (ok, ovVal) in ov.ParameterOverrides)
                            node.Parameters[ok] = ovVal;
                    }
                }
            }
        }

        return baseWorkflow with { Nodes = nodes.Values.ToArray() };
    }

    private static void ApplyBinding(Dictionary<string, NodeDefinition> nodes, string bindingTarget, JsonElement value)
    {
        var dot = bindingTarget.IndexOf('.');
        if (dot <= 0 || dot == bindingTarget.Length - 1) return;
        var nodeId = bindingTarget[..dot];
        var paramName = bindingTarget[(dot + 1)..];
        if (nodes.TryGetValue(nodeId, out var node) && node.Parameters is not null)
            node.Parameters[paramName] = value;
    }

    private static void ValidateParameters(
        IReadOnlyList<TemplateParameterDefinition> schema,
        IReadOnlyDictionary<string, JsonElement> values)
    {
        foreach (var def in schema)
        {
            var hasVal = values.TryGetValue(def.Name, out var val) && val.ValueKind != JsonValueKind.Null && val.ValueKind != JsonValueKind.Undefined;
            if (!hasVal && def.DefaultValue.HasValue && def.DefaultValue.Value.ValueKind != JsonValueKind.Null)
            {
                val = def.DefaultValue.Value;
                hasVal = true;
            }
            if (def.Required && !hasVal)
                throw new ApiValidationException($"Template parameter '{def.Name}' is required.");
            if (hasVal && (def.Min.HasValue || def.Max.HasValue) && val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out var num))
            {
                if (def.Min.HasValue && num < def.Min.Value)
                    throw new ApiValidationException($"Template parameter '{def.Name}' value {num} is below min {def.Min.Value}.");
                if (def.Max.HasValue && num > def.Max.Value)
                    throw new ApiValidationException($"Template parameter '{def.Name}' value {num} exceeds max {def.Max.Value}.");
            }
        }
    }

    private static string ComputeTemplateHash(
        WorkflowDefinition workflow,
        IReadOnlyList<TemplateParameterDefinition> schema,
        IReadOnlyDictionary<string, JsonElement> defaults,
        IReadOnlyList<TemplateDeviceSlot> slots,
        TemplateEnvironmentRequirements envReq)
    {
        var payload = JsonSerializer.Serialize(new { workflow, schema, defaults, slots, envReq }, Json);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static async Task InsertVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string templateId,
        int version,
        string templateHash,
        WorkflowDefinition workflow,
        IReadOnlyList<TemplateParameterDefinition> schema,
        IReadOnlyDictionary<string, JsonElement> defaults,
        IReadOnlyList<TemplateDeviceSlot> slots,
        TemplateEnvironmentRequirements envReq,
        string note,
        string createdAt,
        string createdBy,
        CancellationToken ct)
    {
        await using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
INSERT INTO engineering_template_versions(
    template_id, version, template_hash, workflow_json, parameters_schema_json, default_parameters_json,
    device_slots_json, environment_requirements_json, note, created_at, created_by)
VALUES($tid, $ver, $hash, $wf, $schema, $defaults, $slots, $env, $note, $at, $by);
""";
        ins.Parameters.AddWithValue("$tid", templateId);
        ins.Parameters.AddWithValue("$ver", version);
        ins.Parameters.AddWithValue("$hash", templateHash);
        ins.Parameters.AddWithValue("$wf", JsonSerializer.Serialize(workflow, Json));
        ins.Parameters.AddWithValue("$schema", JsonSerializer.Serialize(schema, Json));
        ins.Parameters.AddWithValue("$defaults", JsonSerializer.Serialize(defaults, Json));
        ins.Parameters.AddWithValue("$slots", JsonSerializer.Serialize(slots, Json));
        ins.Parameters.AddWithValue("$env", JsonSerializer.Serialize(envReq, Json));
        ins.Parameters.AddWithValue("$note", note);
        ins.Parameters.AddWithValue("$at", createdAt);
        ins.Parameters.AddWithValue("$by", createdBy);
        await ins.ExecuteNonQueryAsync(ct);
    }

    private static EngineeringTemplateVersionDetail ReadVersion(SqliteDataReader r) => new(
        TemplateId: r.GetString(0),
        Version: r.GetInt32(1),
        TemplateHash: r.GetString(2),
        Workflow: JsonSerializer.Deserialize<WorkflowDefinition>(r.GetString(3), Json)!,
        ParametersSchema: JsonSerializer.Deserialize<List<TemplateParameterDefinition>>(r.GetString(4), Json) ?? [],
        DefaultParameters: JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r.GetString(5), Json) ?? new(),
        DeviceSlots: JsonSerializer.Deserialize<List<TemplateDeviceSlot>>(r.GetString(6), Json) ?? [],
        EnvironmentRequirements: JsonSerializer.Deserialize<TemplateEnvironmentRequirements>(r.GetString(7), Json) ?? new(),
        Note: r.GetString(8),
        CreatedAt: DateTimeOffset.Parse(r.GetString(9)),
        CreatedBy: r.GetString(10));
}
