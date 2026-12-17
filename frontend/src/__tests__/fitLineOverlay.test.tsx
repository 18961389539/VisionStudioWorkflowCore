import { render } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { OverlayShape } from '../components/imageViewerUtils';

const drawn = vi.hoisted(() => ({ lines: [] as Array<{ stroke?: string; fill?: string; closed?: boolean }> }));

vi.mock('react-konva', () => ({
  Group: ({ children }: { children?: React.ReactNode }) => <>{children}</>,
  Line: (props: { stroke?: string; fill?: string; closed?: boolean }) => {
    drawn.lines.push({ stroke: props.stroke, fill: props.fill, closed: props.closed });
    return null;
  },
  Circle: () => null,
  Rect: () => null,
  Shape: () => null,
  Text: () => null,
  Arrow: () => null,
  Image: () => null,
  Layer: () => null,
  Stage: () => null,
}));

describe('measure.fitLine overlays', () => {
  it('renders inliers, outliers and the residual band with distinct styles', () => {
    drawn.lines.length = 0;
    const overlays = [
      { id: 'fitline-inlier-1', type: 'Point' as const, x: 1, y: 2, stroke: '#52c41a', strokeWidth: 2 },
      { id: 'fitline-outlier-5', type: 'Point' as const, x: 40, y: 100, stroke: '#f5222d', strokeWidth: 3 },
      {
        id: 'fitline-error-band', type: 'Polygon' as const,
        points: [{ x: 0, y: 1 }, { x: 10, y: 1 }, { x: 10, y: -1 }, { x: 0, y: -1 }],
        stroke: '#91d5ff', strokeWidth: 1, fill: 'rgba(145, 213, 255, 0.18)'
      }
    ];
    render(<>{overlays.map((overlay) => <OverlayShape key={overlay.id} overlay={overlay} scale={1} />)}</>);

    expect(drawn.lines.filter((line) => line.stroke === '#52c41a')).toHaveLength(2);
    expect(drawn.lines.filter((line) => line.stroke === '#f5222d')).toHaveLength(2);
    expect(drawn.lines).toContainEqual({ stroke: '#91d5ff', fill: 'rgba(145, 213, 255, 0.18)', closed: true });
  });
});
