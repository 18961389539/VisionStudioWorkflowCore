import '@testing-library/jest-dom/vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ReplayDebuggerPanel from '../components/ReplayDebuggerPanel';
import type { OfflineReplayContext } from '../domain/types';
import { ai } from '../services/endpoints';
import { jsonResponse } from './fixtures/tuning';

const flush = async () => {
  await act(async () => {
    for (let i = 0; i < 20; i++) await Promise.resolve();
  });
};

function replayContext(runId: string, stationId = 'station-1'): OfflineReplayContext {
  return {
    sourceRunId: runId,
    trace: { stationId } as unknown as OfflineReplayContext['trace'],
    workflow: { id: `wf-${runId}`, name: runId, nodes: [{ id: 'node-1', name: 'node-1', type: 'image.synthetic' }], edges: [] },
    replayable: true,
    hasReplayInput: true,
    hasReplayFrameSet: false,
    orderedNodeIds: ['node-1'],
    executionModel: 'offline'
  };
}

const shadowExplainPayload = {
  analysisId: 'ai-rsh-001',
  stationId: 'station-1',
  shadowSessionId: 'shadow-sess-9',
  sessionActive: true,
  totalCompared: 120,
  totalDisagreements: 9,
  overkillRiskCount: 5,
  missRiskCount: 3,
  errorDisagreementCount: 1,
  otherDisagreementCount: 0,
  dominantTendency: 'OverkillRisk',
  clusters: [
    {
      clusterKey: 'PrimaryOK_ShadowNG|类别:Scratch',
      direction: 'PrimaryOK_ShadowNG',
      tendency: 'OverkillRisk',
      differenceHint: '类别:Scratch',
      count: 5,
      pendingReviewCount: 3,
      confirmedCount: 2,
      averagePrimaryDurationMs: 12.4,
      averageShadowDurationMs: 14.1,
      sampleDisagreementIds: ['d-1', 'd-2'],
      reviewAdvice: '建议抽检人工复核是否为轻微噪点或阈值过严。'
    },
    {
      clusterKey: 'PrimaryNG_ShadowOK|类别:Crack',
      direction: 'PrimaryNG_ShadowOK',
      tendency: 'MissRisk',
      differenceHint: '类别:Crack',
      count: 3,
      pendingReviewCount: 3,
      confirmedCount: 0,
      averagePrimaryDurationMs: 11.0,
      averageShadowDurationMs: 10.5,
      sampleDisagreementIds: ['d-3'],
      reviewAdvice: '建议优先复核确认是否遗漏真实缺陷。'
    },
    {
      clusterKey: 'PrimaryOK_ShadowERROR|异常:Timeout',
      direction: 'PrimaryOK_ShadowERROR',
      tendency: 'ExecutionError',
      differenceHint: '异常:Timeout',
      count: 1,
      pendingReviewCount: 1,
      confirmedCount: 0,
      averagePrimaryDurationMs: 10.0,
      averageShadowDurationMs: 120.0,
      sampleDisagreementIds: ['d-4'],
      reviewAdvice: '建议排查节点异常或调整 ShadowBudgetMs。'
    }
  ],
  reviewRecommendations: [
    '检测到 3 条漏检倾向分歧，建议优先人工复核。',
    '检测到 5 条过杀倾向分歧，建议核查滤波参数。'
  ],
  narrative: '工位 station-1 共发现 9 条影子分歧，过杀倾向为主，建议先复核 Scratch 与 Crack 聚类。',
  providerId: 'local-rules',
  modelVersion: 'replay-shadow-v1',
  aiUsed: false,
  auditTraceId: 'ai-rsh-tr-001',
  createdAt: '2026-12-25T08:30:00Z'
};

beforeEach(() => {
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
    observe() { /* jsdom 无布局 */ }
    unobserve() { /* no-op */ }
    disconnect() { /* no-op */ }
  });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('ReplayDebuggerPanel shadow AI explanation', () => {
  it('点击 AI 影子分歧归因后展示聚类、样本数、复核建议与总结', async () => {
    const fetchMock = vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/traces/run-1/replay/context') {
        return Promise.resolve(jsonResponse(replayContext('run-1', 'station-1')));
      }
      if (url === ai.shadowExplainDisagreements && init?.method === 'POST') {
        return Promise.resolve(jsonResponse(shadowExplainPayload));
      }
      return Promise.resolve(jsonResponse({}));
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<ReplayDebuggerPanel open runId="run-1" onClose={() => undefined} />);
    await flush();

    const btn = await screen.findByRole('button', { name: 'AI 影子分歧归因' });
    fireEvent.click(btn);
    await flush();

    await waitFor(() => {
      expect(screen.getByText('AI 影子分歧归因（只读）')).toBeInTheDocument();
    });

    const explainCall = fetchMock.mock.calls.find(([url]) => String(url) === ai.shadowExplainDisagreements);
    expect(explainCall).toBeDefined();
    expect(JSON.parse(String(explainCall?.[1]?.body))).toEqual({
      stationId: 'station-1',
      take: 200,
      useAiNarrative: true
    });

    expect(screen.getAllByText('OverkillRisk').length).toBeGreaterThan(0);
    expect(screen.getAllByText('MissRisk').length).toBeGreaterThan(0);
    expect(screen.getAllByText('ExecutionError').length).toBeGreaterThan(0);
    expect(screen.getByText('120')).toBeInTheDocument();
    expect(screen.getByText('5（待复核 3）')).toBeInTheDocument();
    expect(screen.getByText('建议抽检人工复核是否为轻微噪点或阈值过严。')).toBeInTheDocument();
    expect(screen.getByText('检测到 3 条漏检倾向分歧，建议优先人工复核。')).toBeInTheDocument();
    expect(screen.getByText(shadowExplainPayload.narrative)).toBeInTheDocument();
  });

  it('接口失败时展示错误提示且切换 runId 后清理旧分析结果', async () => {
    const fetchMock = vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/traces/run-1/replay/context') {
        return Promise.resolve(jsonResponse(replayContext('run-1', 'station-1')));
      }
      if (url === '/api/traces/run-2/replay/context') {
        return Promise.resolve(jsonResponse(replayContext('run-2', 'station-2')));
      }
      if (url === ai.shadowExplainDisagreements && init?.method === 'POST') {
        return Promise.resolve(new Response(JSON.stringify({ detail: '影子服务不可用' }), {
          status: 503,
          headers: { 'Content-Type': 'application/problem+json' }
        }));
      }
      return Promise.resolve(jsonResponse({}));
    });
    vi.stubGlobal('fetch', fetchMock);

    const { rerender } = render(<ReplayDebuggerPanel open runId="run-1" onClose={() => undefined} />);
    await flush();

    fireEvent.click(await screen.findByRole('button', { name: 'AI 影子分歧归因' }));
    await flush();

    await waitFor(() => {
      expect(screen.getByText('AI 影子分歧归因失败')).toBeInTheDocument();
    });

    rerender(<ReplayDebuggerPanel open runId="run-2" onClose={() => undefined} />);
    await flush();

    expect(screen.queryByText('AI 影子分歧归因失败')).toBeNull();
    expect(screen.queryByText('AI 影子分歧归因（只读）')).toBeNull();
  });
});
