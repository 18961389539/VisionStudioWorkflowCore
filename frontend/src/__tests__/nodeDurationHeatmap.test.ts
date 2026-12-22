import { describe, expect, it } from 'vitest';
import { DURATION_HEAT_LEGEND, computeNodeHeatLevels } from '../domain/nodeDurationHeatmap';
import { splitCompareGeometry } from '../components/imageCompareGeometry';

describe('node duration heatmap', () => {
  it('aggregates repeated node reports and maps share to heat levels', () => {
    const heat = computeNodeHeatLevels([
      { nodeId: 'a', durationMs: 10 }, { nodeId: 'a', durationMs: 30 },
      { nodeId: 'b', durationMs: 20 }, { nodeId: 'c', durationMs: 2 }, { nodeId: 'd', durationMs: 0 },
    ]);
    expect(heat.maxDurationMs).toBe(40);
    expect(heat.levels).toEqual({ a: 4, b: 3, c: 1 });
    expect(heat.percents.a).toBe(100);
    expect(heat.percents.b).toBe(50);
    expect(heat.levels.d).toBeUndefined();
    expect(DURATION_HEAT_LEGEND.map((item) => item.level)).toEqual([1, 2, 3, 4]);
  });

  it('returns empty heat data for no durations', () => {
    expect(computeNodeHeatLevels([])).toEqual({ levels: {}, percents: {}, maxDurationMs: 0 });
    expect(computeNodeHeatLevels([{ nodeId: 'a', durationMs: Number.NaN }])).toEqual({ levels: {}, percents: {}, maxDurationMs: 0 });
  });
});

describe('splitCompareGeometry', () => {
  it('crops only the visible left region of the preview image in screen space and clamps the divider', () => {
    const geometry = splitCompareGeometry({ scale: 2, x: -100, y: -50 }, { width: 400, height: 260 }, 300, 200, 50);
    expect(geometry.splitX).toBe(200);
    // Visible left screen region [0,200] maps to image x [50,150]; visible y [0,260] maps to [25,155].
    expect(geometry.crop).toEqual({ x: 50, y: 25, width: 100, height: 130 });
    expect(geometry.left).toEqual({ x: 0, y: 0, width: 200, height: 260 });
    expect(splitCompareGeometry({ scale: 1, x: 0, y: 0 }, { width: 400, height: 260 }, 300, 200, 0).splitX).toBe(20);
    expect(splitCompareGeometry({ scale: 1, x: 0, y: 0 }, { width: 400, height: 260 }, 300, 200, 100).splitX).toBe(380);
  });

  it('returns no crop when the left region is outside the image or view is invalid', () => {
    expect(splitCompareGeometry({ scale: 1, x: 500, y: 0 }, { width: 400, height: 260 }, 300, 200, 50).crop).toBeUndefined();
    expect(splitCompareGeometry({ scale: 0, x: 0, y: 0 }, { width: 400, height: 260 }, 300, 200, 50).crop).toBeUndefined();
  });
});
