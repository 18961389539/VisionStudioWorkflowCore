import '@testing-library/jest-dom/vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import SpcDashboard from '../components/SpcDashboard';
import { jsonResponse } from './fixtures/tuning';
import type { SpcAnalysis, SpcDatasetSummary } from '../domain/types';

const flush = async () => { await act(async () => { for (let i = 0; i < 20; i++) await Promise.resolve(); }); };

function stubBrowserApis() {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false, media: query, onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom 无布局 */ }
    unobserve() { /* no-op */ }
    disconnect() { /* no-op */ }
  });
}

const datasets: SpcDatasetSummary[] = [{
  dataset: 'thickness', recordCount: 12, payloadBytes: 1024,
  firstRecordAt: '2026-11-23T08:00:00Z', lastRecordAt: '2026-11-23T08:10:00Z'
}];

const analysis: SpcAnalysis = {
  dataset: 'thickness', chartType: 'xbarR', subgroupSize: 3, grouping: 'sequential',
  recordsRead: 12, recordsUsed: 12, recordsIgnored: 0, samplesUsed: 12, samplesDropped: 0,
  nonFiniteSamples: 0, subgroupCount: 4, mean: 10.2,
  lowerSpecificationLimit: 8, upperSpecificationLimit: 12,
  capability: {
    cp: 1.15, cpk: 0.92, pp: 1.1, ppk: 0.88,
    lowerSpecificationLimit: 8, upperSpecificationLimit: 12,
    withinSigma: 0.55, overallSigma: 0.58, outOfSpecificationCount: 1
  },
  primaryChart: {
    kind: 'xbar', label: '子组均值 (X̄)', centerLine: 10, upperControlLimit: 10.9, lowerControlLimit: 9.1,
    points: [
      { index: 0, value: 9.8, timestamp: '2026-11-23T08:00:00Z', beyondLimits: false },
      { index: 1, value: 10.3, timestamp: '2026-11-23T08:05:00Z', beyondLimits: false },
      { index: 2, value: 11.4, timestamp: '2026-11-23T08:10:00Z', beyondLimits: true }
    ],
    violations: [{ rule: 'rule1', startIndex: 2, endIndex: 2, description: '第 3 点超出控制上限。' }]
  },
  secondaryChart: {
    kind: 'range', label: '子组极差 (R)', centerLine: 1, upperControlLimit: 2.5, lowerControlLimit: 0,
    points: [
      { index: 0, value: 0.8, timestamp: '2026-11-23T08:00:00Z', beyondLimits: false },
      { index: 1, value: 1.1, timestamp: '2026-11-23T08:05:00Z', beyondLimits: false },
      { index: 2, value: 1.3, timestamp: '2026-11-23T08:10:00Z', beyondLimits: false }
    ],
    violations: []
  },
  warnings: [], truncated: false,
  firstSampleAt: '2026-11-23T08:00:00Z', lastSampleAt: '2026-11-23T08:10:00Z'
};

const explainResponse = {
  explanationId: 'spc-ai-001',
  dataset: 'thickness',
  status: 'OutOfControl',
  detectedAnomalies: ['CPK 不足 (0.92 < 1.33)', 'Rule1 超出控制上限 (#3)'],
  hypotheses: [
    {
      hypothesisId: 'hyp-1',
      category: 'EquipmentDrift',
      title: '工位夹具定位偏移或光源衰减导致均值上漂',
      confidence: 'High',
      rationale: '第 3 子组均值突破 UCL，且 CPK 降至 0.92，符合渐进式均值偏移特征。',
      evidenceSignals: ['X̄ #3 > UCL (11.4 > 10.9)', 'Cpk = 0.92'],
      recommendedActions: ['检查工位 2 夹具锁紧与光源亮度标定', '核对近 24 小时配方与参数变更审计']
    }
  ],
  suggestedInvestigationQuestion: '请排查 thickness 测量工位近期是否存在参数变更、光源标定异常或节点耗时升高？',
  summary: 'thickness 数据集出现超控制上限信号，过程能力 Cpk=0.92 低于 1.33 门槛，建议优先排查工位漂移与近期变更。',
  ruleSummary: 'Rule1 命中 1 次；Cpk=0.92。',
  providerId: 'local-rules',
  modelVersion: 'spc-v1',
  aiUsed: true,
  auditTraceId: 'spc-trace-abc123',
  generatedAt: '2026-11-23T08:12:00Z'
};

const investigationReport = {
  investigationId: 'inv-8801',
  question: explainResponse.suggestedInvestigationQuestion,
  summary: '最近 7 天工位 ST-02 曾发生一次光源曝光参数微调，且卡尺节点耗时上升 18%。',
  narrative: '只读排查发现：2026-11-23 07:30 审计记录显示 ST-02 曝光值由 1200us 调整为 1450us，与 SPC 均值上漂时间点吻合。',
  evidences: [
    {
      category: 'AuditChange',
      title: '工位曝光参数变更',
      severity: 'Warning',
      detail: 'ST-02 曝光参数由 1200us 变更为 1450us'
    }
  ],
  toolCalls: [
    {
      toolName: 'AuditLog.QueryRecentChanges',
      argumentsSummary: 'days=7',
      status: 'Success',
      durationMs: 24
    }
  ],
  recommendedNextSteps: ['对比 ST-02 变更前后样本图像亮度并恢复基线标定'],
  providerId: 'local-agent',
  modelVersion: 'investigator-v1',
  aiUsed: true,
  auditTraceId: 'inv-trace-9902',
  createdAt: '2026-11-23T08:13:00Z'
};

beforeEach(() => {
  window.localStorage.clear();
  stubBrowserApis();
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('SpcDashboard AI trend attribution & investigation integration', () => {
  it('explains SPC trends with current parameters and launches read-only investigation agent', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.startsWith('/api/spc/datasets')) return jsonResponse(datasets);
      if (url.startsWith('/api/spc/series')) return jsonResponse(analysis);
      if (url === '/api/ai/spc/explain') return jsonResponse(explainResponse);
      if (url === '/api/ai/investigate') return jsonResponse(investigationReport);
      return jsonResponse({});
    });
    vi.stubGlobal('fetch', fetchMock);
    const writeText = vi.fn(async () => undefined);
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true
    });

    render(<SpcDashboard open onClose={() => undefined} />);
    await flush();
    await screen.findByText(/主控制图 · 子组均值/);

    // Fill LSL and USL, then switch chartType to individuals (subgroupSize becomes 1)
    fireEvent.change(screen.getByPlaceholderText('LSL'), { target: { value: '8' } });
    fireEvent.change(screen.getByPlaceholderText('USL'), { target: { value: '12' } });
    fireEvent.mouseDown(screen.getAllByRole('combobox')[1]);
    await flush();
    fireEvent.click(screen.getByText('单值 · I-MR', { selector: '.ant-select-item-option-content' }));
    await flush();

    // Trigger AI trend attribution
    fireEvent.click(screen.getByRole('button', { name: 'AI 趋势归因' }));
    await flush();

    const explainCall = fetchMock.mock.calls.find(([url]) => String(url) === '/api/ai/spc/explain');
    expect(explainCall).toBeDefined();
    const explainBody = JSON.parse(String(explainCall?.[1]?.body));
    expect(explainBody).toMatchObject({
      dataset: 'thickness',
      chartType: 'individuals',
      subgroupSize: 1,
      grouping: 'sequential',
      lowerSpecificationLimit: 8,
      upperSpecificationLimit: 12
    });

    // Verify AI attribution card contents
    expect(await screen.findByText('AI 趋势归因分析')).toBeInTheDocument();
    expect(screen.getByText('OutOfControl')).toBeInTheDocument();
    expect(screen.getByText('CPK 不足 (0.92 < 1.33)')).toBeInTheDocument();
    expect(screen.getByText('Rule1 超出控制上限 (#3)')).toBeInTheDocument();
    expect(screen.getByText('工位夹具定位偏移或光源衰减导致均值上漂')).toBeInTheDocument();
    expect(screen.getByText('置信度: High')).toBeInTheDocument();
    expect(screen.getByText('X̄ #3 > UCL (11.4 > 10.9)')).toBeInTheDocument();
    expect(screen.getByText('检查工位 2 夹具锁紧与光源亮度标定')).toBeInTheDocument();
    expect(screen.getByText(explainResponse.summary)).toBeInTheDocument();
    expect(screen.getByText(explainResponse.suggestedInvestigationQuestion)).toBeInTheDocument();

    // Copy suggested question
    fireEvent.click(screen.getByRole('button', { name: '复制排查问题' }));
    await flush();
    expect(writeText).toHaveBeenCalledWith(explainResponse.suggestedInvestigationQuestion);

    // Launch read-only investigation agent
    fireEvent.click(screen.getByRole('button', { name: '联动只读排查 Agent' }));
    await flush();

    const investigateCall = fetchMock.mock.calls.find(([url]) => String(url) === '/api/ai/investigate');
    expect(investigateCall).toBeDefined();
    const investigateBody = JSON.parse(String(investigateCall?.[1]?.body));
    expect(investigateBody.question).toBe(explainResponse.suggestedInvestigationQuestion);

    // Verify investigation report summary
    expect(await screen.findByText('只读排查 Agent 报告摘要')).toBeInTheDocument();
    expect(screen.getByText(investigationReport.summary)).toBeInTheDocument();
    expect(screen.getByText(investigationReport.narrative)).toBeInTheDocument();
    expect(screen.getByText('工位曝光参数变更')).toBeInTheDocument();
    expect(screen.getByText('对比 ST-02 变更前后样本图像亮度并恢复基线标定')).toBeInTheDocument();
  });

  it('shows error alerts when spcExplain or investigate fails', async () => {
    let failInvestigate = false;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.startsWith('/api/spc/datasets')) return jsonResponse(datasets);
      if (url.startsWith('/api/spc/series')) return jsonResponse(analysis);
      if (url === '/api/ai/spc/explain') {
        if (!failInvestigate) return jsonResponse({ detail: 'AI 服务暂不可用' }, 503);
        return jsonResponse(explainResponse);
      }
      if (url === '/api/ai/investigate') return jsonResponse({ detail: '只读排查超时' }, 504);
      return jsonResponse({});
    }));

    render(<SpcDashboard open onClose={() => undefined} />);
    await flush();
    await screen.findByText(/主控制图 · 子组均值/);

    // First: spcExplain error
    fireEvent.click(screen.getByRole('button', { name: 'AI 趋势归因' }));
    await flush();
    expect(await screen.findByText('AI 趋势归因失败')).toBeInTheDocument();
    expect(screen.getByText(/AI 服务暂不可用/)).toBeInTheDocument();

    // Second: spcExplain succeeds, investigate fails
    failInvestigate = true;
    fireEvent.click(screen.getByRole('button', { name: /AI 趋势归因/ }));
    await flush();
    expect(await screen.findByText('AI 趋势归因分析')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: '联动只读排查 Agent' }));
    await flush();
    expect(await screen.findByText('只读排查 Agent 调用失败')).toBeInTheDocument();
    expect(screen.getByText(/只读排查超时/)).toBeInTheDocument();
  });
});
