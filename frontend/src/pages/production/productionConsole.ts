import type { AlarmRecord, NodeRunReport, VisionOverlay } from '../../domain/types';

/**
 * 独立生产运行界面的数据模型与纯函数。
 *
 * 这里刻意不依赖 React：结果分类、良率、连续不良、测量表提取与设备分类都可以
 * 在单元测试中直接验证；页面组件只负责渲染与交互。
 */

export type ProductionConsoleState =
  | 'Stopped'
  | 'Starting'
  | 'Running'
  | 'Recovering'
  | 'Stopping'
  | 'Faulted';

export interface ProductionStationStatus {
  stationId: string;
  state: ProductionConsoleState;
  jobId?: string | null;
  lockedJobVersion?: number | null;
  lockedWorkflowHash?: string | null;
  lockedDependencyManifestHash?: string | null;
  startedAt?: string | null;
  lastCycleAt?: string | null;
  currentRunId?: string | null;
  cycleCount: number;
  okCount: number;
  ngCount: number;
  reviewCount?: number;
  errorCount: number;
  unknownCount?: number;
  skippedCount?: number;
  cancelledCount?: number;
  qualityMetrics?: {
    total: number;
    ok: number;
    ng: number;
    review: number;
    error: number;
    unknown: number;
    skipped: number;
    cancelled: number;
    firstPassYield: number | null;
    judgedPassRate: number | null;
    pendingReviewRate: number | null;
    systemErrorRate: number | null;
    manualReviewPassRate: number | null;
    finalPassRate: number | null;
  } | null;
  consecutiveFailures: number;
  watchdogTrips: number;
  lastDurationMs: number;
  lastDisposition?: string | null;
  lastError?: string | null;
  productionLocked: boolean;
  recoveryAttempts?: number;
  /** 运行状态里独立维护的连续计数（不受最近 50 条追溯窗口限制）。 */
  consecutiveNgCount?: number;
  maxConsecutiveNgCount?: number;
  consecutiveErrorCount?: number;
  lastOkAt?: string | null;
  lastNgAt?: string | null;
  consecutiveNgWarning?: boolean;
  consecutiveNgStopRequested?: boolean;
  consecutiveNgStopReason?: string | null;
}

export interface ProductionJobSummary {
  name: string;
  publishedVersion?: number | null;
  publishedWorkflowHash?: string | null;
}

export interface ProductionRuntimeConfigSummary {
  jobId?: string | null;
  autoStart?: boolean;
  cycleDelayMs?: number;
  maxCycleMs?: number;
}

export interface OperatorTrace {
  runId: string;
  startedAt: string;
  disposition: string;
  executionStatus: string;
  totalDurationMs: number;
  hasPreview: boolean;
  previewWidth: number;
  previewHeight: number;
  nodeReports: NodeRunReport[];
  overlays: VisionOverlay[];
}

export interface OperatorTraceSummary {
  runId: string;
  startedAt: string;
  disposition: string;
  totalDurationMs: number;
}

export interface AlarmSummary {
  activeCount: number;
  criticalCount: number;
  latestActiveMessage?: string | null;
  pendingCount: number;
}

export type AssetHealthLevel = 'Unknown' | 'Healthy' | 'Degraded' | 'Faulted' | 'Offline';

export interface AssetHealthSnapshot {
  kind: 'Camera' | 'Device' | 'Robot';
  id: string;
  name: string;
  driver: string;
  level: AssetHealthLevel;
  state: string;
  connected: boolean;
  activity: string;
  error?: string | null;
  metrics?: Record<string, number>;
  updatedAt: string;
}

export interface InferenceStatus {
  backend: string;
  version: string;
  available: boolean;
  detail: string;
}

/** 统一检测周期快照：判定/测量/图像/追溯必须绑定同一 RunId 与 JobVersion。 */
export interface OperatorCycleSnapshot {
  runId: string;
  cycleId: string;
  productSn?: string | null;
  stationId: string;
  jobId?: string | null;
  jobVersion?: number | null;
  captureId?: string | null;
  disposition: string;
  executionStatus: string;
  imageReference?: string | null;
  imageReady: boolean;
  imagePending: boolean;
  timestamp: string;
  measurementCount: number;
  defectTypes: string[];
  sessionId?: string | null;
}

export interface ConsecutiveDefectCount {
  defectType: string;
  count: number;
}

export interface NgRecoveryRecord {
  previousConsecutiveNg: number;
  lastNgRunId?: string | null;
  recoveredByRunId?: string | null;
  recoveredByDisposition?: string | null;
  recoveredAt: string;
}

export interface OperatorConsoleSnapshot {
  status: ProductionStationStatus;
  job?: ProductionJobSummary | null;
  config: ProductionRuntimeConfigSummary;
  latestTrace?: OperatorTrace | null;
  recentTraces: OperatorTraceSummary[];
  activeAlarms: AlarmRecord[];
  alarmSummary: AlarmSummary;
  assets: AssetHealthSnapshot[];
  inference: InferenceStatus;
  consecutiveNg: number;
  capturedAt: string;
  currentCycle?: OperatorCycleSnapshot | null;
  maxConsecutiveNg?: number;
  consecutiveError?: number;
  lastOkAt?: string | null;
  lastNgAt?: string | null;
  consecutiveNgWarning?: boolean;
  consecutiveNgStopRequested?: boolean;
  consecutiveNgStopReason?: string | null;
  consecutiveDefects?: ConsecutiveDefectCount[] | null;
  lastNgRecovery?: NgRecoveryRecord | null;
}

export type InspectionOutcome = 'Pass' | 'Fail' | 'Uncertain' | 'Error' | 'Unknown';

export interface OutcomeCounts {
  pass: number;
  fail: number;
  uncertain: number;
  error: number;
  unknown: number;
  total: number;
}

export interface MeasurementRow {
  nodeId: string;
  nodeType: string;
  label: string;
  value: number | null;
  nominal: number | null;
  lower: number | null;
  upper: number | null;
  deviation: number | null;
  unit: string;
  passed: boolean | null;
  found: boolean | null;
  /** 3.2 质量信息：统一测量契约在每次测量输出，旧追溯记录可能没有这些字段。 */
  qualityGrade: string | null;
  reasonCode: string | null;
  residualRms: number | null;
  coverageRatio: number | null;
  qualityScore: number | null;
  inlierCount: number | null;
  sampleCount: number | null;
  calibrationStatus: string | null;
  uncertainty: number | null;
  /** 第 9 项统一测量可信度体系（measurement-trust-v1）；旧追溯记录可能没有这些字段。 */
  decision: string | null;
  isReliable: boolean | null;
  conditionsMet: boolean | null;
  requiresManualReview: boolean | null;
  failureReason: string | null;
  fitResidual: number | null;
  inlierRatio: number | null;
  edgeStrength: number | null;
  coverage: number | null;
  calibrationId: string | null;
  calibrationVersion: string | null;
  uncertaintyKind: string | null;
}

export type EquipmentCategory = 'Camera' | 'Plc' | 'Light' | 'Inference';

export interface EquipmentRow {
  category: EquipmentCategory;
  id: string;
  name: string;
  level: AssetHealthLevel | 'NotConfigured';
  state: string;
  detail: string;
  connected: boolean;
  updatedAt?: string;
}

const states: readonly ProductionConsoleState[] = [
  'Stopped', 'Starting', 'Running', 'Recovering', 'Stopping', 'Faulted',
];

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function isFiniteNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value);
}

/**
 * 最小但严格的快照校验：宁可显示“数据不可用”，
 * 也不把缺字段的快照当成真实产量。
 */
export function isOperatorConsoleSnapshot(value: unknown): value is OperatorConsoleSnapshot {
  if (!isObject(value) || !isObject(value.status)) return false;
  const status = value.status;
  if (!states.includes(status.state as ProductionConsoleState)
    || typeof status.productionLocked !== 'boolean'
    || !['cycleCount', 'okCount', 'ngCount', 'errorCount', 'consecutiveFailures', 'watchdogTrips', 'lastDurationMs']
      .every((key) => isFiniteNumber(status[key]))) return false;
  if (!Array.isArray(value.recentTraces) || !Array.isArray(value.activeAlarms)
    || !Array.isArray(value.assets)) return false;
  if (!isObject(value.alarmSummary) || !isObject(value.inference)) return false;
  if (typeof value.inference.available !== 'boolean') return false;
  if (value.latestTrace != null && !isObject(value.latestTrace)) return false;
  if (value.currentCycle != null) {
    if (!isObject(value.currentCycle)) return false;
    const cycle = value.currentCycle;
    if (typeof cycle.runId !== 'string' || typeof cycle.stationId !== 'string'
      || typeof cycle.disposition !== 'string' || typeof cycle.imagePending !== 'boolean') return false;
  }
  return isFiniteNumber(value.consecutiveNg);
}

/**
 * 只在追溯记录与当前周期 RunId 真正一致时才返回 trace。
 * 新周期图片/追溯尚未准备好时返回 null（界面显示“当前图片加载中”），绝不拿上一条记录顶替。
 */
export function traceForCurrentCycle(
  snapshot: Pick<OperatorConsoleSnapshot, 'currentCycle' | 'latestTrace'>,
): OperatorTrace | null {
  const cycle = snapshot.currentCycle;
  if (cycle) {
    return snapshot.latestTrace && snapshot.latestTrace.runId === cycle.runId ? snapshot.latestTrace : null;
  }
  return snapshot.latestTrace ?? null;
}

/** 快照是否过期（用于网络中断/长时间未刷新的显式过期状态）。 */
export function isSnapshotStale(capturedAt: string | null | undefined, nowMs: number = Date.now(), maxAgeMs = 60_000): boolean {
  if (!capturedAt) return true;
  const parsed = Date.parse(capturedAt);
  return !Number.isFinite(parsed) || nowMs - parsed > maxAgeMs;
}

/** OK/NG/REVIEW/ERROR 与操作员语义的稳定映射。 */
export function outcomeFromDisposition(disposition: string | null | undefined): InspectionOutcome {
  switch ((disposition ?? '').trim().toUpperCase()) {
    case 'OK': return 'Pass';
    case 'NG': return 'Fail';
    case 'REVIEW': return 'Uncertain';
    case 'ERROR': return 'Error';
    default: return 'Unknown';
  }
}

export function countOutcomes(traces: readonly OperatorTraceSummary[]): OutcomeCounts {
  const counts: OutcomeCounts = { pass: 0, fail: 0, uncertain: 0, error: 0, unknown: 0, total: traces.length };
  for (const trace of traces) {
    switch (outcomeFromDisposition(trace.disposition)) {
      case 'Pass': counts.pass++; break;
      case 'Fail': counts.fail++; break;
      case 'Uncertain': counts.uncertain++; break;
      case 'Error': counts.error++; break;
      default: counts.unknown++; break;
    }
  }
  return counts;
}

/** 最近记录按时间倒序；遇到第一条非 NG 即停止。 */
export function consecutiveNgCount(traces: readonly OperatorTraceSummary[]): number {
  let count = 0;
  for (const trace of traces) {
    if (outcomeFromDisposition(trace.disposition) !== 'Fail') break;
    count++;
  }
  return count;
}

/** 良率只按已完成的 OK + NG 计算；全部是 ERROR/REVIEW 时返回 null（显示 — 而不是 0%）。 */
export function yieldPercent(status: Pick<ProductionStationStatus, 'okCount' | 'ngCount'>): number | null {
  const judged = status.okCount + status.ngCount;
  return judged > 0 ? (status.okCount / judged) * 100 : null;
}

/** 一次直接通过率 = OK / 总周期数（REVIEW/UNKNOWN 不计入 OK）。 */
export function firstPassYieldPercent(status: Pick<ProductionStationStatus, 'okCount' | 'cycleCount' | 'qualityMetrics'>): number | null {
  if (status.qualityMetrics && status.qualityMetrics.firstPassYield !== null && status.qualityMetrics.firstPassYield !== undefined) {
    return status.qualityMetrics.firstPassYield * 100;
  }
  return status.cycleCount > 0 ? (status.okCount / status.cycleCount) * 100 : null;
}

function summaryNumber(summary: Record<string, unknown>, ...keys: string[]): number | null {
  for (const key of keys) {
    const raw = summary[key];
    if (isFiniteNumber(raw)) return raw;
    if (typeof raw === 'string' && raw.trim() !== '' && Number.isFinite(Number(raw))) return Number(raw);
  }
  return null;
}

function summaryText(summary: Record<string, unknown>, ...keys: string[]): string {
  for (const key of keys) {
    const raw = summary[key];
    if (typeof raw === 'string' && raw.trim() !== '') return raw.trim();
  }
  return '';
}

function summaryBoolean(summary: Record<string, unknown>, ...keys: string[]): boolean | null {
  for (const key of keys) {
    const raw = summary[key];
    if (typeof raw === 'boolean') return raw;
    if (raw === 'true') return true;
    if (raw === 'false') return false;
  }
  return null;
}

export function isMeasurementNode(nodeType: string | null | undefined): boolean {
  const type = (nodeType ?? '').toLowerCase();
  return type.startsWith('measure.') || type.startsWith('tolerance.') || type === 'jlvision.measure1d';
}

/**
 * 从最新一次运行的逐节点报告中提取统一测量契约字段。
 * 统一契约见后端 MeasurementResultContract：value / unit / nominal / tolerance / deviation / passed / found。
 */
export function extractMeasurements(reports: readonly NodeRunReport[], limit = 100): MeasurementRow[] {
  const rows: MeasurementRow[] = [];
  for (const report of reports) {
    if (!isMeasurementNode(report.nodeType)) continue;
    const summary = (report.summary ?? {}) as Record<string, unknown>;
    const value = summaryNumber(summary, 'value', 'measuredValue');
    const nominal = summaryNumber(summary, 'nominal');
    const tolerance = summaryNumber(summary, 'tolerance');
    const lower = summaryNumber(summary, 'lowerLimit', 'lsl')
      ?? (nominal !== null && tolerance !== null ? nominal - tolerance : null);
    const upper = summaryNumber(summary, 'upperLimit', 'usl')
      ?? (nominal !== null && tolerance !== null ? nominal + tolerance : null);
    const deviation = summaryNumber(summary, 'deviation')
      ?? (value !== null && nominal !== null ? value - nominal : null);
    const residualRms = summaryNumber(summary, 'residualRms');
    const coverageRatio = summaryNumber(summary, 'coverageRatio');
    rows.push({
      nodeId: report.nodeId,
      nodeType: report.nodeType,
      label: summaryText(summary, 'name', 'label') || report.nodeId,
      value,
      nominal,
      lower,
      upper,
      deviation,
      unit: summaryText(summary, 'unit'),
      passed: summaryBoolean(summary, 'passed'),
      found: summaryBoolean(summary, 'found'),
      qualityGrade: summaryText(summary, 'qualityGrade') || null,
      reasonCode: summaryText(summary, 'reasonCode') || null,
      residualRms,
      coverageRatio,
      qualityScore: summaryNumber(summary, 'qualityScore'),
      inlierCount: summaryNumber(summary, 'inlierCount'),
      sampleCount: summaryNumber(summary, 'sampleCount'),
      calibrationStatus: summaryText(summary, 'calibrationStatus') || null,
      uncertainty: summaryNumber(summary, 'uncertainty'),
      decision: summaryText(summary, 'decision') || null,
      isReliable: summaryBoolean(summary, 'isReliable'),
      conditionsMet: summaryBoolean(summary, 'conditionsMet'),
      requiresManualReview: summaryBoolean(summary, 'requiresManualReview'),
      failureReason: summaryText(summary, 'failureReason') || null,
      fitResidual: summaryNumber(summary, 'fitResidual') ?? residualRms,
      inlierRatio: summaryNumber(summary, 'inlierRatio'),
      edgeStrength: summaryNumber(summary, 'edgeStrength'),
      coverage: summaryNumber(summary, 'coverage') ?? coverageRatio,
      calibrationId: summaryText(summary, 'calibrationId') || null,
      calibrationVersion: summaryText(summary, 'calibrationVersion') || null,
      uncertaintyKind: summaryText(summary, 'uncertaintyKind') || null,
    });
    if (rows.length >= limit) break;
  }
  return rows;
}

function isLightAsset(asset: AssetHealthSnapshot): boolean {
  const text = `${asset.id} ${asset.name} ${asset.driver}`.toLowerCase();
  return /(light|lamp|illum)/.test(text)
    || text.includes('\u5149\u6e90')
    || text.includes('\u7167\u660e');
}

function assetRow(category: EquipmentCategory, asset: AssetHealthSnapshot): EquipmentRow {
  return {
    category,
    id: asset.id,
    name: asset.name || asset.id,
    level: asset.level,
    state: asset.state || asset.level,
    detail: asset.error || asset.activity || asset.driver,
    connected: asset.connected,
    updatedAt: asset.updatedAt,
  };
}

function emptyRow(category: EquipmentCategory): EquipmentRow {
  return {
    category,
    id: `${category}-not-configured`,
    name: '',
    level: 'NotConfigured',
    state: 'NotConfigured',
    detail: '',
    connected: false,
  };
}

/**
 * 设备状态区固定展示四类：相机、PLC、光源、推理设备。
 * 没有对应资产的类别明确显示“未配置”，不能显示成“正常”——
 * 这是现场验收时最容易误判的一点。
 */
export function buildEquipmentRows(
  assets: readonly AssetHealthSnapshot[],
  inference: InferenceStatus,
): EquipmentRow[] {
  const cameras = assets
    .filter((asset) => asset.kind === 'Camera')
    .map((asset) => assetRow('Camera', asset));
  const plc = assets
    .filter((asset) => asset.kind === 'Device' && !isLightAsset(asset))
    .map((asset) => assetRow('Plc', asset));
  const lights = assets
    .filter((asset) => asset.kind === 'Device' && isLightAsset(asset))
    .map((asset) => assetRow('Light', asset));
  const inferenceRow: EquipmentRow = {
    category: 'Inference',
    id: 'inference',
    name: inference.backend,
    level: inference.available ? 'Healthy' : 'Faulted',
    state: inference.available ? 'Ready' : 'Unavailable',
    detail: `${inference.version} · ${inference.detail}`,
    connected: inference.available,
  };
  return [
    ...(cameras.length > 0 ? cameras : [emptyRow('Camera')]),
    ...(plc.length > 0 ? plc : [emptyRow('Plc')]),
    ...(lights.length > 0 ? lights : [emptyRow('Light')]),
    inferenceRow,
  ];
}

export function overallEquipmentLevel(rows: readonly EquipmentRow[]): AssetHealthLevel {
  if (rows.some((row) => row.level === 'Faulted' || row.level === 'Offline')) return 'Faulted';
  if (rows.some((row) => row.level === 'Degraded')) return 'Degraded';
  // 未配置不是正常：少了相机/PLC/光源/推理设备中的任何一类，
  // 顶部状态栏必须显示未知，迫使现场在验收时补齐而不是默认放行。
  if (rows.some((row) => row.level === 'NotConfigured' || row.level === 'Unknown')) return 'Unknown';
  return 'Healthy';
}
export interface RecipeDependencyDrift {
  kind: string;
  id: string;
  expected?: string | null;
  actual?: string | null;
  message: string;
}

export interface RecipeDependencyCheck {
  category: string;
  expectedItems: number;
  passed: boolean;
  drifts: RecipeDependencyDrift[];
}

export interface RecipeSwitchCheck {
  compatible: boolean;
  jobId: string;
  version: number;
  workflowHash?: string | null;
  manifestHash?: string | null;
  checks: RecipeDependencyCheck[];
  blockers: string[];
}

/** 换型预检响应校验：类别明细必须齐全，否则操作员会误以为"没显示就是通过"。 */
export function isRecipeSwitchCheck(value: unknown): value is RecipeSwitchCheck {
  if (!isObject(value) || typeof value.compatible !== 'boolean' || typeof value.jobId !== 'string'
    || !isFiniteNumber(value.version) || !Array.isArray(value.checks) || !Array.isArray(value.blockers)) return false;
  return value.checks.every((check) => isObject(check)
    && typeof check.category === 'string' && typeof check.passed === 'boolean'
    && isFiniteNumber(check.expectedItems) && Array.isArray(check.drifts));
}

export interface RecipeSwitchResult {
  check: RecipeSwitchCheck;
  status: ProductionStationStatus;
  config: ProductionRuntimeConfigSummary;
}

export function isRecipeSwitchResult(value: unknown): value is RecipeSwitchResult {
  return isObject(value) && isRecipeSwitchCheck(value.check) && isObject(value.status);
}