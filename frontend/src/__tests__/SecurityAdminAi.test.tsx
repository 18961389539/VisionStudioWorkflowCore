import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import SecurityAdminPanel from '../components/SecurityAdminPanel';

const securityMock = vi.fn();

vi.mock('../services/security', () => ({
  useSecurityAccount: () => securityMock(),
}));

function okJson(body: unknown) {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

describe('SecurityAdminPanel AI audit explain', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class {
      observe() { /* noop */ }
      unobserve() { /* noop */ }
      disconnect() { /* noop */ }
    });
    Object.defineProperty(window, 'matchMedia', {
      configurable: true,
      value: vi.fn(() => ({
        matches: false,
        media: '',
        onchange: null,
        addListener: vi.fn(),
        removeListener: vi.fn(),
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
        dispatchEvent: vi.fn(),
      })),
    });
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it('calls ai.securityAuditExplain and renders read-only chain health, anomalies, risk level, and summary without mutating users or policies', async () => {
    const calls: Array<{ method: string; url: string; body?: string }> = [];

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push({ method, url, body: typeof init?.body === 'string' ? init.body : undefined });

      if (url === '/api/security/users') return okJson([]);
      if (url === '/api/security/service-tokens') return okJson([]);
      if (url.startsWith('/api/audit')) return okJson([]);
      if (url === '/api/ai/security/audit-explain' && method === 'POST') {
        return okJson({
          evaluationId: 'sec-aud-12345678',
          lookbackHours: 24,
          inspectedEventCount: 42,
          failedEventCount: 7,
          chainValid: true,
          chainCheckedCount: 128,
          chainFirstInvalidSeq: null,
          chainFirstInvalidReason: null,
          riskLevel: 'High',
          anomalies: [
            {
              anomalyType: 'LoginFailureSpike',
              severity: 'High',
              title: '高频登录失败',
              description: '统计窗口内检测到 5 次登录/认证失败事件，可能存在暴力试探或共享账号口令异常。',
              occurrenceCount: 5,
              relatedActors: ['op1', 'guest'],
              relatedActions: ['auth.login'],
            },
            {
              anomalyType: 'OffHoursCriticalChange',
              severity: 'High',
              title: '非工作时段关键配置变更',
              description: '检测到 2 次非工作时段（<07:00 或 >=20:00）关键配置变更（配方/安全/脚本/权限等），请核实变更授权。',
              occurrenceCount: 2,
              relatedActors: ['admin'],
              relatedActions: ['security.user.update'],
            },
            {
              anomalyType: 'ApprovalRejectionCluster',
              severity: 'Medium',
              title: '高危审批拒绝或拦截聚集',
              description: '统计窗口内检测到 2 次审批拒绝、摘要不匹配或关键操作拦截记录，建议复核申请人操作意图。',
              occurrenceCount: 2,
              relatedActors: ['eng1'],
              relatedActions: ['approval.reject'],
            },
          ],
          summary: '审计分析完成：检查 42 条近期事件（失败 7 条），哈希链完整（已校验 128 条），识别异常 3 项，综合风险等级 High。',
          narrative: '【安全审计只读分析】建议核查 op1 登录失败来源及非工作时段配置变更授权。',
          providerId: 'local-rules',
          modelVersion: 'security-audit-v1',
          aiUsed: false,
          auditTraceId: 'ai-sec-trace-001',
          createdAt: '2026-12-25T08:00:00Z',
        });
      }
      return okJson({});
    }));

    securityMock.mockReturnValue({
      enabled: true,
      user: { id: 'adm1', username: 'admin', displayName: '管理员', role: 'Administrator' },
    });

    render(<SecurityAdminPanel open onClose={() => undefined} />);
    await waitFor(() => expect(calls.some((c) => c.url === '/api/security/users')).toBe(true));

    await act(async () => {
      fireEvent.click(screen.getByText('审计日志与链校验'));
    });

    const aiBtn = screen.getByRole('button', { name: 'AI 审计异常分析' });
    await act(async () => {
      fireEvent.click(aiBtn);
    });

    await waitFor(() => {
      expect(screen.getByText('AI 安全审计异常解读')).toBeTruthy();
    });

    const explainCall = calls.find((c) => c.url === '/api/ai/security/audit-explain');
    expect(explainCall).toBeTruthy();
    expect(explainCall?.method).toBe('POST');
    expect(JSON.parse(explainCall!.body!)).toEqual({
      lookbackHours: 24,
      maxEvents: 500,
      useAiNarrative: true,
    });

    expect(screen.getByText(/高风险 \(High\)/)).toBeTruthy();
    expect(screen.getByText('哈希链健康（已核验 128 条）')).toBeTruthy();
    expect(screen.getByText('只读分析 · 不自动修改用户或策略')).toBeTruthy();
    expect(screen.getByText(/审计分析完成：检查 42 条近期事件/)).toBeTruthy();
    expect(screen.getByText(/【安全审计只读分析】建议核查 op1 登录失败来源/)).toBeTruthy();
    expect(screen.getByText('高频登录失败')).toBeTruthy();
    expect(screen.getByText('非工作时段关键配置变更')).toBeTruthy();
    expect(screen.getByText('高危审批拒绝或拦截聚集')).toBeTruthy();
    expect(screen.getByText(/涉及账号：op1, guest/)).toBeTruthy();

    // Ensure no mutation endpoints were called
    expect(calls.some((c) => c.method !== 'GET' && c.url !== '/api/ai/security/audit-explain')).toBe(false);
  });

  it('displays broken chain details on Critical risk and shows error alert on failure', async () => {
    let shouldFail = false;

    let initialLoaded = false;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/security/users') {
        initialLoaded = true;
        return okJson([]);
      }
      if (url === '/api/security/service-tokens') return okJson([]);
      if (url.startsWith('/api/audit')) return okJson([]);
      if (url === '/api/ai/security/audit-explain' && init?.method === 'POST') {
        if (shouldFail) {
          return new Response(JSON.stringify({ message: '服务暂不可用' }), {
            status: 500,
            headers: { 'Content-Type': 'application/json' },
          });
        }
        return okJson({
          evaluationId: 'sec-aud-broken01',
          lookbackHours: 24,
          inspectedEventCount: 10,
          failedEventCount: 1,
          chainValid: false,
          chainCheckedCount: 42,
          chainFirstInvalidSeq: 42,
          chainFirstInvalidReason: 'hash_mismatch',
          riskLevel: 'Critical',
          anomalies: [
            {
              anomalyType: 'ChainIntegrity',
              severity: 'Critical',
              title: '审计哈希链校验失败',
              description: '审计链在第 42 条记录处校验失败（原因：hash_mismatch），存在篡改或断链风险。',
              occurrenceCount: 1,
              relatedActors: [],
              relatedActions: [],
            },
          ],
          summary: '审计分析完成：哈希链异常（seq=42, hash_mismatch），综合风险等级 Critical。',
          narrative: '哈希链存在异常，请立即核查存储完整性。',
          providerId: 'local-rules',
          modelVersion: 'security-audit-v1',
          aiUsed: false,
          auditTraceId: 'ai-sec-trace-002',
          createdAt: '2026-12-25T08:05:00Z',
        });
      }
      return okJson({});
    }));

    securityMock.mockReturnValue({
      enabled: true,
      user: { id: 'adm1', username: 'admin', displayName: '管理员', role: 'Administrator' },
    });

    render(<SecurityAdminPanel open onClose={() => undefined} />);
    await waitFor(() => expect(initialLoaded).toBe(true));

    await act(async () => {
      fireEvent.click(screen.getByText('审计日志与链校验'));
    });

    const aiBtn = await screen.findByRole('button', { name: 'AI 审计异常分析' });
    await act(async () => {
      fireEvent.click(aiBtn);
    });

    await waitFor(() => {
      expect(screen.getByText('哈希链异常（序号 42）')).toBeTruthy();
    });
    expect(screen.getByText(/严重 \(Critical\)/)).toBeTruthy();
    expect(screen.getByText(/断链原因：hash_mismatch/)).toBeTruthy();
    expect(screen.getByText('审计哈希链校验失败')).toBeTruthy();

    shouldFail = true;
    await act(async () => {
      fireEvent.click(screen.getByText('AI 审计异常分析'));
    });

    await waitFor(() => {
      expect(screen.getByText('AI 审计异常分析失败')).toBeTruthy();
    });
  });
});
