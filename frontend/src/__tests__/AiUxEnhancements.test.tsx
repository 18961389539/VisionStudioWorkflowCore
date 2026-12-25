import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { NodeCatalogItem } from '../domain/types';
import type { AiModificationPlan } from '../domain/aiAssistant';
import CommandPalette, { type PaletteCommand } from '../components/CommandPalette';
import AiModificationPlanPanel from '../components/AiModificationPlanPanel';
import { ai } from '../services/endpoints';

const catalog = [] as unknown as NodeCatalogItem[];

const fullTargets: PaletteCommand[] = [
  { key: 'panel:optical-tuning', title: '多光源自动调试', group: 'panel', keywords: 'optical' },
  { key: 'panel:spc', title: 'SPC 看板', group: 'panel', keywords: 'spc' },
  { key: 'panel:calibration', title: '标定', group: 'panel', keywords: 'calibration' },
  { key: 'panel:security', title: '安全与运维管理', group: 'panel', keywords: 'security' },
  { key: 'panel:ai', title: 'AI 视觉调试助手', group: 'panel', keywords: 'ai' }
];

const text = (zh: string) => zh;

const mockPendingPlan: AiModificationPlan = {
  planId: 'plan-pending-1',
  sourceKind: 'Suggestion',
  sourceId: 'sug-1',
  title: '调整二值化阈值',
  summary: '图像过曝导致误检',
  status: 'PendingApproval',
  workflowId: 'wf-1',
  datasetId: 'ds-1',
  changes: [
    {
      changeId: 'chg-1',
      nodeId: 'n1',
      nodeType: 'image.threshold',
      parameter: 'threshold',
      beforeValue: 120,
      afterValue: 145,
      changeType: 'Update',
      riskLevel: 'High',
      safetyDomain: 'JudgmentThreshold',
      reason: '降低反光误检',
      affectedNodeIds: ['n2']
    }
  ],
  impactScope: {
    affectedNodeIds: ['n1'],
    downstreamNodeIds: ['n2'],
    affectedDomains: ['JudgmentThreshold'],
    highestRiskLevel: 'High',
    touchesProduction: false,
    touchesCalibration: false,
    touchesDataDeletion: false,
    touchesJudgmentThresholds: true,
    requiresApproval: true,
    requiredCriticalActionId: 'ai.plan.execute',
    summary: '影响判定阈值节点 n1 及下游 n2'
  },
  requiresApproval: true,
  requiredCriticalActionId: 'ai.plan.execute',
  approvalId: 'appr-999',
  createdAt: '2026-12-25T08:00:00Z'
};

const mockExecutedPlan: AiModificationPlan = {
  ...mockPendingPlan,
  planId: 'plan-exec-2',
  title: '优化圆形定位灵敏度',
  summary: '边缘对比度偏低',
  status: 'Executed',
  requiresApproval: false,
  approvalId: null,
  preExecutionVersionId: 'v-10',
  regressionResult: {
    status: 'Passed',
    compilePassed: true,
    compileErrors: [],
    compileWarnings: [],
    datasetId: 'ds-1',
    totalSamples: 20,
    passedSamples: 20,
    accuracy: 0.98,
    message: '回归测试完成：样本 20/20 通过，准确率 98.0%',
    executedAt: '2026-12-25T08:10:00Z'
  }
};

beforeEach(() => {
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  vi.stubGlobal('matchMedia', () => ({ matches: false, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {} }));
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('CommandPalette AI 智能路由', () => {
  it('输入光学过曝自然语言意图时展示 AI 智能路由并跳转光学调优面板', () => {
    const onRunCommand = vi.fn();
    const onClose = vi.fn();
    render(
      <CommandPalette open onClose={onClose} catalog={catalog} targets={fullTargets}
        onRunCommand={onRunCommand} onAddNode={vi.fn()} />
    );

    const input = screen.getByLabelText('命令面板搜索');
    fireEvent.change(input, { target: { value: '光学过曝怎么办' } });

    expect(screen.getByText('AI 智能路由')).toBeTruthy();
    expect(screen.getByText('AI 路由：打开多光源自动调试')).toBeTruthy();
    expect(screen.getByText('向只读排查 Agent 提问：“光学过曝怎么办”')).toBeTruthy();

    fireEvent.click(screen.getByText('AI 路由：打开多光源自动调试'));
    expect(onRunCommand).toHaveBeenCalledWith('panel:optical-tuning');
    expect(onClose).toHaveBeenCalled();
  });

  it('未匹配到特定 targets key 时安全回退到 open-ai 并支持向只读 Agent 提问', () => {
    const onRunCommand = vi.fn();
    const onAskAiAgent = vi.fn();
    const onClose = vi.fn();
    render(
      <CommandPalette open onClose={onClose} catalog={catalog} targets={[]}
        onRunCommand={onRunCommand} onAddNode={vi.fn()} onAskAiAgent={onAskAiAgent} />
    );

    const input = screen.getByLabelText('命令面板搜索');
    fireEvent.change(input, { target: { value: 'SPC 趋势异常' } });

    expect(screen.getByText('AI 智能路由')).toBeTruthy();
    fireEvent.click(screen.getByText('向只读排查 Agent 提问：“SPC 趋势异常”'));
    expect(onAskAiAgent).toHaveBeenCalledWith('SPC 趋势异常');
    expect(onRunCommand).toHaveBeenCalledWith('open-ai');
    expect(onClose).toHaveBeenCalled();
  });
});

describe('AiModificationPlanPanel 审批风险上下文与案例沉淀', () => {
  it('待审批计划可查看 AI 审批风险上下文（只读展示申请人上下文、拒绝数与核查要点）', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url === ai.plans) {
        return new Response(JSON.stringify([mockPendingPlan]), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      if (url === ai.auditTraces(50)) {
        return new Response(JSON.stringify([]), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      if (url === ai.securityApprovalContext) {
        return new Response(JSON.stringify({
          evaluationId: 'eval-1',
          approvalId: 'appr-999',
          actionId: 'ai.plan.execute',
          requiredCapability: 'ai.plan.execute',
          target: 'plan-pending-1',
          payloadSha256: 'abc',
          status: 'Pending',
          requestedBy: 'operator-alice',
          requestedAt: '2026-12-25T08:00:00Z',
          isExpired: false,
          riskLevel: 'High',
          autoDecisionBlocked: true,
          riskPrompts: ['修改判定阈值将直接影响产线 OK/NG 分流'],
          verificationChecklist: ['核对回归集样本准确率是否达标', '确认已创建执行前版本快照'],
          recentRequesterActions: ['ai.plan.create', 'workflow.save'],
          recentRequesterFailureCount: 2,
          summary: '高危阈值变更审批，需人工双人复核',
          narrative: '只读分析完成',
          providerId: 'local-rules',
          modelVersion: 'security-audit-v1',
          aiUsed: false,
          auditTraceId: 'trace-sec-1',
          createdAt: '2026-12-25T08:01:00Z'
        }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      return new Response('{}', { status: 404 });
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<AiModificationPlanPanel text={text} onApplied={vi.fn()} />);

    const contextBtn = await screen.findByRole('button', { name: 'AI 审批风险上下文' });
    fireEvent.click(contextBtn);

    await waitFor(() => {
      expect(screen.getByText('AI 审批风险上下文（只读）')).toBeTruthy();
    });
    expect(screen.getByText('operator-alice')).toBeTruthy();
    expect(screen.getByText('2')).toBeTruthy();
    expect(screen.getByText('ai.plan.create；workflow.save')).toBeTruthy();
    expect(screen.getByText('核对回归集样本准确率是否达标；确认已创建执行前版本快照')).toBeTruthy();
  });

  it('已执行且验证通过的计划可一键沉淀到案例库并提示 caseId', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === ai.plans) {
        return new Response(JSON.stringify([mockExecutedPlan]), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      if (url === ai.auditTraces(50)) {
        return new Response(JSON.stringify([]), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      if (url === ai.promoteCase) {
        const body = JSON.parse(String(init?.body ?? '{}'));
        expect(body.planId).toBe('plan-exec-2');
        expect(body.title).toBe('优化圆形定位灵敏度');
        expect(body.symptomSummary).toBe('边缘对比度偏低');
        return new Response(JSON.stringify({
          caseId: 'case-2026-001',
          title: body.title,
          symptomSummary: body.symptomSummary,
          nodeTypes: ['image.threshold'],
          changes: mockExecutedPlan.changes,
          tags: [],
          resolutionSummary: '回归测试通过',
          createdAt: '2026-12-25T08:12:00Z'
        }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      return new Response('{}', { status: 404 });
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<AiModificationPlanPanel text={text} onApplied={vi.fn()} />);

    const promoteBtn = await screen.findByRole('button', { name: '沉淀到案例库' });
    fireEvent.click(promoteBtn);

    await waitFor(() => {
      expect(screen.getByText('已成功沉淀至案例库（案例 ID：case-2026-001）')).toBeTruthy();
    });
  });
});
