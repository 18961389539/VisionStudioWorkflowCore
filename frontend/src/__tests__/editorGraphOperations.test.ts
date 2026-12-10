import { act, renderHook } from '@testing-library/react';
import type { Edge, Node } from '@xyflow/react';
import { describe, expect, it, vi } from 'vitest';
import { useEditorGraphOperations, type EditorGraphOptions } from '../hooks/useEditorGraphOperations';

function makeNode(id: string, extra: Record<string, unknown> = {}): Node {
  return { id, position: { x: 0, y: 0 }, data: { typeKey: 'image.threshold', ...extra } };
}

/**
 * 这些用例守住两件事，它们是 EditorShell 上游 memo（locateIssue / menus / panels）能生效的唯一前提：
 * 1. 返回值引用恒定——否则下游每次渲染都重新计算；
 * 2. 恒定引用的同时不能留下 stale closure——画布操作若读到旧 nodes/selectedId，
 *    会表现为"用旧图覆盖新状态"，比卡顿严重得多。
 */
function makeOptions(overrides: Partial<EditorGraphOptions> = {}) {
  const nodes = [makeNode('a'), makeNode('b')];
  const options: EditorGraphOptions = {
    nodes,
    nodesRef: { current: nodes },
    edgesRef: { current: [] as Edge[] },
    selectedRef: { current: 'a' },
    selectedId: 'a',
    selectedNode: nodes[0],
    selectedNodeIds: ['a'],
    catalog: [],
    setNodes: vi.fn(),
    setEdges: vi.fn(),
    setSelectedId: vi.fn(),
    setRecentNodeTypes: vi.fn(),
    setConnectionPicker: vi.fn(),
    setNodeContextMenu: vi.fn(),
    messageApi: { error: vi.fn(), warning: vi.fn(), success: vi.fn(), info: vi.fn(), loading: vi.fn() } as never,
    pushHistory: vi.fn(),
    onNodesChange: vi.fn(),
    onEdgesChange: vi.fn(),
    flowAreaRef: { current: null },
    getZoom: () => 1,
    screenToFlowPosition: (position) => position,
    setCenter: vi.fn(),
    clipboardRef: { current: null },
    pasteIndexRef: { current: 0 },
    ...overrides
  };
  return options;
}

describe('useEditorGraphOperations', () => {
  it('keeps a stable return reference across renders', () => {
    const options = makeOptions();
    const { result, rerender } = renderHook((props: EditorGraphOptions) => useEditorGraphOperations(props), { initialProps: options });
    const first = result.current;

    rerender({ ...options, nodes: [makeNode('c')], selectedId: 'c' });

    expect(result.current).toBe(first);
  });

  it('still reads the latest selection after the reference was frozen', () => {
    const setNodes = vi.fn();
    const nodes = [makeNode('a'), makeNode('b')];
    const options = makeOptions({ nodes, nodesRef: { current: nodes }, setNodes });
    const { result, rerender } = renderHook((props: EditorGraphOptions) => useEditorGraphOperations(props), { initialProps: options });

    // 选中从 a 切到 b，但 hook 返回值引用不变（上一用例已断言）——操作必须作用在 b 上。
    rerender({ ...options, selectedId: 'b', selectedRef: { current: 'b' } });
    act(() => { result.current.toggleBreakpoint(); });

    const updater = setNodes.mock.calls[0]?.[0] as (current: Node[]) => Node[];
    const next = updater(nodes);
    expect(next.find((node) => node.id === 'a')?.data.breakpoint).toBeUndefined();
    expect(next.find((node) => node.id === 'b')?.data.breakpoint).toBe(true);
  });

  it('warns instead of throwing when nothing is selected', () => {
    const warning = vi.fn();
    const options = makeOptions({
      selectedId: '', selectedRef: { current: '' },
      messageApi: { error: vi.fn(), warning, success: vi.fn(), info: vi.fn(), loading: vi.fn() } as never
    });
    const { result } = renderHook((props: EditorGraphOptions) => useEditorGraphOperations(props), { initialProps: options });

    act(() => { result.current.toggleBreakpoint(); });

    expect(warning).toHaveBeenCalled();
  });

  it('applies calibration parameters to the node selected at call time', () => {
    const setNodes = vi.fn();
    const calibration = makeNode('cal', { typeKey: 'calibration.planar' });
    const nodes = [calibration];
    const options = makeOptions({
      nodes, nodesRef: { current: nodes }, setNodes,
      selectedId: 'cal', selectedRef: { current: 'cal' }, selectedNode: calibration
    });
    const { result } = renderHook((props: EditorGraphOptions) => useEditorGraphOperations(props), { initialProps: options });

    act(() => { result.current.applyCalibrationParameters({ skew: 1.5 }); });

    const updater = setNodes.mock.calls[0]?.[0] as (current: Node[]) => Node[];
    const next = updater(nodes);
    expect((next[0].data.parameters as Record<string, unknown>).skew).toBe(1.5);
  });
});
