using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.Diagnostics;

public sealed class DiagnosticsValidator
{
    public int ClampSpanRecent(int? recent) => Math.Clamp(recent ?? 64, 0, 512);

    public void ValidateNotificationCredential(NotificationCredentialRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ApiValidationException("Notification credential name is required.");
        if (string.IsNullOrWhiteSpace(request.Kind))
            throw new ApiValidationException("Notification credential kind is required.");
    }
}
