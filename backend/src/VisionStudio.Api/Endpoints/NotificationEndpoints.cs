using VisionStudio.Api.Security;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api.Endpoints;

public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/notifications/credentials", async (FileNotificationCredentialStore store, CancellationToken ct) =>
                Results.Ok((await store.ListAsync(ct)).Select(ToSummary).ToArray()))
            .Produces<IReadOnlyList<NotificationCredentialSummary>>()
            .RequireEngineer("notification.credentials.read", "notification");

        app.MapPost("/api/notifications/credentials", async (NotificationCredentialRequest request,
                FileNotificationCredentialStore store, CancellationToken ct) =>
            {
                var credential = await store.UpsertAsync(request.Name, request.Kind, request.Url, request.User, request.Secret, ct);
                return Results.Ok(ToSummary(credential));
            })
            .Produces<NotificationCredentialSummary>()
            .RequireAdministrator("notification.credentials.write", "notification");

        app.MapDelete("/api/notifications/credentials/{name}", async (string name,
                FileNotificationCredentialStore store, CancellationToken ct) =>
                await store.DeleteAsync(name, ct) ? Results.NoContent() : Results.NotFound())
            .Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status404NotFound)
            .RequireAdministrator("notification.credentials.delete", "notification");

        return app;
    }

    private static NotificationCredentialSummary ToSummary(NotificationCredential credential)
        => new(credential.Name, credential.Kind, credential.User,
            HasUrl: !string.IsNullOrEmpty(credential.Url), HasSecret: !string.IsNullOrEmpty(credential.Secret),
            credential.UpdatedAt);
}

/// <summary>Read model: deliberately omits the URL (webhook tokens) and the secret.</summary>
public sealed record NotificationCredentialSummary(
    string Name, string Kind, string? User, bool HasUrl, bool HasSecret, DateTimeOffset UpdatedAt);

/// <summary>Write model. Secret is accepted on write only and never echoed.</summary>
public sealed record NotificationCredentialRequest(string Name, string Kind, string? Url, string? User, string? Secret);
