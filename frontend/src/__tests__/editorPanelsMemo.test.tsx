import '@testing-library/jest-dom/vitest';
import { render } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import EditorPanels from '../components/EditorPanels';

/**
 * LazyPanel 是装配点本身，用它当探针：面板打开时它会被调用一次。
 * 父组件重渲染而 props 未变时不该再调用——这是 memo 生效的证据。
 * 这里刻意返回 null 而不渲染 children，避免把懒加载的真实面板拉进测试。
 */
const lazyPanelSpy = vi.fn();
vi.mock('../editor/appEditorShared', () => ({
  LazyPanel: ({ open }: { open: boolean }) => { if (open) lazyPanelSpy(); return null; }
}));

function makeProps(overrides: Record<string, unknown> = {}) {
  const noop = vi.fn();
  return {
    camerasOpen: true, setCamerasOpen: noop, cameraInitialTab: 'acquisition' as const,
    robotsOpen: false, setRobotsOpen: noop, devicesOpen: false, setDevicesOpen: noop,
    framesOpen: false, setFramesOpen: noop, calibrationOpen: false, setCalibrationOpen: noop,
    selectedTypeKey: 'image.threshold', applyCalibrationParameters: noop,
    jobsOpen: false, setJobsOpen: noop,
    workflowPayload: { id: 'w-1', name: 'flow', nodes: [], edges: [] } as never,
    prepareWorkflowChange: vi.fn(),
    applyResult: noop,
    tracesOpen: false, setTracesOpen: noop, traceRunId: undefined, setTraceRunId: noop,
    modelPackagesOpen: false, setModelPackagesOpen: noop,
    modelAssetsOpen: false, setModelAssetsOpen: noop,
    validationOpen: false, setValidationOpen: noop, onCloseValidation: noop,
    tuningOpen: false, setTuningOpen: noop, aiOpen: false, setAiOpen: noop,
    catalog: [] as never, selectedId: 'n-1', messageApi: { error: noop, success: noop, info: noop, warning: noop } as never,
    modulesOpen: false, setModulesOpen: noop, insertModule: noop, upgradeSelectedModule: noop,
    productionOpen: false, setProductionOpen: noop, onCloseProduction: noop,
    spcOpen: false, setSpcOpen: noop, diagnosticsOpen: false, setDiagnosticsOpen: noop,
    storageOpen: false, setStorageOpen: noop, securityOpen: false, setSecurityOpen: noop,
    aboutOpen: false, setAboutOpen: noop, hardwareProvenanceOpen: false, setHardwareProvenanceOpen: noop,
    pluginsOpen: false, setPluginsOpen: noop, refreshCatalog: vi.fn(),
    ...overrides
  };
}

beforeEach(() => { lazyPanelSpy.mockClear(); });

describe('EditorPanels memo', () => {
  it('skips re-rendering when the parent re-renders with identical props', () => {
    const props = makeProps();
    const { rerender } = render(<EditorPanels {...props} />);
    const baseline = lazyPanelSpy.mock.calls.length;
    expect(baseline).toBeGreaterThan(0);

    rerender(<EditorPanels {...props} />);

    expect(lazyPanelSpy.mock.calls.length).toBe(baseline);
  });

  it('re-renders when a panel is opened', () => {
    const props = makeProps();
    const { rerender } = render(<EditorPanels {...props} />);
    const baseline = lazyPanelSpy.mock.calls.length;

    // 打开一个此前关闭的面板必须真的生效，否则 memo 会把面板冻在关闭态。
    rerender(<EditorPanels {...props} jobsOpen />);

    expect(lazyPanelSpy.mock.calls.length).toBeGreaterThan(baseline);
  });
});
