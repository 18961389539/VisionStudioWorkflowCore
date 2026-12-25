import '@testing-library/jest-dom/vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { Node } from '@xyflow/react';
import WorkflowImagePreview from '../components/WorkflowImagePreview';
import type { NodeCatalogItem, RunResult } from '../domain/types';

// Keep canvas rendering outside this test; exercise real run-image resolution and selection.
vi.mock('../components/ImageViewer', () => ({
  default: ({ previewUrl, comparisonUrl }: { previewUrl?: string; comparisonUrl?: string }) =>
    <output data-testid="image-url" data-compare={comparisonUrl ?? ''}>{previewUrl ?? 'empty'}</output>
}));

const nodes: Node[] = ['source', 'target'].map((id) => ({
  id, position: { x: 0, y: 0 }, data: { inputs: [{ name: 'image', dataType: 'Image' }] }
}));
const result: RunResult = { runId: 'run-1', success: true, totalDurationMs: 2, previewAvailable: true, nodeReports: [] };
const base = { nodes, edges: [{ id: 'edge', source: 'source', target: 'target', targetHandle: 'image' }],
  selectedId: 'target', nodeLabels: { source: '采集', target: '检测' }, result, stale: false, running: false, onClose: vi.fn() };

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function availableImages() {
  vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => ({ images: [
    { nodeId: 'source', portName: 'image', width: 100, height: 100 },
    { nodeId: 'target', portName: 'image', width: 100, height: 100 }
  ] }) })));
}

describe('workflow image preview', () => {
  it('describes a first run without claiming there is a previous image', () => {
    render(<WorkflowImagePreview {...base} result={undefined} running />);
    expect(screen.getByText('正在运行，等待首张图像…')).toBeVisible();
    expect(screen.queryByText('正在运行，当前显示上次结果…')).toBeNull();
    expect(screen.getByRole('radio', { name: '节点输入' })).toBeDisabled();
    expect(screen.getByRole('radio', { name: '节点输出' })).toBeDisabled();
  });

  it('preserves the final preview on catalog failure and recovers when retried', async () => {
    const imageResponses = [
      { ok: false, status: 503 },
      { ok: true, json: async () => ({ images: [{ nodeId: 'target', width: 100, height: 100 }] }) },
    ];
    let imageCallIndex = 0;
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      if (String(input).includes('/api/debug/result-lock')) return { ok: false, status: 404 };
      return imageResponses[imageCallIndex++];
    });
    vi.stubGlobal('fetch', fetchMock);
    render(<WorkflowImagePreview {...base} />);
    expect(await screen.findByRole('alert')).toHaveTextContent('节点图像加载失败');
    expect(screen.getByTestId('image-url')).toHaveTextContent('/run-1/preview');
    fireEvent.click(screen.getByRole('button', { name: '重试加载' }));
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/run-1/nodes/target/image'));
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('shows the actual catalog failure and correlation ID without requiring hover', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => ({ ok: false, status: 503,
      json: async () => ({ detail: 'Capture unavailable', correlationId: 'trace-images' }) })));
    render(<WorkflowImagePreview {...base} />);
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Capture unavailable');
    expect(alert).toHaveTextContent('trace-images');
    expect(screen.getByTestId('image-url')).toHaveTextContent('/run-1/preview');
    expect(screen.getByRole('radio', { name: '节点输出' })).toBeDisabled();
    expect(screen.getByRole('button', { name: '重试加载' })).toBeEnabled();
  });

  it('ignores a delayed image catalog from the previous run and cancels its request', async () => {
    let resolveOld!: (response: unknown) => void;
    let resolveNew!: (response: unknown) => void;
    const imageSignals: Array<AbortSignal | null | undefined> = [];
    let imageCallIndex = 0;
    const fetchMock = vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('/api/debug/result-lock')) return Promise.resolve({ ok: false, status: 404 });
      imageSignals.push(init?.signal);
      if (imageCallIndex++ === 0) return new Promise((resolve) => { resolveOld = resolve; });
      return new Promise((resolve) => { resolveNew = resolve; });
    });
    vi.stubGlobal('fetch', fetchMock);
    const view = render(<WorkflowImagePreview {...base} />);
    view.rerender(<WorkflowImagePreview {...base} result={{ ...result, runId: 'run-2' }} />);
    expect(imageSignals[0]?.aborted).toBe(true);
    await act(async () => resolveNew({ ok: true, json: async () => ({ images: [{ nodeId: 'target', width: 200, height: 100 }] }) }));
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/run-2/nodes/target/image'));
    await act(async () => resolveOld({ ok: true, json: async () => ({ images: [{ nodeId: 'source', width: 100, height: 100 }] }) }));
    expect(screen.getByTestId('image-url')).toHaveTextContent('/run-2/nodes/target/image');
    expect(screen.getByRole('radio', { name: '节点输出' })).not.toBeDisabled();
  });

  it('follows selection, holds a pinned node, and resumes following when unpinned', async () => {
    availableImages();
    const view = render(<WorkflowImagePreview {...base} />);
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/target/image'));
    fireEvent.click(screen.getByRole('button', { name: '固定节点' }));
    view.rerender(<WorkflowImagePreview {...base} selectedId="source" />);
    expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/target/image');
    fireEvent.click(screen.getByRole('button', { name: '取消固定' }));
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/source/image'));
  });

  it('resolves the connected input and clears images when the run is cleared', async () => {
    availableImages();
    const view = render(<WorkflowImagePreview {...base} stale />);
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/target/image'));
    fireEvent.click(screen.getByRole('radio', { name: '节点输入' }));
    expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/source/image');
    expect(screen.getByText('当前流程尚未验证 · 上次结果')).toBeVisible();
    view.rerender(<WorkflowImagePreview {...base} result={undefined} />);
    expect(screen.getByTestId('image-url')).toHaveTextContent('empty');
    expect(screen.getByText('运行批次：尚未运行')).toBeVisible();
  });

  it('exposes common scalar parameters for inline adjustment in the preview dock', () => {
    const catalog: NodeCatalogItem[] = [{
      type: 'image.threshold', displayName: '阈值', category: '图像', description: '',
      inputs: [], outputs: [],
      parameters: [{ name: 'threshold', label: '阈值', type: 'number', defaultValue: 80, internal: false }],
      declaresActions: false, declaresFrames: false, declaresTransformFrames: false,
      declaresOutputFrames: false, declaresRoiImageBindings: false
    }];
    const onParameterChange = vi.fn();
    const selectedNodes = nodes.map((node) => node.id === 'target'
      ? { ...node, data: { ...node.data, typeKey: 'image.threshold', parameters: { threshold: 80 } } }
      : node);
    render(<WorkflowImagePreview {...base} nodes={selectedNodes} catalog={catalog} result={undefined}
      onParameterChange={onParameterChange} />);

    expect(screen.getByText('快速调参')).toBeInTheDocument();
    fireEvent.change(screen.getByRole('spinbutton', { name: '阈值' }), { target: { value: '125' } });
    expect(onParameterChange).toHaveBeenCalledWith('target', 'threshold', 125);
  });

  it('loads the exact connected upstream image port for node input preview', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => ({ images: [
      { nodeId: 'source', portName: 'image', width: 100, height: 100 },
      { nodeId: 'source', portName: 'roiMask', width: 60, height: 60 },
      { nodeId: 'target', portName: 'image', width: 60, height: 60 }
    ] }) })));
    render(<WorkflowImagePreview {...base} edges={[{ id: 'edge', source: 'source', sourceHandle: 'roiMask', target: 'target', targetHandle: 'image' }]} />);
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/target/image'));
    fireEvent.click(screen.getByRole('radio', { name: '节点输入' }));
    expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/source/image?portName=roiMask');
  });

  it.each([['roiMask', 'ROI 蒙版'], ['mapRows', '映射行坐标图'], ['mapColumns', '映射列坐标图']])('lets the user inspect localized output %s', async (port, label) => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => ({ images: [
      { nodeId: 'target', portName: 'image', width: 100, height: 100 },
      { nodeId: 'target', portName: port, width: 100, height: 100 }
    ] }) })));
    render(<WorkflowImagePreview {...base} />);
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/target/image'));
    fireEvent.mouseDown(screen.getByRole('combobox', { name: '输出图像端口' }));
    fireEvent.click((await screen.findAllByText(label)).at(-1)!);
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent(`/nodes/target/image?portName=${port}`));
  });

  it('wires the linked comparison source and locks the current run result until unlocked', async () => {
    availableImages();
    const view = render(<WorkflowImagePreview {...base} />);
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/run-1/nodes/target/image'));
    expect(screen.getByTestId('image-url')).toHaveAttribute('data-compare', expect.stringContaining('/run-1/nodes/source/image'));
    fireEvent.click(screen.getByRole('button', { name: '锁定结果' }));
    expect(screen.getByText(/已锁定运行/)).toBeVisible();
    view.rerender(<WorkflowImagePreview {...base} result={{ ...result, runId: 'run-2' }} />);
    await act(async () => { await Promise.resolve(); });
    expect(screen.getByTestId('image-url')).toHaveTextContent('/run-1/nodes/target/image');
    expect(screen.getByText('新运行结果已到达，当前仍显示锁定结果')).toBeVisible();
    fireEvent.click(screen.getByRole('button', { name: '解锁结果' }));
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/run-2/nodes/target/image'));
  });

  it('releases a removed pinned node and does not silently pin it again after undo', async () => {
    availableImages();
    const view = render(<WorkflowImagePreview {...base} />);
    await waitFor(() => expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/target/image'));
    fireEvent.click(screen.getByRole('button', { name: '固定节点' }));
    view.rerender(<WorkflowImagePreview {...base} nodes={[nodes[0]]} selectedId="source" />);
    expect(screen.getByRole('button', { name: '固定节点' })).toBeVisible();
    view.rerender(<WorkflowImagePreview {...base} selectedId="source" />);
    expect(screen.getByTestId('image-url')).toHaveTextContent('/nodes/source/image');
  });
});
