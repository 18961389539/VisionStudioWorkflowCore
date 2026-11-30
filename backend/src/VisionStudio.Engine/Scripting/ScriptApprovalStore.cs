namespace VisionStudio.Engine.Scripting;

/// <summary>
/// Server-side approval of one exact script source hash. This record is never authored by the workflow:
/// the host owns the store, the approver identity and the revocation state.
/// </summary>
public sealed record ScriptApprovalRecord(
    string SourceSha256,
    string ApprovedBy,
    string? Role,
    DateTimeOffset ApprovedAt,
    bool Revoked = false,
    string? RevokedBy = null,
    DateTimeOffset? RevokedAt = null,
    string? Note = null);

public interface IScriptApprovalStore
{
    Task<ScriptApprovalRecord?> FindAsync(string sourceSha256, CancellationToken cancellationToken = default);
}

/// <summary>Secure default: no script is approved unless the host installs a real approval store.</summary>
public sealed class RejectAllScriptApprovalStore : IScriptApprovalStore
{
    public static readonly RejectAllScriptApprovalStore Instance = new();

    public Task<ScriptApprovalRecord?> FindAsync(string sourceSha256, CancellationToken cancellationToken = default)
        => Task.FromResult<ScriptApprovalRecord?>(null);
}

/// <summary>
/// Used only inside the script worker transport. The host node has already verified the server-side
/// approval before the exact source bytes were sent over the authenticated worker pipe.
/// </summary>
public sealed class TransportScriptApprovalStore : IScriptApprovalStore
{
    private readonly string? _expectedSha256;

    public TransportScriptApprovalStore(string? expectedSha256 = null) => _expectedSha256 = expectedSha256;

    public Task<ScriptApprovalRecord?> FindAsync(string sourceSha256, CancellationToken cancellationToken = default)
        => Task.FromResult<ScriptApprovalRecord?>(
            _expectedSha256 is null || string.Equals(_expectedSha256, sourceSha256, StringComparison.OrdinalIgnoreCase)
                ? new ScriptApprovalRecord(sourceSha256, "host-worker-transport", "Transport", DateTimeOffset.UnixEpoch)
                : null);
}
