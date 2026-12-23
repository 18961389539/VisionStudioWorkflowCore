using VisionStudio.Api.Security;
using VisionStudio.Engine;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Endpoints;

public sealed record LightChannelsUpdateRequest(IReadOnlyList<LightChannelState> Channels);

public static class LightControllerEndpoints
{
    public static IEndpointRouteBuilder MapLightControllerEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(string.Empty).RequireAuthorization(SecurityPolicies.Engineer);

        api.MapGet("/api/lights", async (LightControllerManager lights, CancellationToken ct) =>
            Results.Ok(await lights.ListAsync(ct)))
            .Produces<IReadOnlyList<LightControllerDescriptor>>();

        api.MapGet("/api/lights/{id}", async (string id, LightControllerManager lights, CancellationToken ct) =>
            Results.Ok(await lights.GetAsync(id, ct)))
            .Produces<LightControllerDescriptor>();

        api.MapPost("/api/lights/{id}/connect", async (string id, LightControllerManager lights, CancellationToken ct) =>
        {
            await lights.ConnectAsync(id, ct);
            return Results.Ok(await lights.GetAsync(id, ct));
        }).Produces<LightControllerDescriptor>().RequireOperator("light.connect", "device");

        api.MapPost("/api/lights/{id}/disconnect", async (string id, LightControllerManager lights, CancellationToken ct) =>
        {
            await lights.DisconnectAsync(id, ct);
            return Results.Ok(await lights.GetAsync(id, ct));
        }).Produces<LightControllerDescriptor>().RequireOperator("light.disconnect", "device");

        api.MapPut("/api/lights/{id}/channels", async (
            string id,
            LightChannelsUpdateRequest request,
            LightControllerManager lights,
            ProductionRuntimeService production,
            DeviceLeaseRegistry leases,
            DeviceActionAuthorizationService auth,
            CancellationToken ct) =>
        {
            production.EnsureDependencyMutationAllowed("device", id);
            using var lease = leases.AcquireManualOrThrow(DeviceLeaseResourceKinds.Device, id, $"Update light controller '{id}' channels");
            using var commandScope = DeviceCommandOwnership.Enter(lease);
            using var intent = auth.BeginManualIntent("light.channels.update", [id], []);
            try
            {
                await lights.ApplyChannelsAsync(id, request.Channels, ct);
                intent.Complete();
                return Results.Ok(await lights.GetAsync(id, ct));
            }
            catch (Exception ex)
            {
                intent.MarkUnknown($"light channel update failed: {ex.Message}");
                throw;
            }
        }).Produces<LightControllerDescriptor>().RequireDeviceEdit("light.channels.update", "device");

        api.MapGet("/api/optical/actuators", async (OpticalActuatorRegistry actuators, CancellationToken ct) =>
        {
            var focus = await actuators.ListFocusAsync(ct);
            var polarizers = await actuators.ListPolarizersAsync(ct);
            return Results.Ok(new { focus, polarizers });
        });

        return app;
    }
}
