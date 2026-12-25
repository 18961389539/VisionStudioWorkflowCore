namespace VisionStudio.Api.Modules.Plugin;

public sealed record PluginRollbackRequest(string? TargetVersion);

public sealed record PluginAssemblyAllowRequest(
    string PluginId,
    string? Version,
    string AssemblySha256,
    string? Source);
