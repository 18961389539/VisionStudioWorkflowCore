import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import WorldPlanePanel from '../components/WorldPlanePanel';

describe('WorldPlanePanel', () => {
  it('estimates the output grid and physical field of view with a plane grid', () => {
    render(<WorldPlanePanel nodeType="jlvision.worldPlaneDirect"
      parameters={{ width: 100, height: 100, pixelSize: 0.1, unit: 'mm' }} onChange={vi.fn()} />);
    expect(screen.getByTestId('world-plane-estimate').textContent).toContain('输出 100 × 100');
    expect(screen.getByTestId('world-plane-estimate').textContent).toContain('视场 10 × 10 mm');
    expect(screen.getByText(/网格 2 mm \/ 格/)).toBeTruthy();
    expect(screen.getByText(/图像采样间距/)).toBeTruthy();
  });

  it('warns before the 100 MP budget and offers a pitch-preserving fix', () => {
    const onChange = vi.fn();
    render(<WorldPlanePanel nodeType="jlvision.worldPlaneMap" parameters={{ width: 16384, height: 16384, pixelSize: 0.1, unit: 'mm' }}
      disabled={false} onChange={onChange} />);
    expect(screen.getByText(/超过 100 MP 预算/)).toBeTruthy();
    expect(screen.getByText(/提高到至少/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '应用预算建议' }));
    expect(onChange).toHaveBeenCalledWith('pixelSize', expect.any(Number));
    expect(onChange.mock.calls.some(([key, value]) => key === 'width' && Number(value) < 16384)).toBe(true);
    expect(onChange.mock.calls.some(([key, value]) => key === 'height' && Number(value) < 16384)).toBe(true);
  });

  it('keeps contour projection and map reference explanations distinct', () => {
    const { unmount } = render(<WorldPlanePanel nodeType="jlvision.worldPlaneApply" parameters={{}} onChange={vi.fn()} />);
    expect(screen.getByText(/mapRef 携带/)).toBeTruthy();
    unmount();
    render(<WorldPlanePanel nodeType="jlvision.worldPlaneContour" parameters={{ unit: 'mm' }} onChange={vi.fn()} />);
    expect(screen.getByText(/不使用 pixelSize 采样网格/)).toBeTruthy();
  });

  it('reports the valid mask from the run result', () => {
    render(<WorldPlanePanel nodeType="jlvision.worldPlaneDirect" parameters={{ width: 32, height: 32, pixelSize: 0.1, unit: 'mm' }}
      onChange={vi.fn()} validRatio={0.75} validLabel="有效区 75.0% · 源图外 25.0%" />);
    expect(screen.getByText(/75\.0% 有效/)).toBeTruthy();
    expect(screen.getByText(/源图外/)).toBeTruthy();
  });
});
