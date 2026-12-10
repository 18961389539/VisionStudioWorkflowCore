import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import type { ComponentProps } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import EditorBottomDock from '../components/EditorBottomDock';
import { DEFAULT_LAYOUT } from '../editor/layout';
import type { WorkflowIssue } from '../domain/validation';

vi.mock('../components/SplitHandle', () => ({ default: () => null }));

const issues: WorkflowIssue[] = [
  { id: 'e1', severity: 'error', source: 'client', nodeId: 'node-a', parameter: 'width', message: '节点「裁剪」参数 宽度 必须大于 0' },
  { id: 'w1', severity: 'warning', source: 'server', nodeId: 'node-b', message: '节点「阈值」参数将在运行时取整' },
  { id: 'e2', severity: 'error', source: 'client', edgeId: 'edge-1', message: '连线 edge-1 端口不存在' }
];

afterEach(() => cleanup());

function mount(overrides: Partial<ComponentProps<typeof EditorBottomDock>> = {}) {
  const locateIssue = vi.fn();
  render(<EditorBottomDock
    layout={{ ...DEFAULT_LAYOUT, bottomCollapsed: false }}
    updateLayout={vi.fn()}
    bottomMax={560}
    presetBottom={220}
    shownBottomBase={220}
    bottomTab="issues"
    onBottomTabChange={vi.fn()}
    onPreviewHeight={vi.fn()}
    validationIssues={issues}
    locateIssue={locateIssue}
    resultStale={false}
    focusNode={vi.fn()}
    nodeLabels={{ 'node-a': '裁剪', 'node-b': '阈值' }}
    nodeTypeLabels={{}}
    {...overrides}
  />);
  return { locateIssue };
}

describe('校验问题面板', () => {
  it('支持仅看错误、按节点分组与下一条问题', () => {
    const { locateIssue } = mount();

    expect(screen.getByText(/仅错误/)).toBeTruthy();
    expect(screen.getByText(/节点 · 裁剪|节点 裁剪/)).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: '下一条问题' }));
    expect(locateIssue).toHaveBeenLastCalledWith(issues[0]);
    expect(screen.getByText('1/3')).toBeTruthy();

    fireEvent.click(screen.getByText(/仅错误/));
    expect(screen.queryByText(/参数将在运行时取整/)).toBeNull();
    expect(screen.getByText(/必须大于 0/)).toBeTruthy();

    fireEvent.click(screen.getByText('按节点分组'));
    expect(screen.getAllByText(/裁剪/).length).toBeGreaterThan(0);
    expect(screen.getByText('未关联节点')).toBeTruthy();
  });

  it('点击问题行会定位到对应节点或连线', () => {
    const { locateIssue } = mount();
    fireEvent.click(screen.getByText(/必须大于 0/));
    expect(locateIssue).toHaveBeenCalledWith(issues[0]);

    fireEvent.click(screen.getByText(/端口不存在/));
    expect(locateIssue).toHaveBeenCalledWith(issues[2]);
  });
});
