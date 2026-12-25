import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import EngineeringTemplatePanel from '../components/EngineeringTemplatePanel';
import WorkflowModulePanel from '../components/WorkflowModulePanel';
import type { WorkflowPayload } from '../domain/types';
import { I18nProvider } from '../i18n/provider';

function stubBrowserApis() {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false,
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn()
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom */ }
    unobserve() { /* no-op */ }
    disconnect() { /* no-op */ }
  });
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

const sampleRecommendResponse = {
  requirement: '锂电电芯尺寸测量与二维码定位',
  preferredIndustry: '锂电',
  extractedKeywords: ['尺寸测量', '视觉定位', 'OCR识别'],
  templates: [
    {
      templateId: 'tpl-battery-metrology',
      name: '电芯尺寸与读码模板',
      category: '锂电',
      latestVersion: 3,
      matchScore: 92.5,
      matchedKeywords: ['尺寸测量', 'OCR识别'],
      parameterAdaptations: ['toleranceMm', 'exposureUs'],
      deviceSlotOverrides: ['cam-top'],
      reason: '匹配尺寸测量与二维码识别核心节点，适配锂电工站。'
    }
  ],
  modules: [
    {
      moduleId: 'mod-locate-part',
      name: '工件定位子流程',
      latestVersion: 2,
      matchScore: 88.0,
      matchedKeywords: ['视觉定位'],
      parameterAdaptations: ['minScore'],
      inputPorts: ['image:Image', 'roi:Region'],
      outputPorts: ['pose:Pose2D'],
      reason: '提供形状匹配定位与坐标输出，可直接复用。'
    }
  ],
  adaptationChecklist: ['确认 cam-top 曝光参数', '核对 toleranceMm 公差阈值'],
  summary: '已匹配 1 个工程模板与 1 个可复用子流程模块（只读推荐）。',
  auditTraceId: 'ai-tm-001'
};

describe('Template & Module AI recommendation UI', () => {
  it('displays read-only AI template and module recommendations in EngineeringTemplatePanel', async () => {
    stubBrowserApis();
    const calls: { url: string; method: string; body?: string }[] = [];

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push({ url, method, body: typeof init?.body === 'string' ? init.body : undefined });

      if (url === '/api/templates' && method === 'GET') {
        return new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      if (url === '/api/ai/templates/recommend' && method === 'POST') {
        return new Response(JSON.stringify(sampleRecommendResponse), {
          status: 200,
          headers: { 'Content-Type': 'application/json' }
        });
      }
      return new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } });
    }));

    render(
      <I18nProvider>
        <EngineeringTemplatePanel />
      </I18nProvider>
    );

    const input = await screen.findByTestId('ai-template-recommend-input');
    fireEvent.change(input, { target: { value: '锂电电芯尺寸测量与二维码定位' } });

    const btn = await screen.findByTestId('ai-template-recommend-btn');
    fireEvent.click(btn);

    await waitFor(() => {
      expect(screen.getByTestId('ai-template-recommend-result')).toBeInTheDocument();
      expect(screen.getByTestId('ai-template-item-tpl-battery-metrology')).toHaveTextContent('92.5');
      expect(screen.getByTestId('ai-template-item-tpl-battery-metrology')).toHaveTextContent('toleranceMm');
      expect(screen.getByTestId('ai-module-item-mod-locate-part')).toHaveTextContent('image:Image');
      expect(screen.getByTestId('ai-module-item-mod-locate-part')).toHaveTextContent('pose:Pose2D');
    });

    const recommendCall = calls.find((c) => c.url === '/api/ai/templates/recommend' && c.method === 'POST');
    expect(recommendCall).toBeDefined();
    expect(JSON.parse(recommendCall!.body!)).toEqual({
      requirement: '锂电电芯尺寸测量与二维码定位',
      maxResults: 5,
      useAiNarrative: false
    });

    // Read-only: must not auto-instantiate or auto-create templates
    const writeCalls = calls.filter(
      (c) => c.method === 'POST' && c.url !== '/api/ai/templates/recommend'
    );
    expect(writeCalls).toHaveLength(0);
  });

  it('displays read-only AI module and template recommendations in WorkflowModulePanel without mutating workflow', async () => {
    stubBrowserApis();
    const calls: { url: string; method: string; body?: string }[] = [];
    const onInsertModule = vi.fn();
    const onUpgradeSelected = vi.fn();
    const prepareWorkflowChange = vi.fn(() => ({
      apply: vi.fn(async () => true),
      cancel: vi.fn(),
      isCurrent: vi.fn(() => true),
      isSameDocument: vi.fn(() => true)
    }));

    const currentWorkflow: WorkflowPayload = {
      id: 'wf-1',
      name: 'Main Workflow',
      nodes: [{ id: 'n1', name: 'Acquire', type: 'vision.acquire', parameters: {} }],
      edges: []
    };

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push({ url, method, body: typeof init?.body === 'string' ? init.body : undefined });

      if (url === '/api/modules' && method === 'GET') {
        return new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      if (url === '/api/ai/templates/recommend' && method === 'POST') {
        return new Response(JSON.stringify(sampleRecommendResponse), {
          status: 200,
          headers: { 'Content-Type': 'application/json' }
        });
      }
      return new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } });
    }));

    render(
      <I18nProvider>
        <WorkflowModulePanel
          open
          onClose={vi.fn()}
          currentWorkflow={currentWorkflow}
          prepareWorkflowChange={prepareWorkflowChange}
          onInsertModule={onInsertModule}
          onUpgradeSelected={onUpgradeSelected}
        />
      </I18nProvider>
    );

    const input = await screen.findByTestId('ai-module-recommend-input');
    fireEvent.change(input, { target: { value: '工件定位与尺寸测量' } });

    const btn = await screen.findByTestId('ai-module-recommend-btn');
    fireEvent.click(btn);

    await waitFor(() => {
      expect(screen.getByTestId('ai-module-recommend-result')).toBeInTheDocument();
      expect(screen.getByTestId('ai-module-rec-mod-locate-part')).toHaveTextContent('88');
      expect(screen.getByTestId('ai-module-rec-mod-locate-part')).toHaveTextContent('image:Image');
      expect(screen.getByTestId('ai-module-rec-mod-locate-part')).toHaveTextContent('提供形状匹配定位与坐标输出，可直接复用。');
      expect(screen.getByTestId('ai-module-tpl-rec-tpl-battery-metrology')).toHaveTextContent('电芯尺寸与读码模板');
    });

    expect(onInsertModule).not.toHaveBeenCalled();
    expect(onUpgradeSelected).not.toHaveBeenCalled();
    const writeCalls = calls.filter(
      (c) => c.method === 'POST' && c.url !== '/api/ai/templates/recommend'
    );
    expect(writeCalls).toHaveLength(0);
  });
});
