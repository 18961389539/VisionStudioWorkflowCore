import '@testing-library/jest-dom/vitest';
import { render, screen } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import EditorOverlays from '../components/EditorOverlays';

/**
 * 会用 antd Modal 本体作探针太重（会拉起大量上下文）。改用快捷键弹窗：
 * 它在 shortcutsOpen 时渲染，且是懒加载组件，mock 掉即可统计调用次数。
 */
const helpSpy = vi.fn(() => <span data-testid="shortcut-help" />);
vi.mock('../components/ShortcutHelpModal', () => ({ default: () => helpSpy() }));

function makeProps(overrides: Record<string, unknown> = {}) {
  const noop = vi.fn();
  const workflowChanges = {
    pending: undefined, busy: false, prepare: vi.fn(), request: vi.fn(),
    cancel: noop, discard: noop, saveAndContinue: vi.fn()
  };
  return {
    compiledDsl: undefined,
    closeDsl: noop,
    workflowChanges,
    pendingGuard: undefined,
    guardingSave: false,
    commandOpen: false, setCommandOpen: noop,
    catalog: [] as never,
    nodes: [{ id: 'n-1', position: { x: 0, y: 0 }, data: { typeKey: 'image.threshold' } }],
    onLocateNode: noop,
    onLocateParameter: noop,
    paletteTargets: [] as never, runPaletteCommand: noop, addNode: noop,
    templateOpen: false, setTemplateOpen: noop,
    demoKey: 'threshold' as never, guardUnsaved: noop, applyDemo: noop,
    newBlankWorkflow: noop, importWorkflowJson: noop, openWorkflowPicker: vi.fn(),
    workflowPickerOpen: false, setWorkflowPickerOpen: noop,
    savedWorkflows: [] as never, workflowListLoading: false, workflowListError: undefined,
    workflowToLoad: undefined, setWorkflowToLoad: noop,
    loadSelectedSavedWorkflow: noop, loadSavedWorkflowById: noop, deleteSavedWorkflow: vi.fn(),
    workflowDeletingId: undefined,
    workflowImport: { load: vi.fn(), loading: false },
    saveAsOpen: false, setSaveAsOpen: noop,
    designerWorkflowId: 'w-1', designerWorkflowName: 'flow', saveBusy: false, onConfirmSaveAs: noop,
    shortcutsOpen: true, setShortcutsOpen: noop,
    renameTarget: undefined, renameDraft: '', setRenameDraft: noop,
    onConfirmRenameNode: noop, onCancelRenameNode: noop,
    ...overrides
  };
}

beforeEach(() => { helpSpy.mockClear(); });

describe('EditorOverlays memo', () => {
  it('skips re-rendering when the parent re-renders with identical props', async () => {
    const props = makeProps();
    const { rerender } = render(<EditorOverlays {...props} />);
    expect(await screen.findByTestId('shortcut-help')).toBeInTheDocument();
    const baseline = helpSpy.mock.calls.length;

    rerender(<EditorOverlays {...props} />);

    expect(helpSpy.mock.calls.length).toBe(baseline);
  });

  it('re-renders when a modal is opened', async () => {
    const props = makeProps({ shortcutsOpen: false });
    const { rerender } = render(<EditorOverlays {...props} />);
    const baseline = helpSpy.mock.calls.length;

    rerender(<EditorOverlays {...props} shortcutsOpen />);

    // 打开快捷键说明必须真的生效，否则 memo 会把弹层冻在关闭态（用调用计数判定，
    // antd Modal 关闭后内容仍留 DOM，不能靠 DOM 断言存在性）。
    expect(helpSpy.mock.calls.length).toBeGreaterThan(baseline);
  });
});
