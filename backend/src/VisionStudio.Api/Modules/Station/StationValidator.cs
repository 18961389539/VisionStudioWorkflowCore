using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.Station;

public sealed class StationValidator
{
    public string ValidateStationId(string stationId)
    {
        if (string.IsNullOrWhiteSpace(stationId))
            throw new ApiValidationException("stationId is required.");
        return stationId;
    }
}
