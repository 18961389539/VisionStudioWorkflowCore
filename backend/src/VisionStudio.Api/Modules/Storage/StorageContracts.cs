namespace VisionStudio.Api.Modules.Storage;

public sealed record StorageBackupCreateRequest(bool? IncludeArtifacts = null);
public sealed record StorageCleanupResponse(int Changed, StorageCapacityStatus Capacity);
public sealed record MediaCollectionCreateRequest(string Name);
public sealed record MediaLinkedSourceCreateRequest(string Name, string Path);
public sealed record StorageRecoveryCheckResult(bool Recovered, bool MaintenanceActive, string? Reason);
