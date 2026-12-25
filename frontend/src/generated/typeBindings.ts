// 由 scripts/generate-type-bindings.mjs 生成，不要手改。
// 来源：frontend/src/generated/openapi.json + frontend/src/domain/types.ts
// 更新时间：2026-12-25T09:04:27.688Z
// 重新生成：npm run generate:type-bindings（改了 openapi.json 或 types.ts 之后）。
//
// 手写 UI 视图与后端契约的编译期绑定：每个断言要求「手写类型的键集是后端键集的子集」。
// 后端新增字段不会红；后端删除/改名字段而手写还在用会红——这正是镜像漂移最贵的形态。
import type { components } from './api-types';
import type {
  ParameterDescriptor,
  VisionToolCapabilities,
  NodeFrameRule,
  NodeTransformFrameDeclaration,
  NodeParameterRange,
  NodeMaturityMetadata,
  NodeCatalogItem,
  ParameterPreset,
  NodeRunReport,
  VisionOverlay,
  PluginLoadInfo,
  PluginBenchmarkRun,
  CameraTransportTelemetry,
  RobotDescriptor,
  JobVersionInfo,
  JobDescriptor,
  JobVersionSnapshot,
  ParameterValueSet,
  ResolvedRecipeParameterization,
  RuntimeDependencyValidation,
  RunTraceRecord,
  StorageTierBreakdown,
  RunIntegrityIssue,
  RunIntegrityReport,
  TraceIntegrityBatchReport,
  TraceArchiveDescriptor,
  TraceArchiveVerificationReport,
  PostRestoreIntegrityReport,
  NodeTimelineObservation,
  NodePerformanceBaseline,
  RunObservabilitySnapshot,
  TracePage,
  OfflineReplayContext,
  ValidationDatasetItem,
  ValidationDatasetDetail,
  ValidationResultRecord,
  ValidationRunRecord,
  ParameterTuningPreviewResult,
  CalibrationWorkspaceRequest,
  ProductionRuntimeStatus,
  ProductionSynchronizationGuardSnapshot,
  DiagnosticsSummary,
  MediaItemDescriptor,
  HardwareProvenanceSnapshot,
  CameraSynchronizationMemberStatus,
  CameraSynchronizationGroupStatus,
  CameraSynchronizationRunRecord,
  DeploymentCheckItem,
  DeploymentPreflightSummary,
  DeploymentPreflightReport,
  LogLevelConfiguration,
} from '../domain/types';

type Assert<T extends true> = T;
type KeysOf<T> = keyof T;

type B_ParameterDescriptor = components['schemas']['ParameterDescriptor'];
export type K_ParameterDescriptor = Assert<KeysOf<ParameterDescriptor> extends KeysOf<B_ParameterDescriptor> ? true : false>;
type B_VisionToolCapabilities = components['schemas']['VisionToolCapabilities'];
export type K_VisionToolCapabilities = Assert<KeysOf<VisionToolCapabilities> extends KeysOf<B_VisionToolCapabilities> ? true : false>;
type B_NodeFrameRule = components['schemas']['NodeFrameRule'];
export type K_NodeFrameRule = Assert<KeysOf<NodeFrameRule> extends KeysOf<B_NodeFrameRule> ? true : false>;
type B_NodeTransformFrameDeclaration = components['schemas']['NodeTransformFrameDeclaration'];
export type K_NodeTransformFrameDeclaration = Assert<KeysOf<NodeTransformFrameDeclaration> extends KeysOf<B_NodeTransformFrameDeclaration> ? true : false>;
type B_NodeParameterRange = components['schemas']['NodeParameterRange'];
export type K_NodeParameterRange = Assert<KeysOf<NodeParameterRange> extends KeysOf<B_NodeParameterRange> ? true : false>;
type B_NodeMaturityMetadata = components['schemas']['NodeMaturityMetadata'];
export type K_NodeMaturityMetadata = Assert<KeysOf<NodeMaturityMetadata> extends KeysOf<B_NodeMaturityMetadata> ? true : false>;
type B_NodeCatalogItem = components['schemas']['NodeCatalogItem'];
export type K_NodeCatalogItem = Assert<KeysOf<NodeCatalogItem> extends KeysOf<B_NodeCatalogItem> ? true : false>;
type B_ParameterPreset = components['schemas']['ParameterPreset'];
export type K_ParameterPreset = Assert<KeysOf<ParameterPreset> extends KeysOf<B_ParameterPreset> ? true : false>;
type B_NodeRunReport = components['schemas']['NodeRunReport'];
export type K_NodeRunReport = Assert<KeysOf<NodeRunReport> extends KeysOf<B_NodeRunReport> ? true : false>;
type B_VisionOverlay = components['schemas']['VisionOverlay'];
export type K_VisionOverlay = Assert<KeysOf<VisionOverlay> extends KeysOf<B_VisionOverlay> ? true : false>;
type B_PluginLoadInfo = components['schemas']['PluginLoadInfo'];
export type K_PluginLoadInfo = Assert<KeysOf<PluginLoadInfo> extends KeysOf<B_PluginLoadInfo> ? true : false>;
type B_PluginBenchmarkRun = components['schemas']['PluginBenchmarkRun'];
export type K_PluginBenchmarkRun = Assert<KeysOf<PluginBenchmarkRun> extends KeysOf<B_PluginBenchmarkRun> ? true : false>;
type B_CameraTransportTelemetry = components['schemas']['CameraTransportTelemetry'];
export type K_CameraTransportTelemetry = Assert<KeysOf<CameraTransportTelemetry> extends KeysOf<B_CameraTransportTelemetry> ? true : false>;
type B_RobotDescriptor = components['schemas']['RobotDescriptor'];
export type K_RobotDescriptor = Assert<KeysOf<RobotDescriptor> extends KeysOf<B_RobotDescriptor> ? true : false>;
type B_JobVersionInfo = components['schemas']['JobVersionInfo'];
export type K_JobVersionInfo = Assert<KeysOf<JobVersionInfo> extends KeysOf<B_JobVersionInfo> ? true : false>;
type B_JobDescriptor = components['schemas']['JobDescriptor'];
export type K_JobDescriptor = Assert<KeysOf<JobDescriptor> extends KeysOf<B_JobDescriptor> ? true : false>;
type B_JobVersionSnapshot = components['schemas']['JobVersionSnapshot'];
export type K_JobVersionSnapshot = Assert<KeysOf<JobVersionSnapshot> extends KeysOf<B_JobVersionSnapshot> ? true : false>;
type B_ParameterValueSet = components['schemas']['ParameterValueSet'];
export type K_ParameterValueSet = Assert<KeysOf<ParameterValueSet> extends KeysOf<B_ParameterValueSet> ? true : false>;
type B_ResolvedRecipeParameterization = components['schemas']['ResolvedRecipeParameterization'];
export type K_ResolvedRecipeParameterization = Assert<KeysOf<ResolvedRecipeParameterization> extends KeysOf<B_ResolvedRecipeParameterization> ? true : false>;
type B_RuntimeDependencyValidation = components['schemas']['RuntimeDependencyValidation'];
export type K_RuntimeDependencyValidation = Assert<KeysOf<RuntimeDependencyValidation> extends KeysOf<B_RuntimeDependencyValidation> ? true : false>;
type B_RunTraceRecord = components['schemas']['RunTraceRecord'];
export type K_RunTraceRecord = Assert<KeysOf<RunTraceRecord> extends KeysOf<B_RunTraceRecord> ? true : false>;
type B_StorageTierBreakdown = components['schemas']['StorageTierBreakdown'];
export type K_StorageTierBreakdown = Assert<KeysOf<StorageTierBreakdown> extends KeysOf<B_StorageTierBreakdown> ? true : false>;
type B_RunIntegrityIssue = components['schemas']['RunIntegrityIssue'];
export type K_RunIntegrityIssue = Assert<KeysOf<RunIntegrityIssue> extends KeysOf<B_RunIntegrityIssue> ? true : false>;
type B_RunIntegrityReport = components['schemas']['RunIntegrityReport'];
export type K_RunIntegrityReport = Assert<KeysOf<RunIntegrityReport> extends KeysOf<B_RunIntegrityReport> ? true : false>;
type B_TraceIntegrityBatchReport = components['schemas']['TraceIntegrityBatchReport'];
export type K_TraceIntegrityBatchReport = Assert<KeysOf<TraceIntegrityBatchReport> extends KeysOf<B_TraceIntegrityBatchReport> ? true : false>;
type B_TraceArchiveDescriptor = components['schemas']['TraceArchiveDescriptor'];
export type K_TraceArchiveDescriptor = Assert<KeysOf<TraceArchiveDescriptor> extends KeysOf<B_TraceArchiveDescriptor> ? true : false>;
type B_TraceArchiveVerificationReport = components['schemas']['TraceArchiveVerificationReport'];
export type K_TraceArchiveVerificationReport = Assert<KeysOf<TraceArchiveVerificationReport> extends KeysOf<B_TraceArchiveVerificationReport> ? true : false>;
type B_PostRestoreIntegrityReport = components['schemas']['PostRestoreIntegrityReport'];
export type K_PostRestoreIntegrityReport = Assert<KeysOf<PostRestoreIntegrityReport> extends KeysOf<B_PostRestoreIntegrityReport> ? true : false>;
type B_NodeTimelineObservation = components['schemas']['NodeTimelineObservation'];
export type K_NodeTimelineObservation = Assert<KeysOf<NodeTimelineObservation> extends KeysOf<B_NodeTimelineObservation> ? true : false>;
type B_NodePerformanceBaseline = components['schemas']['NodePerformanceBaseline'];
export type K_NodePerformanceBaseline = Assert<KeysOf<NodePerformanceBaseline> extends KeysOf<B_NodePerformanceBaseline> ? true : false>;
type B_RunObservabilitySnapshot = components['schemas']['RunObservabilitySnapshot'];
export type K_RunObservabilitySnapshot = Assert<KeysOf<RunObservabilitySnapshot> extends KeysOf<B_RunObservabilitySnapshot> ? true : false>;
type B_TracePage = components['schemas']['TracePage'];
export type K_TracePage = Assert<KeysOf<TracePage> extends KeysOf<B_TracePage> ? true : false>;
type B_OfflineReplayContext = components['schemas']['OfflineReplayContext'];
export type K_OfflineReplayContext = Assert<KeysOf<OfflineReplayContext> extends KeysOf<B_OfflineReplayContext> ? true : false>;
type B_ValidationDatasetItem = components['schemas']['ValidationDatasetItem'];
export type K_ValidationDatasetItem = Assert<KeysOf<ValidationDatasetItem> extends KeysOf<B_ValidationDatasetItem> ? true : false>;
type B_ValidationDatasetDetail = components['schemas']['ValidationDatasetDetail'];
export type K_ValidationDatasetDetail = Assert<KeysOf<ValidationDatasetDetail> extends KeysOf<B_ValidationDatasetDetail> ? true : false>;
type B_ValidationResultRecord = components['schemas']['ValidationResultRecord'];
export type K_ValidationResultRecord = Assert<KeysOf<ValidationResultRecord> extends KeysOf<B_ValidationResultRecord> ? true : false>;
type B_ValidationRunRecord = components['schemas']['ValidationRunRecord'];
export type K_ValidationRunRecord = Assert<KeysOf<ValidationRunRecord> extends KeysOf<B_ValidationRunRecord> ? true : false>;
type B_ParameterTuningPreviewResult = components['schemas']['ParameterTuningPreviewResult'];
export type K_ParameterTuningPreviewResult = Assert<KeysOf<ParameterTuningPreviewResult> extends KeysOf<B_ParameterTuningPreviewResult> ? true : false>;
type B_CalibrationWorkspaceRequest = components['schemas']['CalibrationWorkspaceRequest'];
export type K_CalibrationWorkspaceRequest = Assert<KeysOf<CalibrationWorkspaceRequest> extends KeysOf<B_CalibrationWorkspaceRequest> ? true : false>;
type B_ProductionRuntimeStatus = components['schemas']['ProductionRuntimeStatus'];
export type K_ProductionRuntimeStatus = Assert<KeysOf<ProductionRuntimeStatus> extends KeysOf<B_ProductionRuntimeStatus> ? true : false>;
type B_ProductionSynchronizationGuardSnapshot = components['schemas']['ProductionSynchronizationGuardSnapshot'];
export type K_ProductionSynchronizationGuardSnapshot = Assert<KeysOf<ProductionSynchronizationGuardSnapshot> extends KeysOf<B_ProductionSynchronizationGuardSnapshot> ? true : false>;
type B_DiagnosticsSummary = components['schemas']['DiagnosticsSummary'];
export type K_DiagnosticsSummary = Assert<KeysOf<DiagnosticsSummary> extends KeysOf<B_DiagnosticsSummary> ? true : false>;
type B_MediaItemDescriptor = components['schemas']['MediaItemDescriptor'];
export type K_MediaItemDescriptor = Assert<KeysOf<MediaItemDescriptor> extends KeysOf<B_MediaItemDescriptor> ? true : false>;
type B_HardwareProvenanceSnapshot = components['schemas']['HardwareProvenanceSnapshot'];
export type K_HardwareProvenanceSnapshot = Assert<KeysOf<HardwareProvenanceSnapshot> extends KeysOf<B_HardwareProvenanceSnapshot> ? true : false>;
type B_CameraSynchronizationMemberStatus = components['schemas']['CameraSynchronizationMemberStatus'];
export type K_CameraSynchronizationMemberStatus = Assert<KeysOf<CameraSynchronizationMemberStatus> extends KeysOf<B_CameraSynchronizationMemberStatus> ? true : false>;
type B_CameraSynchronizationGroupStatus = components['schemas']['CameraSynchronizationGroupStatus'];
export type K_CameraSynchronizationGroupStatus = Assert<KeysOf<CameraSynchronizationGroupStatus> extends KeysOf<B_CameraSynchronizationGroupStatus> ? true : false>;
type B_CameraSynchronizationRunRecord = components['schemas']['CameraSynchronizationRunRecord'];
export type K_CameraSynchronizationRunRecord = Assert<KeysOf<CameraSynchronizationRunRecord> extends KeysOf<B_CameraSynchronizationRunRecord> ? true : false>;
type B_DeploymentCheckItem = components['schemas']['DeploymentCheckItem'];
export type K_DeploymentCheckItem = Assert<KeysOf<DeploymentCheckItem> extends KeysOf<B_DeploymentCheckItem> ? true : false>;
type B_DeploymentPreflightSummary = components['schemas']['DeploymentPreflightSummary'];
export type K_DeploymentPreflightSummary = Assert<KeysOf<DeploymentPreflightSummary> extends KeysOf<B_DeploymentPreflightSummary> ? true : false>;
type B_DeploymentPreflightReport = components['schemas']['DeploymentPreflightReport'];
export type K_DeploymentPreflightReport = Assert<KeysOf<DeploymentPreflightReport> extends KeysOf<B_DeploymentPreflightReport> ? true : false>;
type B_LogLevelConfiguration = components['schemas']['LogLevelConfiguration'];
export type K_LogLevelConfiguration = Assert<KeysOf<LogLevelConfiguration> extends KeysOf<B_LogLevelConfiguration> ? true : false>;

// 以下类型刻意不绑定（键集不是后端子集），原因见 scripts/generate-type-bindings.mjs 的 EXEMPT：
//  - PortDescriptor: UI 注入 label（localizeCatalog 渲染时填显示名，后端不返回）
//  - OfflineReplayResult: 交叉类型 RunResult & {...}，继承的视图字段（errorCode/engine 等）不在该 schema 内
