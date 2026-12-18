import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { Node } from '@xyflow/react';
import PropertyPanel from '../components/PropertyPanel';
import { fallbackCatalogRaw } from '../domain/catalog';
import type { NodeCatalogItem } from '../domain/types';
import { parameterPresetText, readParameterPresets } from '../i18n/labels/parameterPresets';

const covered = [
  'match.shape', 'match.template',
  'inference.detection', 'inference.classification', 'inference.anomaly', 'inference.segmentation',
  'inference.obb', 'inference.pose', 'inference.instanceSegmentation',
  'measure.caliper', 'measure.caliperLine', 'measure.caliperCircle', 'measure.caliperWidth', 'measure.caliperArray'
];

afterEach(cleanup);

describe('scene presets', () => {
  it('ships a Chinese label for every preset on the parameter-heavy nodes', () => {
    for (const type of covered) {
      const item = fallbackCatalogRaw.find((entry) => entry.type === type);
      const presets = item ? readParameterPresets(item) : [];
      expect(presets.length, type).toBeGreaterThan(1);
      for (const preset of presets) {
        const copy = parameterPresetText(type, preset, 'zh');
        expect(copy.label, `${type}.${preset.id}`).toMatch(/\p{Script=Han}/u);
        expect(copy.description.length).toBeGreaterThan(8);
      }
    }
  });

  it('writes the linked shape recipe in one patch and marks it selected', () => {
    const item = fallbackCatalogRaw.find((entry) => entry.type === 'match.shape')!;
    const speed = readParameterPresets(item).find((preset) => preset.id === 'speed')!;
    const node: Node = { id: 'shape', position: { x: 0, y: 0 }, data: { parameters: {} } };
    const onChangeMany = vi.fn();
    const view = render(<PropertyPanel node={node} catalogItem={item} onChange={vi.fn()} onChangeMany={onChangeMany} />);

    expect(screen.getByRole('group', { name: '场景预设' })).toBeTruthy();
    // antd 会给两个汉字的按钮中间插入空格。
    const button = screen.getByRole('button', { name: /高\s*速/ });
    expect(button.getAttribute('aria-pressed')).toBe('false');
    expect(screen.getByRole('button', { name: /均\s*衡/ }).getAttribute('aria-pressed')).toBe('true');
    fireEvent.click(button);
    expect(onChangeMany).toHaveBeenCalledTimes(1);
    expect(onChangeMany).toHaveBeenCalledWith(speed.values);
    expect(speed.values).toMatchObject({ pyramidLevels: 5, angleStepDeg: 4, minScore: 0.7 });

    const applied: NodeCatalogItem = item;
    view.rerender(<PropertyPanel node={{ ...node, data: { parameters: { ...speed.values } } }}
      catalogItem={applied} onChange={vi.fn()} onChangeMany={onChangeMany} />);
    expect(screen.getByRole('button', { name: /高\s*速/ }).getAttribute('aria-pressed')).toBe('true');
  });
});
