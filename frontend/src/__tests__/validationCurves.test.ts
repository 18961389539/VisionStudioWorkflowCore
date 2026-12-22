import { describe, expect, it } from 'vitest';
import {
  buildAcceptanceSummary,
  buildCurvePath,
  confusionMatrixRows,
  formatPercent,
  prCoordinates,
  rocCoordinates,
  type ValidationCurveData,
} from '../domain/validationCurves';

const data = (): ValidationCurveData => ({
  metrics: {
    total: 100,
    truePositive: 30,
    falsePositive: 5,
    trueNegative: 60,
    falseNegative: 5,
    accuracy: 0.9,
    missRate: 0.1429,
    falseAlarmRate: 0.0769,
    precision: 0.8571,
    recall: 0.8571,
    f1: 0.8571,
    invalid: 2,
  },
  roc: [
    { threshold: 1, falsePositiveRate: 0, truePositiveRate: 0 },
    { threshold: 0.5, falsePositiveRate: 0.1, truePositiveRate: 0.8 },
    { threshold: 0, falsePositiveRate: 1, truePositiveRate: 1 },
  ],
  pr: [
    { threshold: 0.5, recall: 0.8, precision: 0.9 },
    { threshold: 0, recall: 1, precision: 0.3 },
  ],
  rocAuc: 0.97,
});

describe('validationCurves', () => {
  it('maps ROC/PR rates to 0..1 curve coordinates', () => {
    const roc = rocCoordinates(data().roc);
    expect(roc[0]).toEqual({ x: 0, y: 0 });
    expect(roc[2]).toEqual({ x: 1, y: 1 });
    const pr = prCoordinates(data().pr);
    expect(pr[0]).toEqual({ x: 0.8, y: 0.9 });
  });

  it('builds an SVG path and handles insufficient points', () => {
    expect(buildCurvePath([{ x: 0, y: 0 }, { x: 1, y: 1 }])).toMatch(/^M /);
    expect(buildCurvePath([{ x: 0, y: 0 }])).toBe('');
  });

  it('builds the 2x2 confusion matrix', () => {
    const rows = confusionMatrixRows(data().metrics);
    expect(rows).toEqual([
      { label: '实际 NG', predictedNg: 30, predictedOk: 5 },
      { label: '实际 OK', predictedNg: 5, predictedOk: 60 },
    ]);
  });

  it('marks undefined rates as N/A', () => {
    expect(formatPercent(0, false)).toBe('N/A');
    expect(formatPercent(0.0123, true)).toBe('1.23%');
  });

  it('builds an exportable acceptance summary with matrix', () => {
    const markdown = buildAcceptanceSummary(data());
    expect(markdown).toContain('检测验收报告');
    expect(markdown).toContain('混淆矩阵');
    expect(markdown).toContain('ROC AUC: 0.9700');
  });
});