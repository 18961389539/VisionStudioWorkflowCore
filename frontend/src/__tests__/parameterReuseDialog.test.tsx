import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Node } from '@xyflow/react';
import ParameterReuseDialog from '../components/ParameterReuseDialog';
import type { NodeCatalogItem } from '../domain/types';

const catalog: NodeCatalogItem = {
  type: 'measure.caliper', displayName: '卡尺', category: 'Measure', pluginId: 'builtin', inputs: [], outputs: [],
  parameters: [
    { name: 'width', label: '宽度', type: 'number', defaultValue: 10 },
    { name: 'angle', label: '角度', type: 'number', defaultValue: 0 }
  ]
};

const node = (id: string, typeKey: string, parameters: Record<string, unknown>): Node => ({
  id, position: { x: 0, y: 0 }, data: { typeKey, label: id, parameters }
});

beforeEach(() => {
  vi.stubGlobal('matchMedia', () => ({
    matches: false, media: '', onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  }));
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
});

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('ParameterReuseDialog', () => {
  it('lists same-type nodes, selects changed ones and applies the draft parameters', () => {
    const source = node('source', 'measure.caliper', { width: 10, angle: 0 });
    const changed = node('changed', 'measure.caliper', { width: 20, angle: 0 });
    const unchanged = node('unchanged', 'measure.caliper', { width: 10, angle: 0 });
    const otherType = node('other', 'image.crop', { width: 20 });
    const onApply = vi.fn(() => true);
    const onClose = vi.fn();

    render(<ParameterReuseDialog open sourceNode={source} catalogItem={catalog}
      nodes={[source, changed, unchanged, otherType]} parameters={{ width: 10, angle: 0 }}
      onApply={onApply} onClose={onClose} />);

    expect(screen.getAllByText('changed').length).toBeGreaterThan(0);
    expect(screen.getAllByText('unchanged').length).toBeGreaterThan(0);
    expect(screen.queryByText('other')).toBeNull();
    expect(screen.getByText(/将修改 1/)).toBeTruthy();
    expect(screen.getByText('无差异')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: '应用到 1 个节点' }));
    expect(onApply).toHaveBeenCalledWith(['changed'], { width: 10, angle: 0 });
    expect(onClose).toHaveBeenCalled();
  });

  it('shows an empty state when there is no other node of the same type', () => {
    const source = node('source', 'measure.caliper', { width: 10, angle: 0 });
    render(<ParameterReuseDialog open sourceNode={source} catalogItem={catalog}
      nodes={[source, node('other', 'image.crop', {})]} parameters={{ width: 10, angle: 0 }}
      onApply={vi.fn()} onClose={vi.fn()} />);
    expect(screen.getByText('流程中没有其它同类型节点')).toBeTruthy();
  });
});
