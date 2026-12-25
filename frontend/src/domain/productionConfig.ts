import type { ProductionRuntimeConfig, ProductionRuntimeStatus } from './types';

// 仅用于尚未读取配置时的展示；不能作为可保存的服务端基线。
export const defaultProductionConfig: ProductionRuntimeConfig = {
  jobId: null, autoStart: false, cycleDelayMs: 25, maxCycleMs: 15000,
  maxConsecutiveFailures: 3, autoRecover: true, recoveryDelayMs: 1000, stopTimeoutMs: 5000,
  maxRecoveryAttempts: 3,
  ptpDriftGuardEnabled: true, ptpGuardWindowRuns: 20, ptpGuardMinimumEvidenceRuns: 5,
  ptpGuardMinimumReadyRate: 0.99, ptpGuardCheckEveryCycles: 10, ptpGuardFaultOnMasterClockChange: true,
  synchronizationHealthGuardEnabled: true, synchronizationGuardWindowRuns: 20,
  synchronizationGuardMinimumEvidenceRuns: 5, synchronizationGuardMaximumFailureRate: 0.05,
  synchronizationGuardMaximumFrameTimeoutRate: 0.05, synchronizationGuardMaxConsecutiveFailures: 2,
  synchronizationGuardMaxConsecutiveSkewViolations: 3, synchronizationGuardMaximumNativeFrameLossRate: 0.005,
  synchronizationGuardMaximumBufferUnderruns: 0, synchronizationGuardMaximumResynchronizations: 0,
  synchronizationGuardMaximumSequenceGapRate: 0.01, synchronizationGuardCheckEveryCycles: 5,
  synchronizationGuardUnhealthyChecksToFault: 2, synchronizationGuardHealthyChecksToRecover: 3,
  synchronizationGuardRecoveryTimeoutMs: 30000,
  triggerMode: 'Continuous', triggerTimeoutMs: 30000,
  consecutiveNgWarningThreshold: 5, consecutiveNgStopThreshold: 0, consecutiveErrorWarningThreshold: 3,
  ngRecoveryPolicy: 'OnlyOk', consecutiveOkRecoveryCount: 1, requiresRecoveryPolicyConfirmation: false,
  allowUnapprovedNodesInProduction: false,
};

export function isProductionConfig(value: unknown): value is ProductionRuntimeConfig {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return false;
  const config = value as Record<string, unknown>;
  return (config.jobId == null || typeof config.jobId === 'string')
    && Object.entries(defaultProductionConfig).every(([key, fallback]) => key === 'jobId'
      || (typeof config[key] === typeof fallback && (typeof fallback !== 'number' || Number.isFinite(config[key]))));
}

export function differingProductionConfigFields(a: ProductionRuntimeConfig, b: ProductionRuntimeConfig): Array<keyof ProductionRuntimeConfig> {
  // 比较全部标量字段，包括还未在表单中显示的服务端字段。
  const fields = new Set([...Object.keys(a), ...Object.keys(b)] as Array<keyof ProductionRuntimeConfig>);
  return [...fields].filter((field) => !Object.is(a[field], b[field]));
}

export function productionConfigsEqual(a: ProductionRuntimeConfig, b: ProductionRuntimeConfig): boolean {
  return differingProductionConfigFields(a, b).length === 0;
}

export function isProductionStatus(value: unknown): value is ProductionRuntimeStatus {
  if (!value || typeof value !== 'object') return false;
  const status = value as Record<string, unknown>;
  return ['Stopped', 'Starting', 'Running', 'Recovering', 'Stopping', 'Faulted'].includes(String(status.state))
    && typeof status.productionLocked === 'boolean'
    && ['cycleCount', 'okCount', 'ngCount', 'errorCount', 'consecutiveFailures', 'watchdogTrips', 'lastDurationMs']
      .every((key) => typeof status[key] === 'number' && Number.isFinite(status[key]))
    && ['ptpGuard', 'synchronizationGuard'].every((key) => status[key] == null
      || (typeof status[key] === 'object' && Array.isArray((status[key] as { groups?: unknown }).groups)));
}
