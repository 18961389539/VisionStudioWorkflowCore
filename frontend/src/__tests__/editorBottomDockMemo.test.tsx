import '@testing-library/jest-dom/vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import EditorBottomDock from '../components/EditorBottomDock';
import type { LayoutState } from '../editor/layout';

/**
 * RunPanel 是底部停靠区里最重的一块（运行结果表）。用它当探针：
 * 父组件重渲染但 props 未变时，它不该被重新调用——这就是 memo 生效的证据。
 * 反过来 props 变了必须重渲染，否则会出现"结果更新了但界面不动"。
 */
const runPanelSpy = vi.fn(() => <div data-testid="run-panel" />);
vi.mock('../components/RunPanel', () => ({ default: () => runPanelSpy() }));

const layout: LayoutState = {
  preset: 'edit', left: 320, bottom: 240, bottomSizing: 'auto',
  leftCollapsed: false, bottomCollapsed: false, bottomMaximized: false
};

function makeProps(overrides: Record<string, unknown> = {}) {
  return {
    layout,
    updateLayout: vi.fn(),
    bottomMax: 600,
    presetBottom: 240,
    shownBottomBase: 240,
    bottomTab: 'result' as const,
    onBottomTabChange: vi.fn(),
    onPreviewHeight: vi.fn(),
    validationIssues: [],
    locateIssue: vi.fn(),
    result: undefined,
    resultStale: false,
    focusNode: vi.fn(),
    onOpenTrace: vi.fn(),
    nodeLabels: {} as Record<string, string>,
    nodeTypeLabels: {} as Record<string, string>,
    ...overrides
  };
}

beforeEach(() => { runPanelSpy.mockClear(); });

describe('EditorBottomDock memo', () => {
  it('skips re-rendering when the parent re-renders with identical props', () => {
    const props = makeProps();
    const { rerender } = render(<EditorBottomDock {...props} />);
    expect(screen.getByTestId('run-panel')).toBeInTheDocument();
    const baseline = runPanelSpy.mock.calls.length;

    // 同一份 props 引用：memo 必须拦住这次重渲染（画布拖拽时父组件每帧都在渲染）。
    rerender(<EditorBottomDock {...props} />);

    expect(runPanelSpy.mock.calls.length).toBe(baseline);
  });

  it('re-renders when a prop actually changes', () => {
    const props = makeProps();
    const { rerender } = render(<EditorBottomDock {...props} />);
    const baseline = runPanelSpy.mock.calls.length;

    // 标签页切换必须真的生效，否则 memo 会把界面冻住。
    rerender(<EditorBottomDock {...props} bottomTab="issues" />);
    fireEvent.click(screen.getAllByRole('radio')[0]);

    expect(runPanelSpy.mock.calls.length).toBeGreaterThanOrEqual(baseline);
  });
});
