import '@testing-library/jest-dom/vitest';
import { render, screen } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import EditorHeader from '../components/EditorHeader';

/**
 * SecurityAccountBadge 是顶栏里唯一稳定的外部子组件，用它当探针：
 * 父组件重渲染而 props 未变时它不该被重新调用 —— 这是 memo 生效的证据。
 * 反过来 props 变化必须重渲染，否则"状态变了但顶栏不动"。
 */
const badgeSpy = vi.fn(() => <span data-testid="account-badge" />);
vi.mock('../services/security', () => ({ SecurityAccountBadge: () => badgeSpy() }));

function makeProps(overrides: Record<string, unknown> = {}) {
  return {
    menus: { file: [], debug: [], device: [], production: [], tools: [], more: { items: [] } },
    layoutPreset: 'edit' as const,
    onApplyLayoutPreset: vi.fn(),
    onOpenCommand: vi.fn(),
    onOpenShortcuts: vi.fn(),
    templates: { show: vi.fn(), openSaved: vi.fn() },
    debug: { inSession: false, statusText: '' },
    run: { running: false, debugBusy: false, onRun: vi.fn(), onAbort: vi.fn() },
    workflow: { name: '检测流程', id: 'w-1', onRename: vi.fn(), dirty: false },
    validation: { status: 'ok', needsRevalidate: false, issueCount: 0, busy: false, onValidate: vi.fn() },
    save: { busy: false, onSave: vi.fn() },
    ...overrides
  };
}

beforeEach(() => { badgeSpy.mockClear(); });

describe('EditorHeader memo', () => {
  it('skips re-rendering when the parent re-renders with identical props', () => {
    const props = makeProps();
    const { rerender } = render(<EditorHeader {...props} />);
    expect(screen.getByTestId('account-badge')).toBeInTheDocument();
    const baseline = badgeSpy.mock.calls.length;

    rerender(<EditorHeader {...props} />);

    expect(badgeSpy.mock.calls.length).toBe(baseline);
  });

  it('re-renders when a grouped prop actually changes', () => {
    const props = makeProps();
    const { rerender } = render(<EditorHeader {...props} />);
    const baseline = badgeSpy.mock.calls.length;

    // 运行状态变化必须反映到顶栏（运行/中止按钮与计时）。
    rerender(<EditorHeader {...props} run={{ ...props.run, running: true }} />);

    expect(badgeSpy.mock.calls.length).toBeGreaterThan(baseline);
  });

  it('re-renders when the dirty flag flips', () => {
    const props = makeProps();
    const { rerender } = render(<EditorHeader {...props} />);

    rerender(<EditorHeader {...props} workflow={{ ...props.workflow, dirty: true }} />);

    expect(screen.getByText(/未保存|Unsaved/)).toBeInTheDocument();
  });
});
