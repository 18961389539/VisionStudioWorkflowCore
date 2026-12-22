import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ValidationCurvePanel } from '../components/ValidationCurvePanel';
import type { ValidationCurveData } from '../domain/validationCurves';

afterEach(() => cleanup());

const data: ValidationCurveData = {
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
    { threshold: 0, falsePositiveRate: 1, truePositiveRate: 1 },
  ],
  pr: [
    { threshold: 0.5, recall: 0.8, precision: 0.9 },
    { threshold: 0, recall: 1, precision: 0.3 },
  ],
  rocAuc: 0.97,
};

describe('ValidationCurvePanel', () => {
  it('renders ROC/PR curves, confusion matrix and AUC', () => {
    render(<ValidationCurvePanel data={data} />);
    expect(screen.getByText('混淆矩阵')).toBeTruthy();
    expect(screen.getByTestId('roc-curve')).toBeTruthy();
    expect(screen.getByTestId('pr-curve')).toBeTruthy();
    expect(screen.getAllByText('ROC AUC').length).toBeGreaterThan(0);
    expect(screen.getByText('实际 NG')).toBeTruthy();
  });

  it('exports an acceptance report through the callback', () => {
    const onExport = vi.fn();
    render(<ValidationCurvePanel data={data} onExport={onExport} />);
    fireEvent.click(screen.getByRole('button', { name: '导出验收报告' }));
    expect(onExport).toHaveBeenCalledTimes(1);
    expect(onExport.mock.calls[0][0]).toContain('检测验收报告');
  });
});