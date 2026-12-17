import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import MetrologyModelPanel from '../components/MetrologyModelPanel';
import { inspectMetrologyModel } from '../domain/metrologyModel';

const model = JSON.stringify({
  schemaVersion: 1,
  unit: 'mm',
  frameId: 'part',
  frameFamily: 'part',
  features: [
    { id: 'edge', kind: 'line', unit: 'mm', frameId: 'part', frameFamily: 'part' },
    { id: 'hole', kind: 'circle', unit: 'px', frameId: 'camera:1', frameFamily: 'camera' }
  ],
  datums: [{ id: 'A', priority: 'A', kind: 'line', featureId: 'missing' }],
  constructions: [
    { id: 'c1', op: 'lineFromPoints', a: 'c2', b: 'edge' },
    { id: 'c2', op: 'lineFromPoints', a: 'c1', b: 'edge' }
  ],
  items: [{ name: 'HoleDiameter', kind: 'bilateral', featureId: 'hole' }]
});

describe('metrology model editor', () => {
  it('lists structural problems before the node runs', () => {
    const inspection = inspectMetrologyModel(model);
    expect(inspection.issues.map(issue => issue.code)).toEqual(expect.arrayContaining([
      'unit-mismatch', 'frame-mismatch', 'missing-feature', 'cycle-dependency'
    ]));
    expect(inspection.features.map(feature => feature.id)).toEqual(['edge', 'hole']);
    expect(inspection.datums[0]?.id).toBe('A');
    expect(inspection.items[0]?.id).toBe('HoleDiameter');
  });

  it('validates from the panel and locates a result on its source feature', async () => {
    const user = userEvent.setup();
    render(<MetrologyModelPanel modelJson={model} reportJson={JSON.stringify({
      items: [{ name: 'HoleDiameter', status: 'fail', measured: 10.08, sourceFeatures: ['hole'], reason: 'out-of-tolerance' }]
    })} />);

    expect(screen.getByText('特征树')).toBeTruthy();
    expect(screen.getByText('基准树')).toBeTruthy();
    expect(screen.getByText('公差树')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: '校验模型' }));
    expect(screen.getByText(/cycle-dependency/)).toBeTruthy();
    expect(screen.getByText(/unit-mismatch/)).toBeTruthy();

    await user.click(screen.getByRole('button', { name: /HoleDiameter/ }));
    expect(document.querySelector('[data-selected] strong')?.textContent).toBe('hole');
  });
});
