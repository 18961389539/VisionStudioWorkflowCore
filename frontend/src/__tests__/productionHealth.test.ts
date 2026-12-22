import { describe, expect, it } from 'vitest';
import { buildProductionHealth, overallLabel, renderHealthReport, type ProductionHealthInput } from '../domain/productionHealth';

const healthy = (): ProductionHealthInput => ({
  calibration: { total: 3, expired: 0, expiringSoon: 0, notYetValid: 0 },
  illumination: [{ lampId: 'L1', decayPercent: 2, risk: 'Normal' }],
  cameras: [{ stationId: 'S1', connected: true, actualFps: 30, targetFps: 30, droppedFrames: 0, frameTimeouts: 0 }],
  cycle: { totalAvgMs: 100, cycleTargetMs: 120, overTarget: false },
});

describe('productionHealth', () => {
  it('reports normal and a full score when everything is healthy', () => {
    const summary = buildProductionHealth(healthy());
    expect(summary.overall).toBe('normal');
    expect(summary.score).toBe(100);
    expect(summary.issues).toEqual([]);
  });

  it('escalates an expired calibration to critical', () => {
    const input = healthy();
    input.calibration.expired = 1;
    const summary = buildProductionHealth(input);
    expect(summary.overall).toBe('critical');
    expect(summary.score).toBe(75);
    expect(summary.issues.some((issue) => issue.code === 'calibration-expired')).toBe(true);
  });

  it('treats critical illumination and disconnected camera as critical', () => {
    const input = healthy();
    input.illumination = [{ lampId: 'L2', decayPercent: 25, risk: 'Critical' }];
    input.cameras = [{ stationId: 'S2', connected: false, actualFps: 0, droppedFrames: 5, frameTimeouts: 2 }];
    const summary = buildProductionHealth(input);
    expect(summary.overall).toBe('critical');
    expect(summary.issues.some((issue) => issue.code === 'illumination-critical')).toBe(true);
    expect(summary.issues.some((issue) => issue.code === 'camera-disconnected')).toBe(true);
  });

  it('aggregates warnings for expiring calibration and cycle overrun', () => {
    const input = healthy();
    input.calibration.expiringSoon = 1;
    input.cycle = { totalAvgMs: 150, cycleTargetMs: 120, overTarget: true };
    const summary = buildProductionHealth(input);
    expect(summary.overall).toBe('warning');
    expect(summary.score).toBe(80);
    expect(summary.issues.some((issue) => issue.code === 'cycle-over')).toBe(true);
  });

  it('renders an exportable health report', () => {
    const input = healthy();
    input.calibration.expired = 1;
    const markdown = renderHealthReport(buildProductionHealth(input), new Date('2026-12-22T00:00:00Z'));
    expect(markdown).toContain('产线健康报告');
    expect(markdown).toContain('总体状态: 严重');
    expect(markdown).toContain('1 个标定已过期');
    expect(overallLabel('warning')).toBe('预警');
  });
});