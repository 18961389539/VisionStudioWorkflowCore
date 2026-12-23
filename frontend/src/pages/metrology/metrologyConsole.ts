import type { MessageKey } from '../../i18n';

/**
 * 计量中心前端数据模型与纯函数。
 *
 * 枚举值来自后端 AlgorithmOutcome：Pass / Fail / Uncertain / Invalid / Error / Skipped。
 * 这里不依赖 React，CSV 解析、等级颜色与证据说明都能在单元测试中直接验证。
 * 所有用户可见文案以 MessageKey 表达，由页面 t() 渲染，避免英文模式下残留中文。
 */

export type MetrologyStudyType =
  | 'Repeatability'
  | 'GageRr'
  | 'Bias'
  | 'Linearity'
  | 'Stability'
  | 'LoadingRepeatability'
  | 'GaugeCapability'
  | 'ProcessCapability'
  | 'UncertaintyBudget'
  | 'Guardband';

export type UncertaintyDistribution = 'Normal' | 'Rectangular' | 'Triangular' | 'UShaped';
export type GuardbandRule = 'Iso14253_1' | 'AsmeB89_7_3_1' | 'IlacG8' | 'SimpleAcceptance' | 'CustomMultiplier';

export interface UncertaintyBudgetComponentInput {
  name: string;
  category: string;
  distribution: UncertaintyDistribution;
  halfWidthOrStdDev: number;
  sensitivityCoefficient?: number;
  degreesOfFreedom?: number;
  divisor?: number;
}

export interface UncertaintyBudgetComponentResult {
  name: string;
  category: string;
  distribution: UncertaintyDistribution;
  halfWidthOrStdDev: number;
  divisor: number;
  sensitivityCoefficient: number;
  standardUncertainty: number;
  varianceContribution: number;
  contributionPercent: number;
  degreesOfFreedom: number;
}

export type MetrologyAcquisitionMode = 'FixedImageRepeat' | 'LiveReacquire';
export type MetrologyStudyStatus = 'Completed' | 'Invalid';

export interface MetrologySample {
  index: number;
  value: number;
  reference?: number | null;
  appraiser?: string | null;
  part?: string | null;
  trial?: number | null;
  load?: string | null;
  captureId?: string | null;
  imageHash?: string | null;
  measuredAt?: string | null;
}

export interface MetrologyEquipmentContext {
  stationId?: string | null;
  cameraId?: string | null;
  cameraModel?: string | null;
  lensModel?: string | null;
  calibrationId?: string | null;
  calibrationVersion?: number | null;
  calibrationStatus?: string | null;
  jobId?: string | null;
  recipeVersion?: number | null;
  workflowHash?: string | null;
  algorithmBackend?: string | null;
  algorithmVersion?: string | null;
  softwareVersion?: string | null;
}

export interface MetrologyChartPoint {
  x: number;
  y: number;
  label?: string | null;
  y2?: number | null;
  lower?: number | null;
  upper?: number | null;
}

export interface MetrologyChartSeries {
  name: string;
  points: MetrologyChartPoint[];
  style?: string | null;
}

export interface MetrologyChartReferenceLine {
  name: string;
  value: number;
  axis?: string | null;
}

export interface MetrologyChart {
  key: string;
  title: string;
  kind: string;
  xLabel?: string | null;
  yLabel?: string | null;
  series?: MetrologyChartSeries[] | null;
  referenceLines?: MetrologyChartReferenceLine[] | null;
  summary?: string | null;
}

export interface MetrologyLinearityReferenceSummary {
  reference: number;
  replicates: number;
  meanMeasured: number;
  meanBias: number;
  stdDev: number;
}

export interface MetrologyStatistics {
  sampleCount: number;
  mean: number;
  standardDeviation: number;
  minimum: number;
  maximum: number;
  range: number;
  bias?: number | null;
  biasPercent?: number | null;
  repeatabilityStdDev?: number | null;
  expandedUncertainty?: number | null;
  totalError?: number | null;
  percentTolerance?: number | null;
  grr?: number | null;
  percentGrr?: number | null;
  reproducibility?: number | null;
  distinctCategories?: number | null;
  slope?: number | null;
  rSquared?: number | null;
  outOfControlSubgroups?: number | null;
  detail?: string | null;
  unit?: string | null;
  coverageFactor?: number | null;
  grrStandardDeviation?: number | null;
  reproducibilityStdDev?: number | null;
  percentEv?: number | null;
  percentAv?: number | null;
  percentPv?: number | null;
  measurementResolution?: number | null;
  resolutionAdequate?: boolean | null;
  resolutionVerdict?: string | null;
  intercept?: number | null;
  slopeCiLow?: number | null;
  slopeCiHigh?: number | null;
  slopeStandardError?: number | null;
  residualStandardDeviation?: number | null;
  maxAbsResidual?: number | null;
  meanBias?: number | null;
  referenceRange?: number | null;
  distinctReferences?: number | null;
  missingReferenceSamples?: number | null;
  minReplicatesPerReference?: number | null;
  linearityReferences?: MetrologyLinearityReferenceSummary[] | null;
  orderingBasis?: string | null;
  periodOrder?: string[] | null;
  charts?: MetrologyChart[] | null;
  cg?: number | null;
  cgk?: number | null;
  cp?: number | null;
  cpk?: number | null;
  cpu?: number | null;
  cpl?: number | null;
  combinedUncertainty?: number | null;
  effectiveDegreesOfFreedom?: number | null;
  typeAVariancePercent?: number | null;
  typeBVariancePercent?: number | null;
  uncertaintyComponents?: UncertaintyBudgetComponentResult[] | null;
  acceptanceLower?: number | null;
  acceptanceUpper?: number | null;
  rejectionLower?: number | null;
  rejectionUpper?: number | null;
  guardbandWidth?: number | null;
  tur?: number | null;
  guardbandVerdict?: string | null;
  conformantCount?: number | null;
  reviewCount?: number | null;
  nonConformantCount?: number | null;
}

export interface MetrologyEvidence {
  distinctCaptureIds: number;
  distinctImageHashes: number;
  reacquisitionProven: boolean;
  status: string;
  message: string;
}

export interface MetrologyStudySummary {
  id: string;
  name: string;
  studyType: MetrologyStudyType;
  acquisitionMode: MetrologyAcquisitionMode;
  status: MetrologyStudyStatus;
  qualityGrade: string;
  reasonCode: string;
  sampleCount: number;
  percentGrr?: number | null;
  percentTolerance?: number | null;
  createdAt: string;
}

export interface MetrologyStudy extends MetrologyStudySummary {
  referenceValue?: number | null;
  tolerance?: number | null;
  lowerLimit?: number | null;
  upperLimit?: number | null;
  accuracyRequirement?: number | null;
  accuracyClaim: string;
  samples: MetrologySample[];
  equipment: MetrologyEquipmentContext;
  statistics: MetrologyStatistics;
  evidence: MetrologyEvidence;
  notes?: string | null;
  createdBy: string;
  completedAt: string;
}

export interface MetrologyStudyRequest {
  name: string;
  studyType: MetrologyStudyType;
  acquisitionMode: MetrologyAcquisitionMode;
  samples: MetrologySample[];
  referenceValue?: number | null;
  tolerance?: number | null;
  lowerLimit?: number | null;
  upperLimit?: number | null;
  accuracyRequirement?: number | null;
  equipment?: MetrologyEquipmentContext;
  notes?: string | null;
  unit?: string | null;
  periodOrder?: string[] | null;
  gaugeStudySigma?: number | null;
  gaugeToleranceShare?: number | null;
  uncertaintyComponents?: UncertaintyBudgetComponentInput[] | null;
  coverageFactor?: number | null;
  guardbandRule?: GuardbandRule | null;
  guardbandMultiplier?: number | null;
  expandedUncertainty?: number | null;
}

const chartTitleKeys: Record<string, MessageKey> = {
  histogram: 'metrology.chart.histogram',
  timeDrift: 'metrology.chart.timeDrift',
  xbar: 'metrology.chart.xbar',
  range: 'metrology.chart.range',
  biasTrend: 'metrology.chart.biasTrend',
  linearityRegression: 'metrology.chart.linearityRegression',
  linearityBias: 'metrology.chart.linearityBias',
  operatorComparison: 'metrology.chart.operatorComparison',
  grrContribution: 'metrology.chart.grrContribution',
  loadingError: 'metrology.chart.loadingError',
  uncertaintyContribution: 'metrology.chart.uncertaintyContribution',
  guardbandDecision: 'metrology.chart.guardbandDecision',
};

export function chartTitleKey(key: string): MessageKey | null {
  return chartTitleKeys[key] ?? null;
}

export const studyTypes: readonly MetrologyStudyType[] = [
  'Repeatability',
  'GageRr',
  'Bias',
  'Linearity',
  'Stability',
  'LoadingRepeatability',
  'GaugeCapability',
  'ProcessCapability',
  'UncertaintyBudget',
  'Guardband',
];

export const studyTypeKeys: Record<MetrologyStudyType, { label: MessageKey; hint: MessageKey }> = {
  Repeatability: { label: 'metrology.studyType.repeatability', hint: 'metrology.studyType.repeatability.hint' },
  GageRr: { label: 'metrology.studyType.gageRr', hint: 'metrology.studyType.gageRr.hint' },
  Bias: { label: 'metrology.studyType.bias', hint: 'metrology.studyType.bias.hint' },
  Linearity: { label: 'metrology.studyType.linearity', hint: 'metrology.studyType.linearity.hint' },
  Stability: { label: 'metrology.studyType.stability', hint: 'metrology.studyType.stability.hint' },
  LoadingRepeatability: {
    label: 'metrology.studyType.loadingRepeatability',
    hint: 'metrology.studyType.loadingRepeatability.hint',
  },
  GaugeCapability: { label: 'metrology.studyType.gaugeCapability', hint: 'metrology.studyType.gaugeCapability.hint' },
  ProcessCapability: { label: 'metrology.studyType.processCapability', hint: 'metrology.studyType.processCapability.hint' },
  UncertaintyBudget: { label: 'metrology.studyType.uncertaintyBudget', hint: 'metrology.studyType.uncertaintyBudget.hint' },
  Guardband: { label: 'metrology.studyType.guardband', hint: 'metrology.studyType.guardband.hint' },
};

export const acquisitionModeKeys: Record<MetrologyAcquisitionMode, { label: MessageKey; hint: MessageKey }> = {
  LiveReacquire: { label: 'metrology.acquisition.live', hint: 'metrology.acquisition.live.hint' },
  FixedImageRepeat: { label: 'metrology.acquisition.fixed', hint: 'metrology.acquisition.fixed.hint' },
};

export type MetrologyParseErrorCode = 'empty' | 'invalidNumber' | 'invalidReference' | 'invalidTrial' | 'partial';

export interface MetrologyParseError {
  code: MetrologyParseErrorCode;
  line?: number;
  raw?: string;
}

export interface ParsedSamples {
  samples: MetrologySample[];
  errors: MetrologyParseError[];
}

/**
 * 解析样本输入：支持纯数值列（每行一个值）或带表头 CSV：
 * `value,captureId,imageHash,appraiser,part,trial,load,reference`
 * index 按输入顺序自动生成；重复/缺失的必需列由后端再次校验。
 */
export function parseSamplesCsv(text: string): ParsedSamples {
  const lines = text.split(/\r?\n/).map((line) => line.trim()).filter((line) => line.length > 0 && !line.startsWith('#'));
  const errors: MetrologyParseError[] = [];
  if (lines.length === 0) return { samples: [], errors: [{ code: 'empty' }] };

  const first = lines[0].toLowerCase();
  const hasHeader = first.includes('value') && /[a-z]/.test(first);
  const header = hasHeader ? lines.shift()!.split(',').map((cell) => cell.trim().toLowerCase()) : null;
  const samples: MetrologySample[] = [];
  const startedAt = lines.length;
  lines.forEach((line, lineIndex) => {
    const cells = line.split(',').map((cell) => cell.trim());
    const read = (name: string): string | undefined => {
      if (!header) return undefined;
      const position = header.indexOf(name.toLowerCase());
      return position >= 0 ? cells[position] : undefined;
    };
    const rawValue = header ? read('value') : cells[0];
    const value = Number(rawValue);
    if (rawValue === undefined || rawValue === '' || !Number.isFinite(value)) {
      errors.push({ code: 'invalidNumber', line: lineIndex + 1, raw: line });
      return;
    }
    const referenceRaw = read('reference');
    const trialRaw = read('trial');
    const reference = referenceRaw === undefined || referenceRaw === '' ? undefined : Number(referenceRaw);
    const trial = trialRaw === undefined || trialRaw === '' ? undefined : Number(trialRaw);
    if (reference !== undefined && !Number.isFinite(reference)) errors.push({ code: 'invalidReference', line: lineIndex + 1 });
    if (trial !== undefined && !Number.isFinite(trial)) errors.push({ code: 'invalidTrial', line: lineIndex + 1 });
    samples.push({
      index: samples.length,
      value,
      reference: reference !== undefined && Number.isFinite(reference) ? reference : undefined,
      appraiser: read('appraiser') || undefined,
      part: read('part') || undefined,
      trial: trial !== undefined && Number.isFinite(trial) ? trial : undefined,
      load: read('load') || undefined,
      captureId: (read('captureid') ?? read('capture_id') ?? (!header && cells.length > 1 ? cells[1] : '')) || undefined,
      imageHash: (read('imagehash') ?? read('image_hash')) || undefined,
    });
  });
  if (samples.length === 0 && errors.length === 0) errors.push({ code: 'empty' });
  if (samples.length > 0 && samples.length < startedAt) {
    errors.push({ code: 'partial', line: samples.length, raw: String(startedAt) });
  }
  return { samples, errors };
}

const gradeKeys: Record<string, MessageKey> = {
  Pass: 'metrology.grade.pass',
  Fail: 'metrology.grade.fail',
  Uncertain: 'metrology.grade.uncertain',
  Invalid: 'metrology.grade.invalid',
  Error: 'metrology.grade.error',
  Skipped: 'metrology.grade.skipped',
};

export function gradeKey(grade: string | null | undefined): MessageKey | null {
  return grade ? (gradeKeys[grade] ?? null) : null;
}

const gradeColors: Record<string, string> = {
  Pass: 'green',
  Fail: 'red',
  Uncertain: 'orange',
  Invalid: 'purple',
  Error: 'volcano',
  Skipped: 'default',
};

export function gradeColor(grade: string | null | undefined): string {
  return gradeColors[grade ?? ''] ?? 'default';
}



export function formatMeasure(value: number | null | undefined): string {
  if (value === null || value === undefined || !Number.isFinite(value)) return '—';
  const abs = Math.abs(value);
  if (abs > 0 && abs < 0.001) return value.toExponential(2);
  // 小量（如 σ_GRR、斜率标准误）保留 4 位有效数字，避免被 3 位小数截成 0.002 与报告/Excel 不一致。
  if (abs > 0 && abs < 0.01) return Number(value.toPrecision(4)).toString();
  return value.toFixed(3);
}

export function isMetrologyStudySummary(value: unknown): value is MetrologyStudySummary {
  if (typeof value !== 'object' || value === null) return false;
  const record = value as Record<string, unknown>;
  return typeof record.id === 'string'
    && typeof record.name === 'string'
    && typeof record.studyType === 'string'
    && typeof record.acquisitionMode === 'string'
    && typeof record.qualityGrade === 'string'
    && typeof record.sampleCount === 'number';
}

export function isMetrologyStudy(value: unknown): value is MetrologyStudy {
  if (!isMetrologyStudySummary(value)) return false;
  const record = value as unknown as Record<string, unknown>;
  return Array.isArray(record.samples)
    && typeof record.equipment === 'object' && record.equipment !== null
    && typeof record.statistics === 'object' && record.statistics !== null
    && typeof record.evidence === 'object' && record.evidence !== null
    && typeof record.accuracyClaim === 'string';
}