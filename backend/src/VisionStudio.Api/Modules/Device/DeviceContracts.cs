using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Modules.Device;

public sealed record LightChannelsUpdateRequest(IReadOnlyList<LightChannelState> Channels);
