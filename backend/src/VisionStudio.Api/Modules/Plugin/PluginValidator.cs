using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.Plugin;

public sealed class PluginValidator
{
    public void ValidatePackageFile(string fileName, long length)
    {
        if (!fileName.EndsWith(".vspkg", StringComparison.OrdinalIgnoreCase)
            && !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiValidationException("Plugin package must use .vspkg (ZIP-compatible) format.");
        }

        if (length <= 0)
            throw new ApiValidationException("Plugin package is empty.");
    }

    public void ValidateCertificateFile(long length)
    {
        if (length <= 0 || length > 1024 * 1024)
            throw new ApiValidationException("Publisher certificate must be between 1 byte and 1 MiB.");
    }

    public void EnsureProductionUnlocked(bool anyStationProductionLocked, string message)
    {
        if (anyStationProductionLocked)
            throw new ApiConflictException(message);
    }
}
