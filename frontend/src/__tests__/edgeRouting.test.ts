import { describe, expect, it } from 'vitest';
import { routeOrthogonalEdges, toPathString, type RoutableNode } from '../domain/edgeRouting';

const a: RoutableNode = { id: 'A', position: { x: 0, y: 0 }, width: 100, height: 60 };
const b: RoutableNode = { id: 'B', position: { x: 400, y: 0 }, width: 100, height: 60 };

function orthogonal(points: ReadonlyArray<{ x: number; y: number }>): boolean {
  for (let i = 0; i + 1 < points.length; i += 1) {
    const p = points[i];
    const q = points[i + 1];
    if (Math.abs(p.x - q.x) > 1e-6 && Math.abs(p.y - q.y) > 1e-6) return false;
  }
  return true;
}

describe('edgeRouting', () => {
  it('routes side-by-side nodes orthogonally between their facing anchors', () => {
    const [route] = routeOrthogonalEdges([a, b], [{ source: 'A', target: 'B' }]);
    expect(route.points.length).toBeGreaterThanOrEqual(4);
    expect(route.points[0]).toEqual({ x: 100, y: 30 }); // A 右中
    expect(route.points[route.points.length - 1]).toEqual({ x: 400, y: 30 }); // B 左中
    expect(orthogonal(route.points)).toBe(true);
  });

  it('detours around a node that blocks the straight corridor', () => {
    const obstacle: RoutableNode = { id: 'C', position: { x: 200, y: -20 }, width: 80, height: 120 };
    const [route] = routeOrthogonalEdges([a, b, obstacle], [{ source: 'A', target: 'B' }]);
    expect(orthogonal(route.points)).toBe(true);
    // 任一段都不得穿过障碍 C 的矩形 [200,280]×[-20,100]。
    for (let i = 0; i + 1 < route.points.length; i += 1) {
      const p = route.points[i];
      const q = route.points[i + 1];
      const horizontal = Math.abs(p.y - q.y) < 1e-6;
      const vertical = Math.abs(p.x - q.x) < 1e-6;
      if (horizontal) {
        const left = Math.min(p.x, q.x);
        const right = Math.max(p.x, q.x);
        const crosses = p.y >= -20 && p.y <= 100 && right >= 200 && left <= 280;
        expect(crosses).toBe(false);
      } else if (vertical) {
        const top = Math.min(p.y, q.y);
        const bottom = Math.max(p.y, q.y);
        const crosses = p.x >= 200 && p.x <= 280 && bottom >= -20 && top <= 100;
        expect(crosses).toBe(false);
      }
    }
  });

  it('builds an SVG path string', () => {
    expect(toPathString([{ x: 1, y: 2 }, { x: 3, y: 2 }])).toBe('M 1 2 L 3 2');
  });

  it('returns degenerate (empty points) when an endpoint is missing', () => {
    const [route] = routeOrthogonalEdges([a], [{ source: 'A', target: 'MISSING' }]);
    expect(route.points).toEqual([]);
  });
});