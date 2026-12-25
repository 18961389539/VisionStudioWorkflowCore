import { describe, expect, it } from 'vitest';
import { adaptiveIntervalMs } from '../pages/production/useProductionConsole';
import type { NodeRunReport } from '../domain/types';
import {
  buildEquipmentRows,
  consecutiveNgCount,
  countOutcomes,
  extractMeasurements,
  isMeasurementNode,
  isOperatorConsoleSnapshot,
  isRecipeSwitchCheck,
  outcomeFromDisposition,
  overallEquipmentLevel,
  yieldPercent,
  type AssetHealthSnapshot,
  type InferenceStatus,
  type OperatorConsoleSnapshot,
  type OperatorTraceSummary,
} from '../pages/production/productionConsole';

function trace(disposition: string): OperatorTraceSummary {
  return { runId: `run-${disposition}`, startedAt: '2026-12-22T08:00:00Z', disposition, totalDurationMs: 100 };
}

function report(nodeId: string, nodeType: string, summary: Record<string, unknown>): NodeRunReport {
  return { nodeId, nodeType, success: true, durationMs: 1, summary } as unknown as NodeRunReport;
}

function asset(partial: Partial<AssetHealthSnapshot> & Pick<AssetHealthSnapshot, 'kind' | 'id' | 'name'>): AssetHealthSnapshot {
  return {
    driver: 'test-driver',
    level: 'Healthy',
    state: 'Connected',
    connected: true,
    activity: 'idle',
    updatedAt: '2026-12-22T08:00:00Z',
    ...partial,
  };
}

const inference: InferenceStatus = { backend: 'ONNX Runtime', version: '1.20', available: true, detail: 'ready' };

const snapshot: OperatorConsoleSnapshot = {
  status: {
    stationId: 'default',
    state: 'Stopped',
    cycleCount: 10,
    okCount: 8,
    ngCount: 2,
    errorCount: 0,
    consecutiveFailures: 0,
    watchdogTrips: 0,
    lastDurationMs: 42.5,
    productionLocked: false,
  },
  config: { jobId: 'job-a' },
  latestTrace: null,
  recentTraces: [trace('NG'), trace('NG'), trace('REVIEW'), trace('OK')],
  activeAlarms: [],
  alarmSummary: { activeCount: 0, criticalCount: 0, pendingCount: 0 },
  assets: [],
  inference,
  consecutiveNg: 2,
  capturedAt: '2026-12-22T08:00:00Z',
};

describe('productionConsole outcome and statistics', () => {
  it('maps OK/NG/REVIEW/ERROR to operator-facing outcomes', () => {
    expect(outcomeFromDisposition('ok')).toBe('Pass');
    expect(outcomeFromDisposition('NG')).toBe('Fail');
    expect(outcomeFromDisposition('review')).toBe('Uncertain');
    expect(outcomeFromDisposition('ERROR')).toBe('Error');
    expect(outcomeFromDisposition(undefined)).toBe('Unknown');
  });

  it('counts the latest window and consecutive NG', () => {
    const counts = countOutcomes(snapshot.recentTraces);
    expect(counts).toEqual({ pass: 1, fail: 2, uncertain: 1, error: 0, unknown: 0, total: 4 });
    expect(consecutiveNgCount(snapshot.recentTraces)).toBe(2);
    expect(consecutiveNgCount([trace('OK'), trace('NG')])).toBe(0);
  });

  it('keeps yield undefined when no part has been judged', () => {
    expect(yieldPercent({ okCount: 0, ngCount: 0 })).toBeNull();
    expect(yieldPercent({ okCount: 3, ngCount: 1 })).toBe(75);
  });
});

describe('productionConsole measurement extraction', () => {
  it('recognizes built-in measurement node families only', () => {
    expect(isMeasurementNode('measure.caliperWidth')).toBe(true);
    expect(isMeasurementNode('tolerance.position')).toBe(true);
    expect(isMeasurementNode('jlvision.measure1d')).toBe(true);
    expect(isMeasurementNode('defect.scratch')).toBe(false);
  });

  it('derives lower/upper limits from nominal and tolerance', () => {
    const rows = extractMeasurements([
      report('m1', 'measure.caliperWidth', {
        value: 10.02, nominal: 10, tolerance: 0.05, deviation: 0.02, unit: 'mm', passed: true, found: true,
      }),
      report('d1', 'defect.scratch', { value: 99 }),
    ]);
    expect(rows).toHaveLength(1);
    expect(rows[0].value).toBe(10.02);
    expect(rows[0].lower).toBeCloseTo(9.95);
    expect(rows[0].upper).toBeCloseTo(10.05);
    expect(rows[0].unit).toBe('mm');
    expect(rows[0].passed).toBe(true);
  });

  it('extracts quality evidence from the unified measurement contract', () => {
    const rows = extractMeasurements([
      report('m3', 'measure.fitCircle', {
        value: 10.013, nominal: 10, tolerance: 0.05, deviation: 0.013, unit: 'mm',
        qualityGrade: 'Uncertain', reasonCode: 'rmsExceeded', residualRms: 0.42,
        coverageRatio: 0.962, qualityScore: 0.93, inlierCount: 186, sampleCount: 200,
        calibrationStatus: 'Valid', uncertainty: 0.003, passed: false, found: true,
        decision: 'Review', isReliable: false, conditionsMet: false, requiresManualReview: true,
        failureReason: 'rmsExceeded', fitResidual: 0.42, inlierRatio: 0.93, edgeStrength: 0.75,
        coverage: 0.962, calibrationId: 'cal-1', calibrationVersion: '3', uncertaintyKind: 'AlgorithmEstimate',
      }),
    ]);
    expect(rows[0].qualityGrade).toBe('Uncertain');
    expect(rows[0].reasonCode).toBe('rmsExceeded');
    expect(rows[0].residualRms).toBe(0.42);
    expect(rows[0].coverageRatio).toBe(0.962);
    expect(rows[0].inlierCount).toBe(186);
    expect(rows[0].sampleCount).toBe(200);
    expect(rows[0].calibrationStatus).toBe('Valid');
    expect(rows[0].uncertainty).toBe(0.003);
    expect(rows[0].decision).toBe('Review');
    expect(rows[0].isReliable).toBe(false);
    expect(rows[0].conditionsMet).toBe(false);
    expect(rows[0].requiresManualReview).toBe(true);
    expect(rows[0].failureReason).toBe('rmsExceeded');
    expect(rows[0].fitResidual).toBe(0.42);
    expect(rows[0].inlierRatio).toBe(0.93);
    expect(rows[0].edgeStrength).toBe(0.75);
    expect(rows[0].coverage).toBe(0.962);
    expect(rows[0].calibrationId).toBe('cal-1');
    expect(rows[0].calibrationVersion).toBe('3');
    expect(rows[0].uncertaintyKind).toBe('AlgorithmEstimate');
  });

  it('keeps trust fields null for legacy traces and falls back to residual/coverage aliases', () => {
    const rows = extractMeasurements([
      report('legacy', 'measure.fitCircle', {
        value: 10.013, unit: 'mm', qualityGrade: 'Pass', residualRms: 0.42, coverageRatio: 0.9,
      }),
    ]);
    expect(rows[0].decision).toBeNull();
    expect(rows[0].isReliable).toBeNull();
    expect(rows[0].fitResidual).toBe(0.42);
    expect(rows[0].coverage).toBe(0.9);
    expect(rows[0].inlierRatio).toBeNull();
  });

  it('honours explicit limits and numeric strings from older traces', () => {
    const rows = extractMeasurements([
      report('m2', 'tolerance.position', {
        value: '1.25', lowerLimit: '1.20', upperLimit: '1.30', unit: 'mm', passed: 'false', found: 'true',
      }),
    ]);
    expect(rows[0].value).toBe(1.25);
    expect(rows[0].lower).toBe(1.2);
    expect(rows[0].upper).toBe(1.3);
    expect(rows[0].passed).toBe(false);
    expect(rows[0].found).toBe(true);
  });
});

describe('productionConsole equipment classification', () => {
  it('separates cameras, PLC devices and light assets, and never turns a missing category into healthy', () => {
    const rows = buildEquipmentRows([
      asset({ kind: 'Camera', id: 'cam-1', name: 'Camera 1' }),
      asset({ kind: 'Device', id: 'plc-1', name: 'S7 PLC', driver: 'S7NetPlusDeviceDriver' }),
      asset({ kind: 'Device', id: 'lamp-1', name: 'Ring Light', driver: 'light-controller' }),
    ], inference);
    expect(rows.filter((row) => row.category === 'Camera')).toHaveLength(1);
    expect(rows.filter((row) => row.category === 'Plc')).toHaveLength(1);
    expect(rows.filter((row) => row.category === 'Light')).toHaveLength(1);
    expect(rows.find((row) => row.category === 'Inference')?.level).toBe('Healthy');
    expect(overallEquipmentLevel(rows)).toBe('Healthy');

    const withoutLight = buildEquipmentRows([asset({ kind: 'Camera', id: 'cam-1', name: 'Camera 1' })], inference);
    expect(withoutLight.find((row) => row.category === 'Light')?.level).toBe('NotConfigured');
    expect(withoutLight.find((row) => row.category === 'Plc')?.level).toBe('NotConfigured');
  });
});

describe('productionConsole response validation', () => {
  it('accepts a complete snapshot and rejects missing safety fields', () => {
    expect(isOperatorConsoleSnapshot(snapshot)).toBe(true);
    expect(isOperatorConsoleSnapshot({
      ...snapshot,
      status: { ...snapshot.status, productionLocked: undefined },
    })).toBe(false);
    expect(isOperatorConsoleSnapshot({ ...snapshot, recentTraces: undefined })).toBe(false);
  });

  it('requires every recipe dependency category to carry a result', () => {
    const check = {
      compatible: true,
      jobId: 'job-a',
      version: 3,
      checks: [{ category: 'Camera', expectedItems: 1, passed: true, drifts: [] }],
      blockers: [],
    };
    expect(isRecipeSwitchCheck(check)).toBe(true);
    expect(isRecipeSwitchCheck({ ...check, checks: [{ category: 'Camera' }] })).toBe(false);
  });

  it('adapts polling interval by production state', () => {
    expect(adaptiveIntervalMs('Running', 3_000)).toBe(1_500);
    expect(adaptiveIntervalMs('Starting', 3_000)).toBe(1_500);
    expect(adaptiveIntervalMs('Stopped', 3_000)).toBe(5_000);
    expect(adaptiveIntervalMs('Faulted', 3_000)).toBe(5_000);
    expect(adaptiveIntervalMs(undefined, 3_000)).toBe(3_000);
  });
});