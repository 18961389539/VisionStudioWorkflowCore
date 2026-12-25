import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import MetrologyPage from '../pages/metrology/MetrologyPage';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

class ResizeObserverStub {
  observe() { /* jsdom 不提供布局 */ }
  unobserve() { /* no-op */ }
  disconnect() { /* no-op */ }
}

beforeEach(() => {
  vi.stubGlobal('ResizeObserver', ResizeObserverStub);
  vi.stubGlobal('matchMedia', vi.fn(() => ({
    matches: false,
    media: '',
    addListener() { /* no-op */ },
    removeListener() { /* no-op */ },
    addEventListener() { /* no-op */ },
    removeEventListener() { /* no-op */ },
    dispatchEvent() { return false; },
  })));
});

const studySummary = {
  id: 'study-grr-1',
  name: 'GR&R 多人员验证',
  studyType: 'GageRr',
  acquisitionMode: 'LiveReacquire',
  status: 'Completed',
  qualityGrade: 'Fail',
  reasonCode: 'grrExceeded',
  sampleCount: 30,
  percentGrr: 34.5,
  percentTolerance: 28.2,
  createdAt: '2026-12-22T08:00:00Z',
};

const studyDetail = {
  ...studySummary,
  accuracyClaim: 'NotAssessed',
  equipment: {
    stationId: 'ST-01',
    cameraId: 'CAM-01',
  },
  evidence: {
    status: 'Verified',
    distinctCaptureIds: 30,
    distinctImageHashes: 30,
    message: '30 distinct captures verified.',
  },
  statistics: {
    sampleCount: 30,
    mean: 10.002,
    standardDeviation: 0.015,
    minimum: 9.97,
    max: 10.03,
    maximum: 10.03,
    range: 0.06,
    percentGrr: 34.5,
    percentEv: 28.4,
    percentAv: 19.6,
    distinctCategories: 3,
  },
  samples: [
    { index: 1, value: 10.001, appraiser: 'A', part: 'P1', trial: 1, captureId: 'c1', imageHash: 'h1' },
  ],
};

const aiExplainResponse = {
  explanationId: 'met-ai-001',
  studyId: 'study-grr-1',
  studyName: 'GR&R 多人员验证',
  studyType: 'GageRr',
  studyStatus: 'Completed',
  qualityGrade: 'Fail',
  verdict: 'Fail',
  grrVerdict: 'Fail',
  ndcVerdict: 'Fail',
  dominantVariationSource: 'EV',
  percentGrr: 34.5,
  percentEv: 28.4,
  percentAv: 19.6,
  distinctCategories: 3,
  executiveSummary: '测量系统 %GRR 达到 34.5%（>30% 不可接受），且 ndc=3（<5），主要变异来源于设备重复性（EV）。',
  ruleSummary: '规则基线：GRR Fail，NDC Fail，主导变异源 EV。',
  issues: [
    {
      code: 'GRR_EXCEEDED',
      category: 'RepeatabilityAndReproducibility',
      severity: 'High',
      title: '%GRR 超出可接受阈值（34.5%）',
      detail: '设备重复性变异 EV=28.4% 高于人员再现性 AV=19.6%。',
      metricName: 'PercentGrr',
      actualValue: 34.5,
      threshold: '<= 30%',
      recommendedActions: ['检查光源稳定性与夹具重复定位精度'],
    },
    {
      code: 'NDC_INSUFFICIENT',
      category: 'Discrimination',
      severity: 'High',
      title: '可区分分类数不足（ndc=3）',
      detail: '当前系统分辨力不足以区分工件间真实差异。',
      metricName: 'DistinctCategories',
      actualValue: 3,
      threshold: '>= 5',
    },
  ],
  recommendedActions: [
    '检查光源稳定性与夹具重复定位精度',
    '提高成像像素分辨率或优化亚像素边缘提取参数',
  ],
  providerId: 'openai-compatible',
  modelVersion: 'gpt-5',
  aiUsed: true,
  auditTraceId: 'met-trace-001',
  generatedAt: '2026-12-25T07:50:00Z',
};

describe('metrology page AI explain', () => {
  it('calls metrologyExplain and renders verdicts, out-of-spec issues, and recommended actions', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/metrology/studies') {
        return new Response(JSON.stringify([studySummary]), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/metrology/studies/study-grr-1') {
        return new Response(JSON.stringify(studyDetail), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/ai/metrology/studies/study-grr-1/explain') {
        expect(init?.method).toBe('POST');
        return new Response(JSON.stringify(aiExplainResponse), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        });
      }
      return new Response('Not Found', { status: 404 });
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<MetrologyPage />);

    await waitFor(() => expect(screen.getByText('GR&R 多人员验证')).toBeTruthy());
    fireEvent.click(screen.getByRole('button', { name: /详\s*情/ }));

    await waitFor(() => expect(screen.getByRole('button', { name: 'AI 结论摘要与超差定位' })).toBeTruthy());
    fireEvent.click(screen.getByRole('button', { name: 'AI 结论摘要与超差定位' }));

    await waitFor(() => expect(screen.getByText(aiExplainResponse.executiveSummary)).toBeTruthy());
    expect(screen.getByText('EV')).toBeTruthy();
    expect(screen.getByText('%GRR 超出可接受阈值（34.5%）')).toBeTruthy();
    expect(screen.getAllByText('PercentGrr').length).toBeGreaterThanOrEqual(2);
    expect(screen.getAllByText('34.500').length).toBeGreaterThanOrEqual(2);
    expect(screen.getByText('<= 30%')).toBeTruthy();
    expect(screen.getByText('可区分分类数不足（ndc=3）')).toBeTruthy();
    expect(screen.getByText('>= 5')).toBeTruthy();
    expect(screen.getByText('检查光源稳定性与夹具重复定位精度')).toBeTruthy();
    expect(screen.getByText('提高成像像素分辨率或优化亚像素边缘提取参数')).toBeTruthy();
  });

  it('displays an error alert when metrologyExplain fails', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url === '/api/metrology/studies') {
        return new Response(JSON.stringify([studySummary]), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/metrology/studies/study-grr-1') {
        return new Response(JSON.stringify(studyDetail), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url === '/api/ai/metrology/studies/study-grr-1/explain') {
        return new Response(JSON.stringify({ detail: 'ai service unavailable' }), {
          status: 503, headers: { 'Content-Type': 'application/problem+json' },
        });
      }
      return new Response('Not Found', { status: 404 });
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<MetrologyPage />);

    await waitFor(() => expect(screen.getByText('GR&R 多人员验证')).toBeTruthy());
    fireEvent.click(screen.getByRole('button', { name: /详\s*情/ }));

    await waitFor(() => expect(screen.getByRole('button', { name: 'AI 结论摘要与超差定位' })).toBeTruthy());
    fireEvent.click(screen.getByRole('button', { name: 'AI 结论摘要与超差定位' }));

    await waitFor(() => expect(screen.getByText('AI 结论摘要生成失败')).toBeTruthy());
    expect(screen.getByText(/ai service unavailable/)).toBeTruthy();
  });
});
