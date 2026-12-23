import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import MetrologyCharts, { chartGeometry, MetrologyChartFigure } from '../pages/metrology/MetrologyCharts';
import type { MetrologyChart } from '../pages/metrology/metrologyConsole';

afterEach(() => { cleanup(); });

const charts: MetrologyChart[] = [
  {
    key: 'histogram',
    title: 'Histogram',
    kind: 'histogram',
    series: [{ name: 'Frequency', points: [{ x: 1, y: 2, label: '10–11' }, { x: 2, y: 3, label: '11–12' }] }],
  },
  {
    key: 'linearityRegression',
    title: 'Regression',
    kind: 'scatter',
    xLabel: 'Reference',
    yLabel: 'Bias',
    series: [
      { name: 'points', style: 'points', points: [{ x: 10, y: 0.04 }, { x: 30, y: 0.28 }] },
      { name: 'fit', style: 'line', points: [{ x: 10, y: 0.02 }, { x: 30, y: 0.26 }] },
    ],
    referenceLines: [{ name: 'zero', value: 0 }],
  },
];

describe('metrology charts', () => {
  it('computes geometry including reference lines and rejects empty charts', () => {
    const geometry = chartGeometry(charts[1]!);
    expect(geometry).not.toBeNull();
    expect(geometry!.yMin).toBeLessThan(0);
    expect(geometry!.yMax).toBeGreaterThan(0.28);
    expect(chartGeometry({ key: 'empty', title: 'empty', kind: 'line', series: [] })).toBeNull();
  });

  it('renders localized titles and svg graphics', () => {
    const { container } = render(<MetrologyCharts charts={charts} />);
    expect(screen.getByText('重复性直方图（测量值分布）')).toBeTruthy();
    expect(screen.getByText('线性回归图（参考值 vs 偏倚）')).toBeTruthy();
    expect(container.querySelectorAll('svg')).toHaveLength(2);
    expect(container.querySelectorAll('polyline').length).toBeGreaterThan(0);
  });

  it('renders bar charts with error bars and reference lines', () => {
    const chart: MetrologyChart = {
      key: 'loadingError',
      title: 'Loading',
      kind: 'bar',
      series: [{
        name: 'offset',
        points: [
          { x: 1, y: -0.1, label: 'load-1', lower: -0.11, upper: -0.09 },
          { x: 2, y: 0.1, label: 'load-2', lower: 0.09, upper: 0.11 },
        ],
      }],
      referenceLines: [{ name: 'zero', value: 0 }],
    };
    render(<MetrologyChartFigure chart={chart} />);
    expect(screen.getByText('装夹误差分布')).toBeTruthy();
  });

  it('renders uncertainty contribution and guardband charts', () => {
    const extraCharts: MetrologyChart[] = [
      {
        key: 'uncertaintyContribution',
        title: 'Uncertainty',
        kind: 'bar',
        series: [{ name: 'pct', points: [{ x: 1, y: 65, label: 'TypeA' }, { x: 2, y: 35, label: 'TypeB' }] }],
      },
      {
        key: 'guardbandDecision',
        title: 'Guardband',
        kind: 'line',
        series: [{ name: 'val', points: [{ x: 1, y: 10.0 }, { x: 2, y: 10.015 }] }],
        referenceLines: [{ name: 'AL', value: 9.986 }, { name: 'AU', value: 10.014 }],
      },
    ];
    const { container } = render(<MetrologyCharts charts={extraCharts} />);
    expect(screen.getByText('不确定度分量方差贡献率')).toBeTruthy();
    expect(screen.getByText('临界尺寸保护带判定分布')).toBeTruthy();
    expect(container.querySelectorAll('svg')).toHaveLength(2);
  });
});
