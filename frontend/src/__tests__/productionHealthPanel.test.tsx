import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ProductionHealthPanel } from '../components/ProductionHealthPanel';
import type { ProductionHealthInput } from '../domain/productionHealth';

afterEach(() => cleanup());

const input: ProductionHealthInput = {
  calibration: { total: 3, expired: 1, expiringSoon: 1, notYetValid: 0 },
  illumination: [{ lampId: 'L1', decayPercent: 25, risk: 'Critical' }],
  cameras: [{ stationId: 'S1', connected: true, actualFps: 28, targetFps: 30, droppedFrames: 2, frameTimeouts: 1 }],
  cycle: { totalAvgMs: 150, cycleTargetMs: 120, overTarget: true },
};

describe('ProductionHealthPanel', () => {
  it('renders overall health, four dimension cards and the issue table', () => {
    render(<ProductionHealthPanel input={input} />);
    expect(screen.getByText('产线健康：严重')).toBeTruthy();
    expect(screen.getByText('标定到期')).toBeTruthy();
    expect(screen.getByText('光源衰减')).toBeTruthy();
    expect(screen.getByText('相机健康')).toBeTruthy();
    expect(screen.getByText('生产节拍')).toBeTruthy();
    expect(screen.getByText(/标定已过期/)).toBeTruthy();
  });

  it('exports a health report through the callback', () => {
    const onExport = vi.fn();
    render(<ProductionHealthPanel input={input} onExport={onExport} />);
    fireEvent.click(screen.getByRole('button', { name: '导出健康报告' }));
    expect(onExport).toHaveBeenCalledTimes(1);
    expect(onExport.mock.calls[0][0]).toContain('产线健康报告');
  });
});