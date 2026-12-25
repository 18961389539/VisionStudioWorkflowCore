using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Security;

public enum LicenseEnforcementMode
{
    Strict,
    Warning,
    Disabled
}

public sealed class LicenseOptions
{
    public const string SectionName = "License";
    public LicenseEnforcementMode? EnforcementMode { get; set; }
    public string? TrustedThumbprint { get; set; }
    public string? LicenseFilePath { get; set; }
    public int ExpiryWarningDays { get; set; } = 30;
}

public sealed record LicenseAuditLogEntry(
    long Seq,
    string EventType,
    string? LicenseId,
    string Outcome,
    string Actor,
    string Detail,
    string? Target,
    DateTimeOffset CreatedAt);

public sealed record LicenseStatusDto(
    LicenseEnforcementMode EffectiveMode,
    bool Present,
    bool Valid,
    bool Expired,
    bool Revoked,
    bool FingerprintMatched,
    string CurrentFingerprint,
    string? LicenseId,
    string? Customer,
    string? Tier,
    DateTimeOffset? IssuedAt,
    DateTimeOffset? ExpiresAt,
    int? DaysUntilExpiry,
    bool ExpiryWarning,
    IReadOnlyList<string> DeviceFingerprints,
    IReadOnlyList<string> EntitledFeatures,
    IReadOnlyList<string> EntitledNodeTypes,
    IReadOnlyList<string> EntitledPackages,
    int? MaxWorkflowNodes,
    int? MaxConcurrentCameras,
    string? Thumbprint,
    string? Error);

public sealed record LicenseEnforcementCheckResult(
    bool Allowed,
    LicenseEnforcementMode Mode,
    string? Reason);

public sealed class CommercialLicenseService
{
    private readonly SqliteMetadataDatabase _db;
    private readonly IOptionsMonitor<LicenseOptions> _options;
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CommercialLicenseService> _logger;

    public CommercialLicenseService(
        SqliteMetadataDatabase db,
        IOptionsMonitor<LicenseOptions> options,
        IWebHostEnvironment env,
        IConfiguration configuration,
        ILogger<CommercialLicenseService> logger)
    {
        _db = db;
        _options = options;
        _env = env;
        _configuration = configuration;
        _logger = logger;
    }

    public LicenseEnforcementMode EffectiveMode
    {
        get
        {
            var configured = _options.CurrentValue.EnforcementMode;
            if (configured.HasValue) return configured.Value;
            return _env.IsProduction() ? LicenseEnforcementMode.Strict : LicenseEnforcementMode.Warning;
        }
    }

    public DeviceFingerprintInfo GetFingerprint() => DeviceFingerprintService.GetCurrentFingerprint();

    public async Task<LicenseStatusDto> GetCurrentStatusAsync(CancellationToken ct = default)
    {
        var fp = DeviceFingerprintService.GetCurrentFingerprint().Fingerprint;
        var mode = EffectiveMode;
        var opts = _options.CurrentValue;
        var revokedIds = await GetRevokedIdSetAsync(ct);

        CommercialLicenseManifest? manifest = null;
        await using (var conn = await _db.OpenConnectionAsync(ct))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT manifest_json FROM license_records WHERE is_active = 1 ORDER BY imported_at DESC LIMIT 1;";
            var json = await cmd.ExecuteScalarAsync(ct) as string;
            if (!string.IsNullOrWhiteSpace(json))
                manifest = JsonSerializer.Deserialize<CommercialLicenseManifest>(json, CommercialLicenseValidator.JsonOptions);
        }

        if (manifest is null)
        {
            var fallbackPath = ResolveFallbackLicensePath(opts);
            if (!string.IsNullOrWhiteSpace(fallbackPath) && File.Exists(fallbackPath))
            {
                var fileRes = CommercialLicenseValidator.VerifyFile(fallbackPath, opts.TrustedThumbprint, fp, revokedIds);
                return ToDto(mode, fp, fileRes, opts.ExpiryWarningDays);
            }

            return new LicenseStatusDto(
                mode, false, false, false, false, false, fp,
                null, null, null, null, null, null, false,
                [], [], [], [], null, null, null, "No offline license installed.");
        }

        var res = CommercialLicenseValidator.Verify(manifest, opts.TrustedThumbprint, fp, revokedIds);
        return ToDto(mode, fp, res, opts.ExpiryWarningDays);
    }

    public async Task<LicenseStatusDto> VerifyAndAuditAsync(string actor, CancellationToken ct = default)
    {
        var status = await GetCurrentStatusAsync(ct);
        await AppendAuditAsync(
            "license.verify",
            status.LicenseId,
            status.Valid ? "Success" : "Failed",
            actor,
            status.Valid ? $"Verified license '{status.LicenseId}' ({status.Tier})." : (status.Error ?? "License invalid."),
            status.CurrentFingerprint,
            ct);
        return status;
    }

    public async Task<LicenseStatusDto> ImportLicenseAsync(CommercialLicenseManifest manifest, string actor, CancellationToken ct = default)
    {
        var fp = DeviceFingerprintService.GetCurrentFingerprint().Fingerprint;
        var opts = _options.CurrentValue;
        var revokedIds = await GetRevokedIdSetAsync(ct);
        var res = CommercialLicenseValidator.Verify(manifest, opts.TrustedThumbprint, fp, revokedIds);

        if (!res.Valid)
        {
            await AppendAuditAsync(
                "license.import",
                manifest.LicenseId,
                "Rejected",
                actor,
                res.Error ?? "License verification failed.",
                fp,
                ct);
            throw new ApiValidationException(res.Error ?? "Invalid license file.");
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        var id = $"licrec-{Guid.NewGuid().ToString("N")[..12]}";
        var manifestJson = JsonSerializer.Serialize(manifest, CommercialLicenseValidator.JsonOptions);

        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = conn.BeginTransaction();
        await using (var deactivate = conn.CreateCommand())
        {
            deactivate.Transaction = tx;
            deactivate.CommandText = "UPDATE license_records SET is_active = 0 WHERE is_active = 1;";
            await deactivate.ExecuteNonQueryAsync(ct);
        }

        await using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
INSERT INTO license_records(id, license_id, customer, tier, issued_at, expires_at, thumbprint, is_active, manifest_json, imported_at, imported_by)
VALUES($id, $licId, $cust, $tier, $issued, $expires, $thumb, 1, $json, $at, $by);
""";
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$licId", manifest.LicenseId);
            insert.Parameters.AddWithValue("$cust", manifest.Customer);
            insert.Parameters.AddWithValue("$tier", manifest.Tier);
            insert.Parameters.AddWithValue("$issued", manifest.IssuedAt.ToString("O"));
            insert.Parameters.AddWithValue("$expires", manifest.ExpiresAt.ToString("O"));
            insert.Parameters.AddWithValue("$thumb", (object?)res.Thumbprint ?? DBNull.Value);
            insert.Parameters.AddWithValue("$json", manifestJson);
            insert.Parameters.AddWithValue("$at", now);
            insert.Parameters.AddWithValue("$by", actor);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);

        await AppendAuditAsync(
            "license.import",
            manifest.LicenseId,
            "Success",
            actor,
            $"Imported license '{manifest.LicenseId}' for '{manifest.Customer}' (tier={manifest.Tier}, expires={manifest.ExpiresAt:yyyy-MM-dd}).",
            fp,
            ct);

        return ToDto(EffectiveMode, fp, res, opts.ExpiryWarningDays);
    }

    public async Task<CrlVerificationResult> ImportCrlAsync(LicenseRevocationManifest crl, string actor, CancellationToken ct = default)
    {
        var opts = _options.CurrentValue;
        var res = CommercialLicenseValidator.VerifyCrl(crl, opts.TrustedThumbprint);
        if (!res.Valid)
        {
            await AppendAuditAsync("license.crl.import", null, "Rejected", actor, res.Error ?? "CRL invalid.", crl.CrlId, ct);
            throw new ApiValidationException(res.Error ?? "Invalid CRL.");
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = conn.BeginTransaction();
        foreach (var entry in crl.Entries)
        {
            await using var upsert = conn.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = """
INSERT INTO license_revocations(license_id, revoked_at, reason, crl_id, imported_at)
VALUES($licId, $revAt, $reason, $crlId, $impAt)
ON CONFLICT(license_id) DO UPDATE SET
    revoked_at = excluded.revoked_at,
    reason = excluded.reason,
    crl_id = excluded.crl_id,
    imported_at = excluded.imported_at;
""";
            upsert.Parameters.AddWithValue("$licId", entry.LicenseId);
            upsert.Parameters.AddWithValue("$revAt", entry.RevokedAt.ToString("O"));
            upsert.Parameters.AddWithValue("$reason", entry.Reason);
            upsert.Parameters.AddWithValue("$crlId", crl.CrlId);
            upsert.Parameters.AddWithValue("$impAt", now);
            await upsert.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);

        await AppendAuditAsync(
            "license.crl.import",
            null,
            "Success",
            actor,
            $"Imported CRL '{crl.CrlId}' with {crl.Entries.Count} revocation(s).",
            crl.CrlId,
            ct);

        return res;
    }

    public async Task<IReadOnlyList<RevokedLicenseEntry>> ListRevocationsAsync(CancellationToken ct = default)
    {
        var list = new List<RevokedLicenseEntry>();
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT license_id, revoked_at, reason FROM license_revocations ORDER BY revoked_at DESC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new RevokedLicenseEntry(
                reader.GetString(0),
                DateTimeOffset.Parse(reader.GetString(1)),
                reader.GetString(2)));
        }
        return list;
    }

    public async Task<IReadOnlyList<LicenseAuditLogEntry>> QueryAuditAsync(int limit = 100, string? eventType = null, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 500);
        var list = new List<LicenseAuditLogEntry>();
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(eventType))
        {
            cmd.CommandText = "SELECT seq, event_type, license_id, outcome, actor, detail, target, created_at FROM license_audit_logs ORDER BY seq DESC LIMIT $limit;";
        }
        else
        {
            cmd.CommandText = "SELECT seq, event_type, license_id, outcome, actor, detail, target, created_at FROM license_audit_logs WHERE event_type = $evt ORDER BY seq DESC LIMIT $limit;";
            cmd.Parameters.AddWithValue("$evt", eventType.Trim());
        }
        cmd.Parameters.AddWithValue("$limit", clamped);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new LicenseAuditLogEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                DateTimeOffset.Parse(reader.GetString(7))));
        }
        return list;
    }

    public async Task<LicenseEnforcementCheckResult> EnforceFeatureAsync(string featureKey, string actor, CancellationToken ct = default)
    {
        var mode = EffectiveMode;
        if (mode == LicenseEnforcementMode.Disabled)
            return new LicenseEnforcementCheckResult(true, mode, null);

        var status = await GetCurrentStatusAsync(ct);
        var entitled = status.Valid && IsEntitled(status.EntitledFeatures, featureKey);
        if (entitled)
            return new LicenseEnforcementCheckResult(true, mode, null);

        var reason = !status.Present
            ? $"Feature '{featureKey}' requires a valid commercial license."
            : !status.Valid
                ? $"Feature '{featureKey}' blocked: {status.Error}"
                : $"License '{status.LicenseId}' does not entitle feature '{featureKey}'.";

        await AppendAuditAsync(
            "license.feature_check",
            status.LicenseId,
            mode == LicenseEnforcementMode.Strict ? "Denied" : "Warning",
            actor,
            reason,
            featureKey,
            ct);

        if (mode == LicenseEnforcementMode.Strict)
            throw new ApiForbiddenException(reason);

        _logger.LogWarning("License warning: {Reason}", reason);
        return new LicenseEnforcementCheckResult(true, mode, reason);
    }

    public async Task<LicenseEnforcementCheckResult> EnforceWorkflowNodesAsync(
        IEnumerable<string> nodeTypes,
        int nodeCount,
        string actor,
        CancellationToken ct = default)
    {
        var mode = EffectiveMode;
        if (mode == LicenseEnforcementMode.Disabled)
            return new LicenseEnforcementCheckResult(true, mode, null);

        var status = await GetCurrentStatusAsync(ct);
        string? reason = null;

        if (!status.Present || !status.Valid)
        {
            reason = status.Error ?? "No valid commercial license installed.";
        }
        else if (status.MaxWorkflowNodes is { } maxNodes && nodeCount > maxNodes)
        {
            reason = $"Workflow node count ({nodeCount}) exceeds licensed limit ({maxNodes}).";
        }
        else
        {
            var unauthorized = nodeTypes
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(nt => !IsEntitled(status.EntitledNodeTypes, nt))
                .ToArray();
            if (unauthorized.Length > 0)
                reason = $"Node type(s) not entitled by license '{status.LicenseId}': {string.Join(", ", unauthorized)}.";
        }

        if (reason is null)
            return new LicenseEnforcementCheckResult(true, mode, null);

        await AppendAuditAsync(
            "license.node_check",
            status.LicenseId,
            mode == LicenseEnforcementMode.Strict ? "Denied" : "Warning",
            actor,
            reason,
            $"nodes={nodeCount}",
            ct);

        if (mode == LicenseEnforcementMode.Strict)
            throw new ApiForbiddenException(reason);

        _logger.LogWarning("License node warning: {Reason}", reason);
        return new LicenseEnforcementCheckResult(true, mode, reason);
    }

    private async Task AppendAuditAsync(
        string eventType,
        string? licenseId,
        string outcome,
        string actor,
        string detail,
        string? target,
        CancellationToken ct)
    {
        try
        {
            await using var conn = await _db.OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
INSERT INTO license_audit_logs(event_type, license_id, outcome, actor, detail, target, created_at)
VALUES($evt, $licId, $out, $actor, $detail, $target, $at);
""";
            cmd.Parameters.AddWithValue("$evt", eventType);
            cmd.Parameters.AddWithValue("$licId", (object?)licenseId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$out", outcome);
            cmd.Parameters.AddWithValue("$actor", actor);
            cmd.Parameters.AddWithValue("$detail", detail);
            cmd.Parameters.AddWithValue("$target", (object?)target ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist license audit event {EventType}.", eventType);
        }
    }

    private async Task<HashSet<string>> GetRevokedIdSetAsync(CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT license_id FROM license_revocations;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            set.Add(reader.GetString(0));
        return set;
    }

    private string? ResolveFallbackLicensePath(LicenseOptions opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.LicenseFilePath))
            return opts.LicenseFilePath;
        var dataRoot = VisionStudioDataRoot.Resolve(_env.ContentRootPath, _configuration);
        var vlic = Path.Combine(dataRoot, "license.vlic");
        if (File.Exists(vlic)) return vlic;
        var json = Path.Combine(dataRoot, "license.json");
        return File.Exists(json) ? json : null;
    }

    private static bool IsEntitled(IReadOnlyList<string> entitlements, string requested)
    {
        if (entitlements.Count == 0) return false;
        foreach (var item in entitlements)
        {
            if (string.Equals(item, "*", StringComparison.Ordinal)) return true;
            if (item.EndsWith("*", StringComparison.Ordinal))
            {
                var prefix = item[..^1];
                if (requested.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (string.Equals(item, requested, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static LicenseStatusDto ToDto(
        LicenseEnforcementMode mode,
        string fp,
        CommercialLicenseVerificationResult res,
        int expiryWarningDays)
    {
        int? daysUntil = res.ExpiresAt.HasValue
            ? (int)Math.Floor((res.ExpiresAt.Value - DateTimeOffset.UtcNow).TotalDays)
            : null;
        var expiryWarning = res.Valid && daysUntil.HasValue && daysUntil.Value <= expiryWarningDays;

        return new LicenseStatusDto(
            mode,
            res.Present,
            res.Valid,
            res.Expired,
            res.Revoked,
            res.FingerprintMatched,
            fp,
            res.LicenseId,
            res.Customer,
            res.Tier,
            res.IssuedAt,
            res.ExpiresAt,
            daysUntil,
            expiryWarning,
            res.DeviceFingerprints,
            res.EntitledFeatures,
            res.EntitledNodeTypes,
            res.EntitledPackages,
            res.MaxWorkflowNodes,
            res.MaxConcurrentCameras,
            res.Thumbprint,
            res.Error);
    }
}
