using VisionStudio.Abstractions;
using VisionStudio.Engine;

namespace VisionStudio.Api;

public sealed record UpgradePreflightRequest(
    bool CreateRollbackPoint = true,
    bool IncludeArtifactsInRollback = false,
    bool PersistBundle = true,
    string? TargetRuntimeVersion = null);

public sealed record ContractMigrationExecutionRequest(
    bool Write = false,
    bool CreateRollbackPoint = true,
    bool IncludeArtifactsInRollback = false);

public sealed record FieldDataProtectionEntry(
    string Category,
    string Label,
    long RecordCount,
    bool ProtectedByRollback,
    string StorageLocation,
    string IntegrityStatus,
    string Notes);

public sealed record RecipeCompatibilityItem(
    string DocumentId,
    string DocumentKind,
    string DisplayName,
    string Status,
    int NodeCount,
    int MigratedNodeCount,
    IReadOnlyList<MigrationBlockingReason> BlockingReasons,
    IReadOnlyList<string> PlatformVarianceNodeTypes,
    IReadOnlyList<string> Warnings);

public sealed record RecipeCompatibilityReport(
    DateTimeOffset GeneratedAt,
    string RuntimeVersion,
    string CatalogHash,
    int TotalDocumentsScanned,
    int CompatibleCount,
    int NeedsMigrationCount,
    int BlockedCount,
    IReadOnlyList<RecipeCompatibilityItem> Items);

public sealed record WorkflowNodeMigrationRecord(
    string DocumentId,
    string DocumentKind,
    bool Written,
    bool Blocked,
    IReadOnlyList<NodeConfigSnapshot> NodeSnapshots,
    IReadOnlyList<MigrationBlockingReason> BlockingReasons);

public sealed record NodeMigrationReport(
    DateTimeOffset GeneratedAt,
    bool Written,
    int TotalNodesScanned,
    int NodesNeedingMigration,
    int NodesMigrated,
    int NodesBlocked,
    IReadOnlyList<WorkflowNodeMigrationRecord> Documents,
    IReadOnlyList<MigrationBlockingReason> BlockingReasons,
    IReadOnlyList<LegacyNodeUsage> LegacyTelemetry);

public sealed record NodeContractDiffEntry(
    string DocumentId,
    string NodeId,
    string BeforeType,
    string AfterType,
    int? FromSchemaVersion,
    int ToSchemaVersion,
    IReadOnlyList<NodeParameterDiff> ParameterDiffs,
    IReadOnlyList<string> PortChanges,
    IReadOnlyList<NodeParameterDefaultChange> ParameterDefaultChanges,
    IReadOnlyList<NodeUnitChange> UnitChanges,
    IReadOnlyList<NodeCoordinateSystemChange> CoordinateSystemChanges,
    IReadOnlyList<NodeAlgorithmBackendChange> AlgorithmBackendChanges,
    NodePlatformVarianceDeclaration? PlatformVariance);

public sealed record FieldAssetBaseline(
    int SavedWorkflowCount,
    int JobCount,
    int JobVersionCount,
    int ModuleCount,
    int ResultRecordCount,
    int ValidationRunCount,
    int CalibrationAssetCount,
    int CameraCount,
    int CameraFeatureProfileCount,
    int CameraSyncGroupCount,
    int RunTraceCount,
    int RobotTraceFileCount,
    int PluginCount,
    bool SiteConfigPresent);

public sealed record ConfigDiffReport(
    DateTimeOffset GeneratedAt,
    int TotalDiffEntries,
    int ParameterChangeCount,
    int PortChangeCount,
    int DefaultChangeCount,
    int UnitChangeCount,
    int CoordinateChangeCount,
    int BackendChangeCount,
    IReadOnlyList<NodeContractDiffEntry> NodeDiffs,
    FieldAssetBaseline FieldAssetBaseline);

public sealed record UpgradeRollbackPoint(
    bool Created,
    string? BackupId,
    DateTimeOffset? CreatedAt,
    string VisionStudioVersion,
    int SchemaVersion,
    bool IncludesArtifacts,
    bool IncludesSystemAssets,
    long? ArchiveBytes,
    IReadOnlyList<FieldDataProtectionEntry> ProtectedData,
    string RestoreInstructions);

public sealed record SiteVerificationChecklistItem(
    string Id,
    string Category,
    string Priority,
    string Title,
    IReadOnlyList<string> VerificationSteps,
    string PassCriteria,
    IReadOnlyList<string> RelatedDocuments,
    IReadOnlyList<string> RelatedNodeTypes);

public sealed record SiteVerificationChecklist(
    DateTimeOffset GeneratedAt,
    int TotalItems,
    int MandatoryBlockingItems,
    IReadOnlyList<SiteVerificationChecklistItem> Items);

public sealed record UpgradePreflightSummary(
    string BundleId,
    DateTimeOffset GeneratedAt,
    string TargetRuntimeVersion,
    string CatalogHash,
    int TotalDocumentsScanned,
    int NeedsMigrationCount,
    int BlockedCount,
    string? RollbackBackupId);

public sealed record UpgradePreflightBundle(
    string BundleId,
    DateTimeOffset GeneratedAt,
    string TargetRuntimeVersion,
    string CatalogHash,
    string? BundleDirectory,
    RecipeCompatibilityReport RecipeCompatibility,
    NodeMigrationReport NodeMigration,
    ConfigDiffReport ConfigDiff,
    UpgradeRollbackPoint RollbackPoint,
    SiteVerificationChecklist VerificationChecklist);

public sealed record ContractMigrationExecutionResult(
    bool Written,
    string? RollbackBackupId,
    int WorkflowDocumentsScanned,
    int WorkflowDocumentsMigrated,
    int WorkflowDocumentsBlocked,
    int NodesMigrated,
    IReadOnlyList<WorkflowNodeMigrationRecord> WorkflowRecords,
    IReadOnlyList<WorkflowNodeMigrationRecord> ImmutableJobAndModuleRecords,
    IReadOnlyList<MigrationBlockingReason> BlockingReasons,
    IReadOnlyList<string> Errors,
    string Note);
