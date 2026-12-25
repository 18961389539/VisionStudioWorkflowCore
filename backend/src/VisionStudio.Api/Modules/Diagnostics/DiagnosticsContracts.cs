namespace VisionStudio.Api.Modules.Diagnostics;

public sealed record NotificationCredentialSummary(
    string Name, string Kind, string? User, bool HasUrl, bool HasSecret, DateTimeOffset UpdatedAt);

public sealed record NotificationCredentialRequest(
    string Name, string Kind, string? Url, string? User, string? Secret);
