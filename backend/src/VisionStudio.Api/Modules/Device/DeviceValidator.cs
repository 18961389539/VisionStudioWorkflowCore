using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Modules.Device;

public sealed class DeviceValidator
{
    public void ValidateRegistration(DeviceProfile profile)
        => DeviceProfileStore.ValidateRegistration(profile);

    public async Task ValidateDeleteDeviceAsync(string id, DeviceProfileStore profiles, CancellationToken ct)
    {
        if (string.Equals(id, "virtual-modbus-1", StringComparison.OrdinalIgnoreCase))
            throw new ApiConflictException("The bundled virtual device is retained as the offline test baseline.");

        // R3-01：先核对持久配置归属（在任何副作用之前）——清洗后的路径可能命中另一台设备的
        // 遗留文件（如 audit.a 与 audit_a），删除绝不能误伤别人；归属不符即拒绝且不改变状态。
        DeviceProfile? persisted;
        try
        {
            persisted = await profiles.FindAsync(id, ct);
        }
        catch (Exception ex)
        {
            throw new ApiConflictException(
                $"The persisted profile for '{id}' cannot be read ({ex.Message}). Repair or remove that file explicitly before deleting the device.", ex);
        }

        if (persisted is not null && !string.Equals(persisted.Id, id, StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiConflictException(
                $"Refusing to delete device '{id}': its profile file holds device '{persisted.Id}'. " +
                $"Delete '{persisted.Id}' instead, or repair the profile file after verification.");
        }
    }

    public string NormalizeProvenanceKind(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            throw new ApiValidationException("Hardware provenance kind is required.");
        return kind.Trim().ToLowerInvariant();
    }
}
