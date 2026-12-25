namespace VisionStudio.Api.Modules.Station;

public static class StationAudit
{
    public static readonly ApiAuditDefinition Trigger = new("station.handshake.trigger", "production");
    public static readonly ApiAuditDefinition FrameAcquired = new("station.handshake.frame_acquired", "production");
    public static readonly ApiAuditDefinition Complete = new("station.handshake.complete", "production");
    public static readonly ApiAuditDefinition Publish = new("station.handshake.publish", "production");
    public static readonly ApiAuditDefinition Ack = new("station.handshake.ack", "production");
    public static readonly ApiAuditDefinition ReadResult = new("station.handshake.read_result", "production");
    public static readonly ApiAuditDefinition Fail = new("station.handshake.fail", "production");
    public static readonly ApiAuditDefinition Cancel = new("station.handshake.cancel", "production");
    public static readonly ApiAuditDefinition Exception = new("station.handshake.exception", "production");
    public static readonly ApiAuditDefinition Recipe = new("station.handshake.recipe", "production");
    public static readonly ApiAuditDefinition Disconnect = new("station.handshake.disconnect", "production");
    public static readonly ApiAuditDefinition Reconnect = new("station.handshake.reconnect", "production");
    public static readonly ApiAuditDefinition Resync = new("station.handshake.resync", "production");
    public static readonly ApiAuditDefinition Fault = new("station.handshake.fault", "production");
    public static readonly ApiAuditDefinition Reset = new("station.handshake.reset", "production");
}
