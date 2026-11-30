namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Host-owned notification credential (2026-11-29). A recipe stores only the credential name;
/// the URL/token or SMTP password never appears in the workflow document, its exports or API reads.
/// </summary>
public sealed record NotificationCredential(
    string Name,
    string Kind,
    string? Url,
    string? User,
    string? Secret,
    DateTimeOffset UpdatedAt);

/// <summary>Resolves a server-side notification credential by name. Implementations must fail closed.</summary>
public interface INotificationCredentialStore
{
    Task<NotificationCredential?> FindAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>Default store for hosts/tests that have no credential storage: every lookup is a miss.</summary>
public sealed class RejectAllNotificationCredentialStore : INotificationCredentialStore
{
    public static readonly RejectAllNotificationCredentialStore Instance = new();

    public Task<NotificationCredential?> FindAsync(string name, CancellationToken cancellationToken = default)
        => Task.FromResult<NotificationCredential?>(null);
}
