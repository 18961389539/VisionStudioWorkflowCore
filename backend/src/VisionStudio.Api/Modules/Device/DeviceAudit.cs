namespace VisionStudio.Api.Modules.Device;

public static class DeviceAudit
{
    public static readonly ApiAuditDefinition RegisterModbus = new("device.register.modbus", "device");
    public static readonly ApiAuditDefinition RegisterS7 = new("device.register.s7", "device");
    public static readonly ApiAuditDefinition DeleteDevice = new("device.delete", "device");
    public static readonly ApiAuditDefinition WriteTags = new("device.tags.write", "device");
    public static readonly ApiAuditDefinition ConnectDevice = new("device.connect", "device");
    public static readonly ApiAuditDefinition DisconnectDevice = new("device.disconnect", "device");
    public static readonly ApiAuditDefinition UpdateDeviceSettings = new("device.settings.update", "device");
    public static readonly ApiAuditDefinition WriteTag = new("device.tag.write", "device");

    public static readonly ApiAuditDefinition ConnectRobot = new("robot.connect", "robot");
    public static readonly ApiAuditDefinition DisconnectRobot = new("robot.disconnect", "robot");
    public static readonly ApiAuditDefinition StopRobot = new("robot.stop", "robot");
    public static readonly ApiAuditDefinition ResetRobot = new("robot.reset", "robot");
    public static readonly ApiAuditDefinition UpdateRobotSettings = new("robot.settings.update", "robot");
    public static readonly ApiAuditDefinition ExecuteRobotTarget = new("robot.target.execute", "robot");
    public static readonly ApiAuditDefinition AckRobotCommand = new("robot.command.ack", "robot");

    public static readonly ApiAuditDefinition ConnectLight = new("light.connect", "device");
    public static readonly ApiAuditDefinition DisconnectLight = new("light.disconnect", "device");
    public static readonly ApiAuditDefinition UpdateLightChannels = new("light.channels.update", "device");

    public static readonly ApiAuditDefinition UpdateHardwareProvenance = new("hardware-provenance.update", "hardware-provenance");
    public static readonly ApiAuditDefinition DeleteHardwareProvenance = new("hardware-provenance.delete", "hardware-provenance");
}
