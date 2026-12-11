import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { NodeCatalogItem } from '../domain/types';
import type { Node } from '@xyflow/react';
import CommandPalette, { type PaletteCommand } from '../components/CommandPalette';

/**
 * 命令面板（2026-10-25）：一个键盘入口收拢"节点 / 面板 / 命令"。
 * 关键行为：匹配节点后 Enter 直接加节点；命令按分组执行；上下键移动选中项。
 */

const catalog = [
  {
    type: 'image.threshold', displayName: '阈值分割', category: '图像', inputs: [], outputs: [], description: '',
    parameters: [{ name: 'threshold', label: '阈值', type: 'number', defaultValue: 128, description: '二值化门限' }]
  },
  { type: 'image.blur', displayName: '高斯模糊', category: '图像', parameters: [], inputs: [], outputs: [], description: '' }
] as unknown as NodeCatalogItem[];

const targets: PaletteCommand[] = [
  { key: 'run', title: '运行流程', group: 'command', hint: 'Run', keywords: 'run' },
  { key: 'panel:traces', title: '运行追溯', group: 'panel', keywords: 'trace' }
];

function mount(overrides: Partial<{ onRunCommand: (key: string) => void; onAddNode: (type: string) => void; onClose: () => void; onLocateNode: (nodeId: string) => void; onLocateParameter: (nodeId: string, parameter: string) => void }> = {}, nodes: Node[] = []) {
  const onRunCommand = overrides.onRunCommand ?? vi.fn();
  const onAddNode = overrides.onAddNode ?? vi.fn();
  const onClose = overrides.onClose ?? vi.fn();
  const onLocateNode = overrides.onLocateNode ?? vi.fn();
  const onLocateParameter = overrides.onLocateParameter ?? vi.fn();
  render(<CommandPalette open onClose={onClose} catalog={catalog} nodes={nodes} targets={targets}
    onRunCommand={onRunCommand} onAddNode={onAddNode} onLocateNode={onLocateNode} onLocateParameter={onLocateParameter} />);
  return { onRunCommand, onAddNode, onClose, onLocateNode, onLocateParameter };
}

beforeEach(() => {
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  vi.stubGlobal('matchMedia', () => ({ matches: false, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {} }));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('命令面板', () => {
  it('打开即列出命令与面板分组', () => {
    mount();
    expect(screen.getByText('运行流程')).toBeTruthy();
    expect(screen.getByText('运行追溯')).toBeTruthy();
    expect(screen.getByRole('option', { selected: true })).toBeTruthy();
  });

  it('搜索节点后回车直接加入画布', () => {
    const { onAddNode } = mount();
    const input = screen.getByLabelText('命令面板搜索');
    fireEvent.change(input, { target: { value: '阈值' } });
    fireEvent.keyDown(input, { key: 'Enter' });
    expect(onAddNode).toHaveBeenCalledWith('image.threshold');
  });

  it('搜索已有画布节点时单独显示并定位，不会重复添加', () => {
    const node = { id: 'threshold-1', position: { x: 0, y: 0 }, data: { label: 'My threshold', typeKey: 'image.threshold' } };
    const { onAddNode, onLocateNode } = mount({}, [node]);
    fireEvent.change(screen.getByLabelText('命令面板搜索'), { target: { value: 'My' } });
    expect(screen.getByText('画布节点')).toBeTruthy();
    expect(screen.queryByText('参数')).toBeNull();
    fireEvent.keyDown(screen.getByLabelText('命令面板搜索'), { key: 'Enter' });
    expect(onLocateNode).toHaveBeenCalledWith('threshold-1');
    expect(onAddNode).not.toHaveBeenCalled();
  });

  it('按参数名搜索画布节点参数并直接定位', () => {
    const node = { id: 'threshold-1', position: { x: 0, y: 0 }, data: { label: '阈值节点', typeKey: 'image.threshold' } };
    const { onLocateParameter, onAddNode } = mount({}, [node]);
    const input = screen.getByLabelText('命令面板搜索');
    fireEvent.change(input, { target: { value: '阈值' } });
    expect(screen.getByText('参数')).toBeTruthy();
    fireEvent.keyDown(input, { key: 'Enter' });
    expect(onLocateParameter).toHaveBeenCalledWith('threshold-1', 'threshold');
    expect(onAddNode).not.toHaveBeenCalled();
  });

  it('按错误码搜索并给出处置建议分组', () => {
    mount();
    fireEvent.change(screen.getByLabelText('命令面板搜索'), { target: { value: 'PROD-FAULTED' } });
    expect(screen.getByText('错误码')).toBeTruthy();
    expect(screen.getByText('PROD-FAULTED')).toBeTruthy();
  });

  it('方向键移动后回车执行对应命令', () => {
    const { onRunCommand } = mount();
    const input = screen.getByLabelText('命令面板搜索');
    fireEvent.keyDown(input, { key: 'ArrowDown' });
    fireEvent.keyDown(input, { key: 'Enter' });
    expect(onRunCommand).toHaveBeenCalledWith('panel:traces');
  });

  it('Esc 关闭面板', () => {
    const { onClose } = mount();
    fireEvent.keyDown(screen.getByLabelText('命令面板搜索'), { key: 'Escape' });
    expect(onClose).toHaveBeenCalled();
  });
});
