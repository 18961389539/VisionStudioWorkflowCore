import type { FieldObservabilityReport } from './types';

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function toFiniteNumber(value: unknown, fallback = 0): number {
  if (typeof value === 'number' && Number.isFinite(value)) return value;
  if (typeof value === 'string' && value.trim() !== '') {
    const parsed = Number(value);
    if (Number.isFinite(parsed)) return parsed;
  }
  return fallback;
}

function toStringOrNull(value: unknown): string | null {
  return typeof value === 'string' ? value : null;
}

function toNumberRecord(value: unknown): Record<string, number> {
  if (!isRecord(value)) return {};
  const result: Record<string, number> = {};
  for (const [key, item] of Object.entries(value)) {
    if (typeof item === 'number' && Number.isFinite(item)) {
      result[key] = item;
    } else if (typeof item === 'string' && item.trim() !== '') {
      const parsed = Number(item);
      if (Number.isFinite(parsed)) result[key] = parsed;
    }
  }
  return result;
}

function normalizeRuntime(raw: unknown): FieldObservabilityReport['runtime'] {
  const obj = isRecord(raw) ? raw : {};
  return {
    state: typeof obj.state === 'string' ? obj.state : 'Unknown',
    jobId: toStringOrNull(obj.jobId),
    lockedJobVersion: obj.lockedJobVersion === null || obj.lockedJobVersion === undefined ? null : toFiniteNumber(obj.lockedJobVersion),
    currentRunId: toStringOrNull(obj.currentRunId),
    cycleCount: toFiniteNumber(obj.cycleCount),
    okCount: toFiniteNumber(obj.okCount),
    ngCount: toFiniteNumber(obj.ngCount),
    errorCount: toFiniteNumber(obj.errorCount),
    consecutiveFailures: toFiniteNumber(obj.consecutiveFailures),
    lastDurationMs: toFiniteNumber(obj.lastDurationMs),
    lastDisposition: toStringOrNull(obj.lastDisposition),
    lastError: toStringOrNull(obj.lastError),
    productionLocked: typeof obj.productionLocked === 'boolean' ? obj.productionLocked : false,
    stationCount: toFiniteNumber(obj.stationCount),
    connectedDevices: toFiniteNumber(obj.connectedDevices),
    deviceCount: toFiniteNumber(obj.deviceCount),
    streamingCameras: toFiniteNumber(obj.streamingCameras),
    cameraCount: toFiniteNumber(obj.cameraCount),
  };
}

export function sumSignalValues(record?: Record<string, number> | null): number {
  if (!record) return 0;
  let total = 0;
  for (const value of Object.values(record)) {
    if (typeof value === 'number' && Number.isFinite(value)) total += value;
  }
  return total;
}

/**
 * 运行时校验并归一化现场观测接口（`diagnostics.fieldObservability`）响应：
 * - 空对象、非对象或缺少核心 `resources` / `quality` 节点时返回 `undefined`；
 * - 对旧版本宿主缺失的 `runtime` / `signals` / `cpuUsagePercent` / `falseNegativesSinceStart` 等字段补安全默认值。
 */
export function normalizeFieldObservabilityReport(raw: unknown): FieldObservabilityReport | undefined {
  if (!isRecord(raw)) return undefined;
  if (!isRecord(raw.resources) || !isRecord(raw.quality)) return undefined;

  const resources = raw.resources;
  const quality = raw.quality;
  const signals = isRecord(raw.signals) ? raw.signals : {};

  return {
    sampledAt: typeof raw.sampledAt === 'string' ? raw.sampledAt : '',
    runtime: normalizeRuntime(raw.runtime),
    lastFailure: isRecord(raw.lastFailure) ? (raw.lastFailure as FieldObservabilityReport['lastFailure']) : null,
    recentExecutions: Array.isArray(raw.recentExecutions) ? (raw.recentExecutions as FieldObservabilityReport['recentExecutions']) : [],
    deviceReconnects: Array.isArray(raw.deviceReconnects) ? (raw.deviceReconnects as FieldObservabilityReport['deviceReconnects']) : [],
    nodeDurationRanking: Array.isArray(raw.nodeDurationRanking) ? (raw.nodeDurationRanking as FieldObservabilityReport['nodeDurationRanking']) : [],
    recipeChanges: Array.isArray(raw.recipeChanges) ? (raw.recipeChanges as FieldObservabilityReport['recipeChanges']) : [],
    algorithmBackends: Array.isArray(raw.algorithmBackends) ? (raw.algorithmBackends as FieldObservabilityReport['algorithmBackends']) : [],
    resources: {
      sampledAt: typeof resources.sampledAt === 'string' ? resources.sampledAt : (typeof raw.sampledAt === 'string' ? raw.sampledAt : ''),
      memoryBytes: toFiniteNumber(resources.memoryBytes),
      managedHeapBytes: toFiniteNumber(resources.managedHeapBytes),
      sqliteWalBytes: toFiniteNumber(resources.sqliteWalBytes),
      diskFreeBytes: toFiniteNumber(resources.diskFreeBytes),
      devices: Array.isArray(resources.devices) ? (resources.devices as FieldObservabilityReport['resources']['devices']) : [],
      cameras: Array.isArray(resources.cameras) ? (resources.cameras as FieldObservabilityReport['resources']['cameras']) : [],
      workers: Array.isArray(resources.workers) ? (resources.workers as FieldObservabilityReport['resources']['workers']) : [],
      cpuUsagePercent: toFiniteNumber(resources.cpuUsagePercent),
      totalProcessorTimeSeconds: toFiniteNumber(resources.totalProcessorTimeSeconds),
    },
    quality: {
      falsePositivesSinceStart: toFiniteNumber(quality.falsePositivesSinceStart),
      manualReviewsSinceStart: toFiniteNumber(quality.manualReviewsSinceStart),
      persistedReviewCount: toFiniteNumber(quality.persistedReviewCount),
      persistedNgCount: toFiniteNumber(quality.persistedNgCount),
      persistedErrorCount: toFiniteNumber(quality.persistedErrorCount),
      falseNegativesSinceStart: toFiniteNumber(quality.falseNegativesSinceStart),
    },
    signals: {
      workflows: toNumberRecord(signals.workflows),
      nodeExecutions: toNumberRecord(signals.nodeExecutions),
      nodeFailures: toNumberRecord(signals.nodeFailures),
      nodeLastDurationMs: toNumberRecord(signals.nodeLastDurationMs),
      algorithmBackends: toNumberRecord(signals.algorithmBackends),
      recipePublishes: toNumberRecord(signals.recipePublishes),
      falsePositives: toFiniteNumber(signals.falsePositives),
      falseNegatives: toFiniteNumber(signals.falseNegatives),
      manualReviews: toFiniteNumber(signals.manualReviews),
      plcTransactions: toNumberRecord(signals.plcTransactions),
      queueLastWaitMs: toNumberRecord(signals.queueLastWaitMs),
      queueDepths: toNumberRecord(signals.queueDepths),
      deviceTimeouts: toNumberRecord(signals.deviceTimeouts),
      traceWriteFailures: toNumberRecord(signals.traceWriteFailures),
      aiOperations: toNumberRecord(signals.aiOperations),
    },
  };
}
