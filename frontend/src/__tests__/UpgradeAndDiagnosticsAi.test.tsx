import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const { apiFetch, apiJson } = vi.hoisted(() => ({
  apiFetch: vi.fn(),
  apiJson: vi.fn()
}));

vi.mock('../services/apiClient', () => ({
  NO_TIMEOUT: 0,
  apiFetch,
  apiJson,
  readJsonResponse: (res: Response) => res.json()
}));

vi.mock('@microsoft/signalr', () => {
  const connection = {
    state: 'Disconnected',
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    start: () => Promise.resolve(),
    stop: () => Promise.resolve()
  };
  const builder: Record<string, unknown> = {};
  builder.withUrl = () => builder;
  builder.withAutomaticReconnect = () => builder;
  builder.configureLogging = () => builder;
  builder.build = () => connection;
  return {
    HubConnectionBuilder: function HubConnectionBuilder() { return builder; },
    HubConnectionState: { Disconnected: 'Disconnected' },
    LogLevel: { Warning: 'Warning' }
  };
});

import DiagnosticsPanel from '../components/DiagnosticsPanel';
import UpgradePreflightModal from '../components/UpgradePreflightModal';
import type { DeploymentPreflightReport } from '../domain/types';
import type { UpgradePreflightBundle, UpgradePreflightSummary } from '../domain/upgradeTypes';
import { ai, upgrade } from '../services/endpoints';

function okJson(body: unknown): Response {
  return {
    ok: true,
    status: 200,
    headers: new Headers({ 'Content-Type': 'application/json' }),
    json: () => Promise.resolve(body),
    text: () => Promise.resolve(JSON.stringify(body))
  } as unknown as Response;
}

function errorJson(status: number, title: string): Response {
  const payload = { title, detail: title, status };
  return {
    ok: false,
    status,
    headers: new Headers({ 'Content-Type': 'application/problem+json' }),
    json: () => Promise.resolve(payload),
    text: () => Promise.resolve(JSON.stringify(payload))
  } as unknown as Response;
}

const bundleSummary: UpgradePreflightSummary = {
  bundleId: 'upg-bundle-1',
  generatedAt: '2026-12-25T08:00:00Z',
  targetRuntimeVersion: '2.4.0',
  catalogHash: 'hash-abc',
  totalDocumentsScanned: 3,
  needsMigrationCount: 1,
  blockedCount: 1,
  rollbackBackupId: null
};

const bundleDetail: UpgradePreflightBundle = {
  bundleId: 'upg-bundle-1',
  generatedAt: '2026-12-25T08:00:00Z',
  targetRuntimeVersion: '2.4.0',
  catalogHash: 'hash-abc',
  recipeCompatibility: {
    generatedAt: '2026-12-25T08:00:00Z',
    runtimeVersion: '2.4.0',
    catalogHash: 'hash-abc',
    totalDocumentsScanned: 3,
    compatibleCount: 1,
    needsMigrationCount: 1,
    blockedCount: 1,
    items: []
  },
  nodeMigration: {
    generatedAt: '2026-12-25T08:00:00Z',
    written: false,
    totalNodesScanned: 0,
    nodesNeedingMigration: 0,
    nodesMigrated: 0,
    nodesBlocked: 0,
    documents: [],
    legacyTelemetry: [],
    blockingReasons: []
  },
  configDiff: {
    generatedAt: '2026-12-25T08:00:00Z',
    totalDiffEntries: 0,
    parameterChangeCount: 0,
    portChangeCount: 0,
    defaultChangeCount: 0,
    unitChangeCount: 0,
    coordinateChangeCount: 0,
    backendChangeCount: 0,
    nodeDiffs: [],
    fieldAssetBaseline: {
      savedWorkflowCount: 0,
      jobCount: 0,
      jobVersionCount: 0,
      moduleCount: 0,
      resultRecordCount: 0,
      validationRunCount: 0,
      calibrationAssetCount: 0,
      cameraCount: 0,
      cameraFeatureProfileCount: 0,
      cameraSyncGroupCount: 0,
      runTraceCount: 0,
      robotTraceFileCount: 0,
      pluginCount: 0,
      siteConfigPresent: false
    }
  },
  rollbackPoint: {
    created: false,
    backupId: null,
    createdAt: null,
    visionStudioVersion: '2.4.0',
    schemaVersion: 12,
    includesArtifacts: false,
    includesSystemAssets: false,
    archiveBytes: null,
    restoreInstructions: 'restore',
    protectedData: []
  },
  verificationChecklist: {
    generatedAt: '2026-12-25T08:00:00Z',
    totalItems: 0,
    mandatoryBlockingItems: 0,
    items: []
  }
};

const preflightReport: DeploymentPreflightReport = {
  checkedAt: '2026-12-25T02:00:00Z',
  mode: 'Api',
  machineName: 'LINE-PC-01',
  osDescription: 'Microsoft Windows 11',
  overallStatus: 'Warn',
  ready: true,
  summary: { total: 12, passed: 10, warned: 1, failed: 0, skipped: 1 },
  checks: []
};

describe('UpgradePreflightModal & DiagnosticsPanel 只读 AI 解读 UI', () => {
  beforeEach(() => {
    apiFetch.mockReset();
    apiJson.mockReset();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    vi.stubGlobal('matchMedia', vi.fn(() => ({ matches: false, addEventListener() {}, removeEventListener() {} })));
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it('UpgradePreflightModal 点击「AI 兼容性解读」带上 bundleId 调用 ai.upgradeExplain 并展示风险、发现与迁移顺序（不触发迁移）', async () => {
    apiFetch.mockImplementation((input?: RequestInfo | URL) => {
      const url = String(input ?? '');
      if (url === upgrade.reports) return Promise.resolve(okJson([bundleSummary]));
      if (url === upgrade.report('upg-bundle-1')) return Promise.resolve(okJson(bundleDetail));
      return Promise.resolve(okJson({}));
    });

    apiJson.mockImplementation((input?: RequestInfo | URL) => {
      const url = String(input ?? '');
      if (url === ai.upgradeExplain) {
        return Promise.resolve({
          explanationId: 'upg-ai-001',
          bundleId: 'upg-bundle-1',
          sourceMode: 'ExistingBundle',
          targetRuntimeVersion: '2.4.0',
          catalogHash: 'hash-abc',
          riskLevel: 'High',
          totalDocumentsScanned: 3,
          compatibleCount: 1,
          needsMigrationCount: 1,
          blockedCount: 1,
          deprecatedNodeTypeCount: 1,
          contractBreakingChangeCount: 1,
          findings: [
            {
              code: 'DEPRECATED_NODE_TYPE',
              category: 'DeprecatedNodeType',
              severity: 'Medium',
              title: '检测到已弃用节点类型 legacy.blur → image.gaussianBlur',
              detail: '关联文档 1 个',
              affectedDocuments: ['wf-line-a'],
              affectedNodeTypes: ['legacy.blur', 'image.gaussianBlur'],
              remediation: '先执行契约迁移预演确认快照'
            }
          ],
          suggestedMigrationOrder: [
            '1. 创建回滚点并先执行只读预演',
            '2. 优先处理阻断工作流 wf-line-a'
          ],
          executiveSummary: '发现 1 个阻断项与 1 个已弃用节点类型，建议先创建回滚点再分批迁移。',
          ruleSummary: '规则摘要',
          providerId: 'local-rules',
          modelVersion: 'upgrade-ai-rules-v1',
          aiUsed: false,
          auditTraceId: 'upg-trace-001',
          generatedAt: '2026-12-25T08:05:00Z'
        });
      }
      return Promise.resolve({});
    });

    render(<UpgradePreflightModal open onClose={() => {}} />);

    await screen.findByText('1. 配方兼容性报告');
    const btn = screen.getByRole('button', { name: 'AI 兼容性解读' });
    fireEvent.click(btn);

    expect(await screen.findByText(/发现 1 个阻断项与 1 个已弃用节点类型/)).toBeInTheDocument();
    expect(screen.getByText(/风险等级: High/)).toBeInTheDocument();
    expect(screen.getByText(/DEPRECATED_NODE_TYPE/)).toBeInTheDocument();
    expect(screen.getByText('1. 创建回滚点并先执行只读预演')).toBeInTheDocument();

    const explainCall = apiJson.mock.calls.find(([url]) => url === ai.upgradeExplain);
    expect(explainCall).toBeDefined();
    expect(JSON.parse(String(explainCall?.[1]?.body))).toMatchObject({ bundleId: 'upg-bundle-1', useAiNarrative: true });
    expect(apiJson.mock.calls.some(([url]) => String(url).includes('migrate-contracts'))).toBe(false);
  });

  it('UpgradePreflightModal 在 ai.upgradeExplain 失败时展示错误提示', async () => {
    apiFetch.mockImplementation((input?: RequestInfo | URL) => {
      const url = String(input ?? '');
      if (url === upgrade.reports) return Promise.resolve(okJson([bundleSummary]));
      if (url === upgrade.report('upg-bundle-1')) return Promise.resolve(okJson(bundleDetail));
      return Promise.resolve(okJson({}));
    });
    apiJson.mockRejectedValue(new Error('升级解读服务不可用'));

    render(<UpgradePreflightModal open onClose={() => {}} />);

    await screen.findByText('1. 配方兼容性报告');
    fireEvent.click(screen.getByRole('button', { name: 'AI 兼容性解读' }));

    expect(await screen.findByText('AI 兼容性解读失败')).toBeInTheDocument();
    expect(screen.getAllByText('升级解读服务不可用').length).toBeGreaterThan(0);
  });

  it('DiagnosticsPanel 在运行诊断与部署预检页签分别支持 AI 解读与错误提示', async () => {
    let failPreflightExplain = false;
    apiFetch.mockImplementation((input?: RequestInfo | URL) => {
      const url = String(input ?? '');
      if (url.includes('diagnostics/assets')) return Promise.resolve(okJson([]));
      if (url.includes('diagnostics/events')) return Promise.resolve(okJson([]));
      if (url.includes('diagnostics/summary')) return Promise.resolve(okJson({ total: 1, healthy: 0, degraded: 1, faulted: 0, offline: 0, updatedAt: '2026-12-25T00:00:00Z' }));
      if (url.includes('diagnostics/deployment-preflight')) return Promise.resolve(okJson(preflightReport));
      if (url === ai.diagnosticsCenterExplain) {
        return Promise.resolve(okJson({
          explanationId: 'center-ai-001',
          mode: 'DiagnosticsCenter',
          overallStatus: 'Degraded',
          ready: null,
          totalCheckedOrAssets: 1,
          criticalOrFailCount: 0,
          warningOrDegradedCount: 1,
          issues: [
            {
              id: 'cam-1-timeout',
              source: 'AssetHealth',
              category: 'Camera',
              severity: 'Warning',
              title: '主相机 cam-1 采图超时降级',
              summary: '最近 5 分钟内发生 3 次取流超时',
              priorityRank: 1,
              remediation: '检查 GigE 网卡巨帧与触发线缆'
            }
          ],
          remediationChecklist: ['检查相机供电与千兆网口链路状态'],
          troubleshootingPriorityOrder: ['优先排查 cam-1 链路后再复测工作流'],
          executiveSummary: '当前 1 台相机处于降级状态，建议优先排查 cam-1 采图超时。',
          ruleSummary: '规则基线',
          providerId: 'local-rules',
          modelVersion: 'diag-rules-v1',
          aiUsed: false,
          auditTraceId: 'diag-trace-center-1',
          generatedAt: '2026-12-25T08:10:00Z'
        }));
      }
      if (url === ai.diagnosticsPreflightExplain) {
        if (failPreflightExplain) {
          return Promise.resolve(errorJson(503, '预检 AI 服务暂不可用'));
        }
        return Promise.resolve(okJson({
          explanationId: 'preflight-ai-001',
          mode: 'DeploymentPreflight',
          overallStatus: 'Warn',
          ready: true,
          totalCheckedOrAssets: 12,
          criticalOrFailCount: 0,
          warningOrDegradedCount: 1,
          issues: [
            {
              id: 'pdf-browser',
              source: 'DeploymentPreflight',
              category: 'Export',
              severity: 'Warning',
              title: '未检测到无头 PDF 浏览器',
              summary: 'PDF 导出接口将返回 HTTP 501',
              priorityRank: 1,
              remediation: '安装 Edge/Chrome 或配置 VISIONSTUDIO_PDF_BROWSER',
              cliOrConfigGuidance: ['setx VISIONSTUDIO_PDF_BROWSER "C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe"']
            }
          ],
          remediationChecklist: ['配置 VISIONSTUDIO_PDF_BROWSER 环境变量并重启服务'],
          troubleshootingPriorityOrder: ['1. 修复 PDF 导出浏览器路径'],
          executiveSummary: '核心运行环境已就绪，仅 PDF 导出需要补充浏览器路径配置。',
          ruleSummary: '规则基线',
          providerId: 'local-rules',
          modelVersion: 'diag-rules-v1',
          aiUsed: false,
          auditTraceId: 'diag-trace-preflight-1',
          generatedAt: '2026-12-25T08:11:00Z'
        }));
      }
      return Promise.resolve(okJson({}));
    });

    render(<DiagnosticsPanel open onClose={() => {}} />);

    fireEvent.click(await screen.findByRole('button', { name: 'AI 现场排障解读' }));
    expect(await screen.findByText(/当前 1 台相机处于降级状态/)).toBeInTheDocument();
    expect(screen.getByText('主相机 cam-1 采图超时降级')).toBeInTheDocument();
    expect(screen.getByText('检查相机供电与千兆网口链路状态')).toBeInTheDocument();

    fireEvent.click(screen.getByText('部署前置检查 (12 项)'));
    fireEvent.click(await screen.findByRole('button', { name: /AI 预检修复引导/ }));
    expect(await screen.findByText(/核心运行环境已就绪/)).toBeInTheDocument();
    expect(screen.getByText('未检测到无头 PDF 浏览器')).toBeInTheDocument();
    expect(screen.getByText('配置 VISIONSTUDIO_PDF_BROWSER 环境变量并重启服务')).toBeInTheDocument();

    failPreflightExplain = true;
    fireEvent.click(screen.getByRole('button', { name: /AI 预检修复引导/ }));
    await waitFor(() => {
      expect(screen.getByText('AI 预检修复引导失败')).toBeInTheDocument();
    });
  });
});
