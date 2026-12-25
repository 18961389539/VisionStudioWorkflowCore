import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import AcceptanceReportPanel, {
  type AcceptanceSummaryAiResponse,
  type BenchmarkExplainAiResponse,
} from '../components/AcceptanceReportPanel';
import {
  RecipeDeliveryInbox,
  RecipeRolloutDialog,
  type DeliveryRiskEvaluateResponse,
} from '../components/ProductionRecipeRollouts';
import type { ContractDto, JobDescriptor } from '../domain/types';
import { I18nProvider } from '../i18n/provider';
import { ai } from '../services/endpoints';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });

const job = (id: string, name: string, publishedVersion: number | null): JobDescriptor =>
  ({
    id,
    name,
    description: '',
    createdAt: '2026-12-01T00:00:00Z',
    updatedAt: '2026-12-24T00:00:00Z',
    latestVersion: 2,
    publishedVersion,
    publishedDependencyManifestHash: null,
    versions: [
      { version: 1, workflowHash: 'hash-1', createdAt: '2026-12-01T00:00:00Z', note: '', published: false, bindingCount: 0 },
      { version: 2, workflowHash: 'hash-2', createdAt: '2026-12-24T00:00:00Z', note: '', published: publishedVersion === 2, bindingCount: 0 },
    ],
    publicationHistory: [],
  }) as unknown as JobDescriptor;

type Station = ContractDto<'ProductionStationOverview'>;
const station = (id: string, name: string): Station =>
  ({
    id,
    name,
    operatorUrl: `/?station=${id}`,
    connection: 'Online',
    lastCheckedAt: null,
    lastSeenAt: null,
    status: null,
    target: null,
    versionCheck: 'NotConfigured',
    recipeDeliveryEnabled: true,
    productionControlEnabled: false,
  }) as unknown as Station;

const sampleDeliveryRisk = (overrides: Partial<DeliveryRiskEvaluateResponse> = {}): DeliveryRiskEvaluateResponse => ({
  evaluationId: 'deliv-risk-1',
  jobId: 'job-1',
  stationId: 's1',
  riskLevel: 'High',
  totalDeliveriesEvaluated: 2,
  stationCount: 2,
  hasVersionDrift: true,
  pendingConfirmationCount: 1,
  unvalidatedDeliveryCount: 1,
  highLatencyNodeCount: 1,
  timeoutRiskNodeCount: 0,
  factors: [
    {
      category: 'VersionDrift',
      severity: 'High',
      title: '工单 job-1 存在多工位版本漂移',
      detail: 's1 与 s2 接收的配方源版本不一致。',
      jobId: 'job-1',
    },
    {
      category: 'NodeLatencyBottleneck',
      severity: 'Medium',
      title: '节点 inference.obb P95 耗时偏高',
      detail: 'P95=245.0ms（关注阈值 200ms）。',
      nodeType: 'inference.obb',
    },
  ],
  prePublishChecklist: [
    '核对各工位最近下发回执的 SourceVersion 与 WorkflowHash，统一版本后再执行发布。',
    '本评估为只读检查，不会自动发布或切换配方；正式发布前请确认产线节拍与工位状态。',
  ],
  summary: '配方发布风险等级：High。共评估 2 条下发回执（覆盖 2 个工位），多工位版本漂移=是。',
  narrative: '存在多工位版本漂移与高耗时节点瓶颈，建议先统一版本并复核节拍后再人工发布。',
  providerId: 'local-rules',
  modelVersion: 'delivery-risk-v1',
  aiUsed: false,
  auditTraceId: 'ai-deliv-1',
  createdAt: '2026-12-25T08:00:00Z',
  ...overrides,
});

const sampleAcceptanceSummary = (overrides: Partial<AcceptanceSummaryAiResponse> = {}): AcceptanceSummaryAiResponse => ({
  evaluationId: 'acc-ai-1',
  reportId: 'FAT-20261225-001',
  reportType: 'FAT',
  projectName: '锂电池顶盖焊缝缺陷检测',
  customerName: '客户制造中心',
  equipmentCode: 'VS-AOI-001',
  conclusion: 'CONDITIONAL_PASS',
  passRatePercent: 99.5,
  totalValidatedSamples: 2000,
  detectionAccuracy: 0.995,
  falsePositiveRate: 0.005,
  falseNegativeRate: 0,
  meetsTakt: true,
  taktP95Ms: 120,
  targetTaktMs: 500,
  uptimePercent: 99.9,
  blockers: [],
  remainingRisks: ['存在 2 条待复核样本需在量产前确认边界阈值。'],
  customerSummary: 'FAT 验收结论：CONDITIONAL_PASS。综合通过率 99.50%，节拍达标。',
  narrative: '整体检测精度与节拍满足 FAT 要求，建议跟进 2 条待复核样本后完成最终签收。',
  providerId: 'local-rules',
  modelVersion: 'acceptance-summary-v1',
  aiUsed: false,
  auditTraceId: 'ai-acc-1',
  createdAt: '2026-12-25T08:00:00Z',
  ...overrides,
});

const sampleBenchmarkExplain = (overrides: Partial<BenchmarkExplainAiResponse> = {}): BenchmarkExplainAiResponse => ({
  evaluationId: 'bench-ai-1',
  pluginId: null,
  evaluatedRunCount: 4,
  degradedPluginCount: 1,
  highFailurePluginCount: 0,
  findings: [
    {
      pluginId: 'plugin.yolo.obb',
      runId: 'bench-run-1',
      pluginVersion: '1.2.0',
      status: 'Completed',
      regressionStatus: 'Warning',
      bestP95Ms: 88.4,
      bestThroughputPerSecond: 24.5,
      observedWorkingSetBytes: 512 * 1024 * 1024,
      maxFailureRate: 0,
      hasLatencyRegression: true,
      hasMemoryRegression: false,
      hasHighFailureRate: false,
      issues: ['检测到耗时/吞吐退化（P95 变化 +18.2%）。'],
      recommendations: ['优先排查 Worker 性能瓶颈阶段 infer，并评估调整并发池大小。'],
    },
  ],
  optimizationSuggestions: ['[plugin.yolo.obb] 优先排查 Worker 性能瓶颈阶段 infer，并评估调整并发池大小。'],
  summary: '共分析 4 条插件基准记录（覆盖 1 个插件），识别耗时/内存退化插件 1 个，失败率偏高插件 0 个。',
  narrative: 'plugin.yolo.obb 出现 P95 耗时退化，建议检查推理阶段并优化并发池。',
  providerId: 'local-rules',
  modelVersion: 'benchmark-explain-v1',
  aiUsed: false,
  auditTraceId: 'ai-bench-1',
  createdAt: '2026-12-25T08:00:00Z',
  ...overrides,
});

beforeEach(() => {
  localStorage.clear();
  vi.stubGlobal(
    'matchMedia',
    vi.fn((query: string) => ({
      matches: false,
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    }))
  );
  vi.stubGlobal(
    'ResizeObserver',
    class {
      observe() {}
      unobserve() {}
      disconnect() {}
    }
  );
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('产线配方下发 AI 发布风险评估', () => {
  it('在分批下发弹窗点击「AI 发布风险评估」调用只读接口并展示风险等级、因子与核查清单', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/jobs') return json([job('job-1', '配方 A', 2)]);
      if (url === '/api/production/recipe-rollouts') return json([]);
      if (url === ai.deliveryPreflightRisk && init?.method === 'POST') {
        return json(sampleDeliveryRisk());
      }
      return json([]);
    });
    vi.stubGlobal('fetch', fetchMock);

    render(
      <I18nProvider>
        <RecipeRolloutDialog
          stations={[station('s1', '工位 1'), station('s2', '工位 2')]}
          onCompleted={vi.fn()}
          onClose={vi.fn()}
        />
      </I18nProvider>
    );

    expect(await screen.findByText('批次记录')).toBeInTheDocument();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: '来源配方' }));
    fireEvent.click(await screen.findByText('配方 A · V2'));
    fireEvent.click(screen.getByRole('checkbox', { name: '工位 1' }));

    fireEvent.click(screen.getByTestId('ai-delivery-risk-btn'));

    const card = await screen.findByTestId('ai-delivery-risk-result');
    expect(card).toHaveTextContent('High');
    expect(card).toHaveTextContent('只读评估 · 不自动下发');
    expect(card).toHaveTextContent('工单 job-1 存在多工位版本漂移');
    expect(card).toHaveTextContent('节点 inference.obb P95 耗时偏高');
    expect(card).toHaveTextContent('发布前核查清单');
    expect(card).toHaveTextContent('核对各工位最近下发回执的 SourceVersion 与 WorkflowHash');

    const aiCalls = fetchMock.mock.calls.filter(([url]) => String(url) === ai.deliveryPreflightRisk);
    expect(aiCalls).toHaveLength(1);
    expect(JSON.parse(String(aiCalls[0][1]?.body))).toEqual({
      jobId: 'job-1',
      stationId: 's1',
      useAiNarrative: true,
    });

    const rolloutPosts = fetchMock.mock.calls.filter(
      ([url, init]) => String(url) === '/api/production/recipe-rollouts' && init?.method === 'POST'
    );
    expect(rolloutPosts).toHaveLength(0);
  });

  it('在工位配方收件箱点击「AI 发布风险评估」支持错误提示与只读结果展示', async () => {
    let failOnce = true;
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/production/recipe-deliveries') return json([]);
      if (url === ai.deliveryPreflightRisk && init?.method === 'POST') {
        if (failOnce) {
          failOnce = false;
          return json({ detail: '评估服务暂不可用' }, 503);
        }
        return json(sampleDeliveryRisk({ riskLevel: 'Low', factors: [], hasVersionDrift: false, pendingConfirmationCount: 0, unvalidatedDeliveryCount: 0, highLatencyNodeCount: 0, summary: '配方发布风险等级：Low。' }));
      }
      return json([]);
    });
    vi.stubGlobal('fetch', fetchMock);

    render(
      <I18nProvider>
        <RecipeDeliveryInbox onPublished={vi.fn()} />
      </I18nProvider>
    );

    const btn = await screen.findByTestId('ai-inbox-risk-btn');
    fireEvent.click(btn);
    expect(await screen.findByText(/评估服务暂不可用/)).toBeInTheDocument();

    fireEvent.click(btn);
    const card = await screen.findByTestId('ai-delivery-risk-result');
    expect(card).toHaveTextContent('Low');
    expect(card).toHaveTextContent('未检测到发布风险因子。');
  });
});

describe('验收报告面板 AI 验收总结与插件基准解读', () => {
  it('未生成报告时点击「AI 验收总结」携带参数上下文并展示结论与遗留风险，并支持「AI 插件基准解读」', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/jobs') return json([{ id: 'job-1', name: 'Job 1' }]);
      if (url === '/api/jobs/job-1') return json({ id: 'job-1', latestVersion: 1, publishedVersion: 1, versions: [{ version: 1, published: true }] });
      if (url === '/api/validation/datasets') return json([{ id: 'ds-1', name: 'Val Set 1' }]);
      if (url === '/api/validation/datasets/ds-1/runs') return json([{ runId: 'vr-1', status: 'Completed' }]);
      if (url === '/api/acceptance-reports') return json([]);
      if (url === '/api/metrology/studies') return json([]);
      if (url === ai.acceptanceSummarize && init?.method === 'POST') return json(sampleAcceptanceSummary());
      if (url === ai.pluginBenchmarkExplain && init?.method === 'POST') return json(sampleBenchmarkExplain());
      return json({});
    });
    vi.stubGlobal('fetch', fetchMock);

    render(
      <I18nProvider>
        <AcceptanceReportPanel open embedded />
      </I18nProvider>
    );

    await waitFor(() => expect(screen.getByTestId('ai-acceptance-summarize-btn')).toBeEnabled());
    fireEvent.click(screen.getByTestId('ai-acceptance-summarize-btn'));

    const summaryCard = await screen.findByTestId('ai-acceptance-summary-result');
    expect(summaryCard).toHaveTextContent('CONDITIONAL_PASS');
    expect(summaryCard).toHaveTextContent('99.50');
    expect(summaryCard).toHaveTextContent('存在 2 条待复核样本需在量产前确认边界阈值。');

    const summarizeCall = fetchMock.mock.calls.find(([url]) => String(url) === ai.acceptanceSummarize);
    expect(summarizeCall).toBeDefined();
    const summarizeBody = JSON.parse(String(summarizeCall?.[1]?.body));
    expect(summarizeBody.generateRequest).toBeDefined();
    expect(summarizeBody.generateRequest.equipmentCode).toBe('VS-AOI-001');
    expect(summarizeBody.useAiNarrative).toBe(true);

    fireEvent.click(screen.getByTestId('ai-benchmark-explain-btn'));
    const benchCard = await screen.findByTestId('ai-benchmark-explain-result');
    expect(benchCard).toHaveTextContent('plugin.yolo.obb');
    expect(benchCard).toHaveTextContent('耗时退化');
    expect(benchCard).toHaveTextContent('优先排查 Worker 性能瓶颈阶段 infer');
  });

  it('已加载报告时点击「AI 验收总结」直接传 reportId，且支持英文模式切换', async () => {
    localStorage.setItem('visionstudio.lang', 'en');
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/jobs') return json([]);
      if (url === '/api/validation/datasets') return json([]);
      if (url === '/api/metrology/studies') return json([]);
      if (url === '/api/acceptance-reports') {
        return json([
          {
            project: {
              reportId: 'FAT-20261225-999',
              projectName: 'Weld Inspection',
              customerName: 'ACME',
              equipmentCode: 'VS-AOI-002',
              stationId: 'Station-1',
              lineName: 'Line-1',
              preparedBy: 'eng',
              generatedAt: '2026-12-25T00:00:00Z',
            },
            hardware: { cameras: [], lights: [], optics: {} },
            versions: { softwareVersion: '0.63.0', jobId: 'job-1', recipeVersion: 1 },
            qualityRates: { totalValidated: 100, falsePositiveCount: 0, falsePositiveRate: 0, falseNegativeCount: 0, falseNegativeRate: 0, detectionAccuracy: 1 },
            repeatability: { qualityGrade: 'Pass', accuracyClaim: 'Assessed', unit: 'mm' },
            takt: { sampleCount: 100, p50Ms: 40, p95Ms: 60, p99Ms: 70, targetTaktMs: 500, meetsTakt: true },
            stability: { totalRuns: 100, successRuns: 100, faultedRuns: 0, uptimePercent: 100, longestSuccessStreak: 100, droppedFrames: 0 },
            failureSamples: [],
            signOff: { conclusion: 'PASS', summary: 'All criteria passed', conditions: [], customerRepresentative: 'A', supplierRepresentative: 'B', acceptanceDate: '2026-12-25' },
          },
        ]);
      }
      if (url === ai.acceptanceSummarize && init?.method === 'POST') {
        return json(sampleAcceptanceSummary({ reportId: 'FAT-20261225-999', conclusion: 'PASS', remainingRisks: [] }));
      }
      return json({});
    });
    vi.stubGlobal('fetch', fetchMock);

    render(
      <I18nProvider>
        <AcceptanceReportPanel open embedded />
      </I18nProvider>
    );

    await screen.findByText(/FAT-20261225-999/);
    fireEvent.click(screen.getByRole('button', { name: 'AI Acceptance Summary' }));

    const summaryCard = await screen.findByTestId('ai-acceptance-summary-result');
    expect(summaryCard).toHaveTextContent('No remaining risks.');

    const summarizeCall = fetchMock.mock.calls.find(([url]) => String(url) === ai.acceptanceSummarize);
    expect(JSON.parse(String(summarizeCall?.[1]?.body))).toEqual({
      reportId: 'FAT-20261225-999',
      useAiNarrative: true,
    });
  });
});
