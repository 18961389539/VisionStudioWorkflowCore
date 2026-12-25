using VisionStudio.Api.Contracts;
using VisionStudio.Api.Provenance;
using VisionStudio.Engine;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Api.Modules.Device;

public static class DeviceEndpoints
{
    public static IEndpointRouteBuilder MapDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/device-address-templates", (DeviceApplicationService service) =>
            Results.Ok(service.GetAddressTemplates()))
            .Produces<IReadOnlyList<DeviceAddressTemplate>>();

        app.MapPost("/api/devices/register/modbus-tcp", async (
            ModbusTcpRegistrationRequest request,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.RegisterModbusTcpAsync(request, ct)))
            .Produces<DeviceDescriptor>()
            .RequireEngineer(DeviceAudit.RegisterModbus);

        app.MapPost("/api/devices/register/s7", async (
            S7NetPlusRegistrationRequest request,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.RegisterS7Async(request, ct)))
            .Produces<DeviceDescriptor>()
            .RequireEngineer(DeviceAudit.RegisterS7);

        app.MapGet("/api/device-profiles", async (DeviceApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListProfilesAsync(ct)))
            .Produces<IReadOnlyList<DeviceProfile>>();

        app.MapDelete("/api/devices/{id}", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            await service.DeleteDeviceAsync(id, ct) ? Results.NoContent() : Results.NotFound())
            .RequireEngineer(DeviceAudit.DeleteDevice);

        app.MapPost("/api/devices/{id}/read-all", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ReadAllFreshAsync(id, ct)))
            .Produces<IReadOnlyList<DeviceTagSample>>()
            .RequireAuthorization(DeviceAuthorization.OperatorPolicy);

        app.MapPut("/api/devices/{id}/tags", async (
            string id,
            DeviceBatchWriteRequest request,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.WriteManyTagsAsync(id, request, ct)))
            .Produces<DeviceDescriptor>()
            .RequireEngineer(DeviceAudit.WriteTags);

        app.MapGet("/api/devices", (DeviceApplicationService service) =>
            Results.Ok(service.ListDevices()))
            .Produces<List<DeviceDescriptor>>();

        app.MapGet("/api/devices/{id}", (string id, DeviceApplicationService service) =>
            Results.Ok(service.GetDevice(id)))
            .Produces<DeviceDescriptor>();

        app.MapPost("/api/devices/{id}/connect", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ConnectDeviceAsync(id, ct)))
            .Produces<DeviceDescriptor>()
            .RequireOperator(DeviceAudit.ConnectDevice);

        app.MapPost("/api/devices/{id}/disconnect", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.DisconnectDeviceAsync(id, ct)))
            .Produces<DeviceDescriptor>()
            .RequireOperator(DeviceAudit.DisconnectDevice);

        app.MapPut("/api/devices/{id}/settings", async (
            string id,
            DeviceRuntimeSettings request,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.UpdateDeviceSettingsAsync(id, request, ct)))
            .Produces<DeviceDescriptor>()
            .RequireEngineer(DeviceAudit.UpdateDeviceSettings);

        app.MapGet("/api/devices/{id}/tags/{tagId}", async (
            string id,
            string tagId,
            bool? fresh,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ReadTagAsync(id, tagId, fresh, ct)))
            .Produces<DeviceTagSample>();

        app.MapPut("/api/devices/{id}/tags/{tagId}", async (
            string id,
            string tagId,
            DeviceTagWriteRequest request,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.WriteTagAsync(id, tagId, request, ct)))
            .Produces<DeviceTagSample>()
            .RequireEngineer(DeviceAudit.WriteTag);

        return app;
    }

    public static IEndpointRouteBuilder MapRobotEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/robots", (DeviceApplicationService service) =>
            Results.Ok(service.ListRobots()))
            .Produces<IReadOnlyList<RobotDescriptor>>();

        app.MapPost("/api/robots/{id}/connect", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ConnectRobotAsync(id, ct)))
            .Produces<RobotDescriptor>()
            .RequireOperator(DeviceAudit.ConnectRobot);

        app.MapPost("/api/robots/{id}/disconnect", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.DisconnectRobotAsync(id, ct)))
            .Produces<RobotDescriptor>()
            .RequireOperator(DeviceAudit.DisconnectRobot);

        app.MapPost("/api/robots/{id}/stop", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.StopRobotAsync(id, ct)))
            .Produces<RobotDescriptor>()
            .RequireOperator(DeviceAudit.StopRobot);

        app.MapPost("/api/robots/{id}/reset", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ResetRobotFaultAsync(id, ct)))
            .Produces<RobotDescriptor>()
            .RequireOperator(DeviceAudit.ResetRobot);

        app.MapPut("/api/robots/{id}/settings", async (
            string id,
            RobotRuntimeSettings request,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.UpdateRobotSettingsAsync(id, request, ct)))
            .Produces<RobotDescriptor>()
            .RequireEngineer(DeviceAudit.UpdateRobotSettings);

        app.MapPost("/api/robots/{id}/target", async (
            string id,
            RobotPanelTargetRequest request,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ExecuteRobotTargetAsync(id, request, ct)))
            .RequireEngineer(DeviceAudit.ExecuteRobotTarget);

        app.MapPost("/api/robots/{id}/ack/{commandId:long}", async (
            string id,
            long commandId,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.AcknowledgeRobotCommandAsync(id, commandId, ct)))
            .Produces<RobotDescriptor>()
            .RequireOperator(DeviceAudit.AckRobotCommand);

        app.MapGet("/api/robot-traces", async (
            int? take,
            string? robotId,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ListRobotTracesAsync(take, robotId, ct)))
            .Produces<IReadOnlyList<RobotCommandTraceRecord>>();

        app.MapGet("/api/robot-traces/{traceId}", async (
            string traceId,
            DeviceApplicationService service,
            CancellationToken ct) =>
        {
            var trace = await service.GetRobotTraceAsync(traceId, ct);
            return trace is null ? Results.NotFound() : Results.Ok(trace);
        }).Produces<RobotCommandTraceRecord>();

        app.MapGet("/api/robot-simulators/tcp", (DeviceApplicationService service) =>
            Results.Ok(service.GetTcpRobotSimulatorStatus()));

        return app;
    }

    public static IEndpointRouteBuilder MapLightControllerEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(string.Empty).RequireAuthorization(DeviceAuthorization.EngineerPolicy);

        api.MapGet("/api/lights", async (DeviceApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListLightsAsync(ct)))
            .Produces<IReadOnlyList<LightControllerDescriptor>>();

        api.MapGet("/api/lights/{id}", async (string id, DeviceApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.GetLightAsync(id, ct)))
            .Produces<LightControllerDescriptor>();

        api.MapPost("/api/lights/{id}/connect", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.ConnectLightAsync(id, ct)))
            .Produces<LightControllerDescriptor>()
            .RequireOperator(DeviceAudit.ConnectLight);

        api.MapPost("/api/lights/{id}/disconnect", async (
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.DisconnectLightAsync(id, ct)))
            .Produces<LightControllerDescriptor>()
            .RequireOperator(DeviceAudit.DisconnectLight);

        api.MapPut("/api/lights/{id}/channels", async (
            string id,
            LightChannelsUpdateRequest request,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.UpdateLightChannelsAsync(id, request, ct)))
            .Produces<LightControllerDescriptor>()
            .RequireDeviceEdit(DeviceAudit.UpdateLightChannels);

        api.MapGet("/api/optical/actuators", async (DeviceApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListOpticalActuatorsAsync(ct)));

        return app;
    }

    public static IEndpointRouteBuilder MapHardwareProvenanceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/hardware-provenance", async (DeviceApplicationService service, CancellationToken ct) =>
            Results.Ok(await service.ListHardwareProvenanceAsync(ct)))
            .Produces<IReadOnlyList<HardwareProvenanceSnapshot>>();

        app.MapGet("/api/hardware-provenance/{kind}/{id}", async (
            string kind,
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.CaptureHardwareProvenanceAsync(kind, id, ct)))
            .Produces<HardwareProvenanceSnapshot>();

        app.MapPut("/api/hardware-provenance/{kind}/{id}", async (
            string kind,
            string id,
            HardwareProvenanceDeclaration request,
            DeviceApplicationService service,
            CancellationToken ct) =>
            Results.Ok(await service.UpsertHardwareProvenanceAsync(kind, id, request, ct)))
            .Produces<HardwareProvenanceSnapshot>()
            .RequireEngineer(DeviceAudit.UpdateHardwareProvenance);

        app.MapDelete("/api/hardware-provenance/{kind}/{id}", async (
            string kind,
            string id,
            DeviceApplicationService service,
            CancellationToken ct) =>
            await service.DeleteHardwareProvenanceAsync(kind, id, ct) ? Results.NoContent() : Results.NotFound())
            .RequireEngineer(DeviceAudit.DeleteHardwareProvenance);

        return app;
    }
}
