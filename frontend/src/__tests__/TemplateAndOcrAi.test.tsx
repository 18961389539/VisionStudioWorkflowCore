import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import AlgorithmGovernancePanel from '../components/AlgorithmGovernancePanel';
import TemplateAssetTable from '../components/TemplateAssetTable';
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

describe('OCR rule inference & Template GC AI assistive views', () => {
  it('infers OCR rules from samples and fills the OCR form without auto-saving', async () => {
    stubBrowserApis();
    const calls: { url: string; method: string; body?: string }[] = [];

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push({ url, method, body: typeof init?.body === 'string' ? init.body : undefined });

      if (url === '/api/ai/ocr/suggest-rules' && method === 'POST') {
        return new Response(JSON.stringify({
          suggestedRegex: '^LOT-[0-9]{4}-[0-9]{3}$',
          suggestedPositionalPattern: 'AAA-9999-999',
          suggestedCharset: 'Alphanumeric',
          suggestedMinCharConfidence: 0.75,
          sampleMatchRate: 1.0,
          explanation: '已从 2 条样例推导出定长位置掩码与正则表达式，回测匹配率 100.0%。',
          auditTraceId: 'ai-ocr-001'
        }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }

      return new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } });
    }));

    render(
      <I18nProvider>
        <AlgorithmGovernancePanel open onClose={vi.fn()} />
      </I18nProvider>
    );

    const ocrTab = await screen.findByText('OCR 字符模板');
    fireEvent.click(ocrTab);

    const samplesInput = await screen.findByTestId('ai-ocr-samples-input');
    fireEvent.change(samplesInput, { target: { value: 'LOT-2026-001\nLOT-2026-002' } });

    const suggestBtn = await screen.findByTestId('ai-ocr-suggest-btn');
    fireEvent.click(suggestBtn);

    await waitFor(() => {
      expect(screen.getByTestId('ai-ocr-suggest-result')).toBeInTheDocument();
      expect(screen.getByTestId('ai-ocr-suggested-regex')).toHaveTextContent('^LOT-[0-9]{4}-[0-9]{3}$');
      expect(screen.getByTestId('ai-ocr-suggested-positional')).toHaveTextContent('AAA-9999-999');
      expect(screen.getByTestId('ai-ocr-suggested-charset')).toHaveTextContent('Alphanumeric');
      expect(screen.getByTestId('ai-ocr-match-rate')).toHaveTextContent('100.0%');
    });

    const suggestCall = calls.find((c) => c.url === '/api/ai/ocr/suggest-rules' && c.method === 'POST');
    expect(suggestCall).toBeDefined();
    expect(JSON.parse(suggestCall!.body!)).toEqual({
      samples: ['LOT-2026-001', 'LOT-2026-002'],
      templateName: 'lot-code',
      useAiNarrative: false
    });

    const applyBtn = await screen.findByTestId('ai-ocr-apply-btn');
    fireEvent.click(applyBtn);

    expect(screen.getByTestId('ocr-charset-input')).toHaveValue('Alphanumeric');
    expect(screen.getByTestId('ocr-regex-input')).toHaveValue('^LOT-[0-9]{4}-[0-9]{3}$');
    expect(screen.getByTestId('ocr-positional-input')).toHaveValue('AAA-9999-999');

    // Never auto-saves or auto-activates OCR template
    const createOrActivateCalls = calls.filter(
      (c) => c.url.startsWith('/api/ocr/templates') && c.method === 'POST'
    );
    expect(createOrActivateCalls).toHaveLength(0);
  });

  it('evaluates template asset GC impact in read-only mode without auto-deleting', async () => {
    stubBrowserApis();
    const calls: { url: string; method: string; body?: string }[] = [];

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push({ url, method, body: typeof init?.body === 'string' ? init.body : undefined });

      if (url === '/api/template-assets' && method === 'GET') {
        return new Response(JSON.stringify([
          {
            id: 'tpl-1',
            name: '上盖模板',
            description: '',
            createdAt: '2026-12-01T00:00:00Z',
            updatedAt: '2026-12-02T00:00:00Z',
            latestVersion: 2,
            versions: [
              { version: 1, sha256: 'a'.repeat(64), sizeBytes: 2621440, width: 800, height: 600, contentType: 'image/png', note: '', createdAt: '2026-12-01T00:00:00Z', createdBy: '' },
              { version: 2, sha256: 'b'.repeat(64), sizeBytes: 2621440, width: 800, height: 600, contentType: 'image/png', note: '', createdAt: '2026-12-02T00:00:00Z', createdBy: '' }
            ]
          }
        ]), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }

      if (url === '/api/ai/templates/gc-explain' && method === 'POST') {
        return new Response(JSON.stringify({
          totalAssets: 1,
          reclaimableCount: 1,
          reclaimableBytes: 2621440,
          protectedCount: 1,
          riskLevel: 'Medium',
          summary: '共 1 个模板资产：1 个版本可回收（2.50 MB），1 个版本受保护。',
          recommendations: [
            '保留每个资产的最新 1 个版本，删除前请确认工作流节点未固定引用旧版本。',
            '建议在低峰期执行只读演练后再手动清理。'
          ],
          auditTraceId: 'ai-gc-001'
        }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }

      return new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } });
    }));

    render(
      <I18nProvider>
        <TemplateAssetTable />
      </I18nProvider>
    );

    expect(await screen.findByText('上盖模板')).toBeInTheDocument();

    const gcBtn = await screen.findByTestId('ai-template-gc-explain-btn');
    fireEvent.click(gcBtn);

    await waitFor(() => {
      expect(screen.getByTestId('ai-template-gc-result')).toBeInTheDocument();
      expect(screen.getByTestId('ai-template-gc-reclaimable-count')).toHaveTextContent('1');
      expect(screen.getByTestId('ai-template-gc-reclaimable-bytes')).toHaveTextContent('2.50 MB');
      expect(screen.getByTestId('ai-template-gc-protected-count')).toHaveTextContent('1');
      expect(screen.getByTestId('ai-template-gc-risk-level')).toHaveTextContent('Medium');
      expect(screen.getByTestId('ai-template-gc-recommendations')).toHaveTextContent('保留每个资产的最新 1 个版本');
    });

    const gcCall = calls.find((c) => c.url === '/api/ai/templates/gc-explain' && c.method === 'POST');
    expect(gcCall).toBeDefined();
    expect(JSON.parse(gcCall!.body!)).toEqual({
      assetKind: 'Template',
      retainLatestVersions: 1,
      useAiNarrative: false
    });

    // Never auto-deletes any template asset
    const deleteCalls = calls.filter((c) => c.method === 'DELETE');
    expect(deleteCalls).toHaveLength(0);
  });
});
