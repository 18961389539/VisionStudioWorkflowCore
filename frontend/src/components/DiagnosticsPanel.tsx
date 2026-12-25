import { useCallback, useEffect, useMemo, useState } from 'react';
import { HubConnectionBuilder, HubConnectionState, LogLevel } from '@microsoft/signalr';
import { Alert, Button, Card, Checkbox, Input, InputNumber, Modal, Segmented, Select, Space, Statistic, Table, Tag, Typography } from 'antd';
import type { AssetEventEnvelope, AssetHealthLevel, AssetHealthSnapshot, AssetKind, DeploymentCheckItem, DeploymentCheckStatus, DeploymentPreflightReport, DiagnosticsSummary, FieldObservabilityReport, LogLevelConfiguration, LogLevelName, NodeSpanRecord, NodeSpanSnapshot, RollingLogFormat, RunCounterPersistenceStatus } from '../domain/types';
import { normalizeFieldObservabilityReport, sumSignalValues } from '../domain/fieldObservability';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { apiFetch, NO_TIMEOUT, readJsonResponse } from '../services/apiClient';
import { responseErrorMessage } from '../services/apiErrors';
import { ai, apiUrl, diagnostics } from '../services/endpoints';
import { useSecurityAccount } from '../services/security';

type Props = { open: boolean; onClose: () => void };
type Filter = 'All' | AssetKind;
type PanelTab = 'runtime' | 'preflight';
type PreflightStatusFilter = 'All' | DeploymentCheckStatus;

type DiagnosticsAiIssue = {
  id: string;
  source: string;
  category: string;
  severity: string;
  title: string;
  summary: string;
  priorityRank: number;
  detail?: string | null;
  remediation?: string | null;
  cliOrConfigGuidance?: string[] | null;
};

type DiagnosticsAiExplainResponse = {
  explanationId: string;
  mode: string;
  overallStatus: string;
  ready?: boolean | null;
  totalCheckedOrAssets: number;
  criticalOrFailCount: number;
  warningOrDegradedCount: number;
  issues: DiagnosticsAiIssue[];
  remediationChecklist: string[];
  troubleshootingPriorityOrder: string[];
  executiveSummary: string;
  ruleSummary: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  generatedAt: string;
};

function aiStatusTagColor(status: string): string {
  const normalized = status.toLowerCase();
  if (normalized === 'fail' || normalized === 'critical' || normalized === 'faulted') return 'red';
  if (normalized === 'warn' || normalized === 'warning' || normalized === 'degraded') return 'orange';
  return 'green';
}

function aiIssueAlertType(severity: string): 'error' | 'warning' | 'info' {
  const normalized = severity.toLowerCase();
  if (normalized === 'critical' || normalized === 'fail' || normalized === 'error' || normalized === 'high') return 'error';
  if (normalized === 'warn' || normalized === 'warning' || normalized === 'degraded' || normalized === 'medium') return 'warning';
  return 'info';
}

function DiagnosticsAiCard({
  title,
  result,
  text
}: {
  title: string;
  result: DiagnosticsAiExplainResponse;
  text: (zh: string, en: string) => string;
}) {
  return (
    <Card
      size="small"
      style={{ marginBottom: 12 }}
      title={(
        <Space wrap>
          <span>{title}</span>
          <Tag color={aiStatusTagColor(result.overallStatus)}>{result.overallStatus}</Tag>
          {result.ready !== null && result.ready !== undefined && (
            <Tag color={result.ready ? 'green' : 'red'}>
              {result.ready ? text('就绪', 'Ready') : text('未就绪', 'Not Ready')}
            </Tag>
          )}
          <Tag color={result.aiUsed ? 'purple' : 'default'}>
            {result.aiUsed ? `${result.providerId} / ${result.modelVersion}` : text('规则引擎', 'Rule Engine')}
          </Tag>
          <Typography.Text type="secondary" style={{ fontSize: 12 }}>
            {result.auditTraceId}
          </Typography.Text>
        </Space>
      )}
    >
      <Space orientation="vertical" size={10} style={{ width: '100%' }}>
        <div>
          <Typography.Text strong>{text('摘要：', 'Summary: ')}</Typography.Text>
          <Typography.Text>{result.executiveSummary}</Typography.Text>
          {result.ruleSummary && result.ruleSummary !== result.executiveSummary && (
            <div style={{ marginTop: 4 }}>
              <Typography.Text type="secondary">{text('规则基线：', 'Rule baseline: ')}{result.ruleSummary}</Typography.Text>
            </div>
          )}
        </div>

        <div>
          <Typography.Text strong>{text('问题定位', 'Issue Localization')} ({result.issues.length})</Typography.Text>
          {result.issues.length === 0 ? (
            <div style={{ marginTop: 4 }}>
              <Typography.Text type="secondary">{text('未发现异常或阻断问题。', 'No anomalies or blocking issues detected.')}</Typography.Text>
            </div>
          ) : (
            <Space orientation="vertical" size={6} style={{ width: '100%', marginTop: 6 }}>
              {result.issues.map((issue) => (
                <Alert
                  key={issue.id}
                  type={aiIssueAlertType(issue.severity)}
                  showIcon
                  title={(
                    <Space wrap size={6}>
                      <Tag color={aiStatusTagColor(issue.severity)}>{issue.severity}</Tag>
                      <Tag>{issue.category}</Tag>
                      <span>{issue.title}</span>
                    </Space>
                  )}
                  description={(
                    <div>
                      <div>{issue.summary}</div>
                      {issue.detail && <div className="muted-code" style={{ marginTop: 4 }}>{issue.detail}</div>}
                      {issue.remediation && (
                        <div style={{ marginTop: 4 }}>
                          <Typography.Text type="secondary">{text('修复建议：', 'Remediation: ')}{issue.remediation}</Typography.Text>
                        </div>
                      )}
                      {issue.cliOrConfigGuidance && issue.cliOrConfigGuidance.length > 0 && (
                        <ul style={{ margin: '4px 0 0 18px', padding: 0 }}>
                          {issue.cliOrConfigGuidance.map((cmd, idx) => (
                            <li key={idx}><Typography.Text code>{cmd}</Typography.Text></li>
                          ))}
                        </ul>
                      )}
                    </div>
                  )}
                />
              ))}
            </Space>
          )}
        </div>

        {result.remediationChecklist.length > 0 && (
          <div>
            <Typography.Text strong>{text('修复步骤', 'Remediation Steps')}</Typography.Text>
            <ol style={{ margin: '6px 0 0 18px', padding: 0 }}>
              {result.remediationChecklist.map((step, idx) => (
                <li key={idx}><Typography.Text>{step}</Typography.Text></li>
              ))}
            </ol>
          </div>
        )}

        {result.troubleshootingPriorityOrder.length > 0 && (
          <div>
            <Typography.Text strong>{text('建议排障顺序', 'Troubleshooting Priority Order')}</Typography.Text>
            <ol style={{ margin: '6px 0 0 18px', padding: 0 }}>
              {result.troubleshootingPriorityOrder.map((step, idx) => (
                <li key={idx}><Typography.Text>{step}</Typography.Text></li>
              ))}
            </ol>
          </div>
        )}
      </Space>
    </Card>
  );
}

const levelColor: Record<AssetHealthLevel, string> = {
  Unknown: 'default', Healthy: 'green', Degraded: 'orange', Faulted: 'red', Offline: 'default'
};
const severityColor: Record<string, string> = { Info: 'blue', Warning: 'orange', Error: 'red', Critical: 'magenta' };
const preflightStatusColor: Record<DeploymentCheckStatus, string> = {
  Pass: 'green', Warn: 'orange', Fail: 'red', Skip: 'default'
};

/**
 * 节点 span 快照的形状校验。
 *
 * 端点是后加的：老宿主根本没有它（请求会失败，调用处已经兜住）。但"请求成功、body 不是这个形状"
 * 同样会发生（网关错误页、被中间件包了一层的响应、代理返回的 JSON 壳），而渲染期读
 * `spans.recent.length` 一抛，整个诊断面板会连带其他区块一起白屏。形状不符即当作"没有这份数据"，
 * 面板其余部分照常显示。
 */
function normalizeNodeSpans(raw: unknown): NodeSpanSnapshot | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const value = raw as Partial<NodeSpanSnapshot>;
  if (!Array.isArray(value.recent) || !Array.isArray(value.failures)) return undefined;
  return {
    capturedAt: typeof value.capturedAt === 'string' ? value.capturedAt : '',
    capacity: Number(value.capacity ?? 0),
    captured: Number(value.captured ?? 0),
    overwritten: Number(value.overwritten ?? 0),
    recent: value.recent,
    failures: value.failures
  };
}

export default function DiagnosticsPanel({ open, onClose }: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const { enabled: securityEnabled, user } = useSecurityAccount();
  const canDownloadBundle = !securityEnabled || user?.role === 'Administrator';
  const [assets, setAssets] = useState<AssetHealthSnapshot[]>([]);
  const [events, setEvents] = useState<AssetEventEnvelope[]>([]);
  const [summary, setSummary] = useState<DiagnosticsSummary>();
  const [counters, setCounters] = useState<RunCounterPersistenceStatus>();
  const [spans, setSpans] = useState<NodeSpanSnapshot>();
  const [filter, setFilter] = useState<Filter>('All');
  const [live, setLive] = useState<'connecting' | 'connected' | 'reconnecting' | 'offline'>('offline');
  const [bundleBusy, setBundleBusy] = useState(false);
  const [bundleError, setBundleError] = useState<string>();
  const [fieldOpen, setFieldOpen] = useState(false);
  const [fieldBusy, setFieldBusy] = useState(false);
  const [fieldWindow, setFieldWindow] = useState(60);
  const [fieldImages, setFieldImages] = useState(false);
  const [fieldRedact, setFieldRedact] = useState(true);
  const [fieldNote, setFieldNote] = useState('');
  const [error, setError] = useState<string>();
  const [activeTab, setActiveTab] = useState<PanelTab>('runtime');
  const [preflight, setPreflight] = useState<DeploymentPreflightReport>();
  const [preflightBusy, setPreflightBusy] = useState(false);
  const [preflightError, setPreflightError] = useState<string>();
  const [preflightFilter, setPreflightFilter] = useState<PreflightStatusFilter>('All');
  const [reproBusy, setReproBusy] = useState(false);
  const [logConfig, setLogConfig] = useState<LogLevelConfiguration>();
  const [logConfigBusy, setLogConfigBusy] = useState(false);
  const [fieldObs, setFieldObs] = useState<FieldObservabilityReport>();
  const [fieldObservabilityError, setFieldObservabilityError] = useState<string>();
  const [centerAi, setCenterAi] = useState<DiagnosticsAiExplainResponse>();
  const [centerAiBusy, setCenterAiBusy] = useState(false);
  const [centerAiError, setCenterAiError] = useState<string>();
  const [preflightAi, setPreflightAi] = useState<DiagnosticsAiExplainResponse>();
  const [preflightAiBusy, setPreflightAiBusy] = useState(false);
  const [preflightAiError, setPreflightAiError] = useState<string>();

  const refresh = useCallback(async () => {
    try {
      const [a, e, s, c, n, ll, fo] = await Promise.all([
        apiFetch(apiUrl('diagnostics/assets')), apiFetch(apiUrl('diagnostics/events?take=250')), apiFetch(apiUrl('diagnostics/summary')),
        // 计数器落盘状态是附加信息：单独兜住失败，不让它把整个诊断面板判成"不可用"。
        apiFetch(apiUrl('diagnostics/run-counters')).catch(() => undefined),
        // 单次执行快照同理：老版本宿主没有这个端点，面板其余部分必须照常可用。
        apiFetch(apiUrl('diagnostics/node-spans?recent=64')).catch(() => undefined),
        apiFetch(diagnostics.logLevel).catch(() => undefined),
        apiFetch(diagnostics.fieldObservability(20)).catch(() => undefined)
      ]);
      if (!a.ok || !e.ok || !s.ok) throw new Error('Diagnostics API unavailable');
      setAssets(await readJsonResponse<AssetHealthSnapshot[]>(a));
      setEvents(await readJsonResponse<AssetEventEnvelope[]>(e));
      setSummary(await readJsonResponse<DiagnosticsSummary>(s));
      setError(undefined);
      setCounters(c && c.ok ? await readJsonResponse<RunCounterPersistenceStatus>(c) : undefined);
      setSpans(n && n.ok ? normalizeNodeSpans(await readJsonResponse<unknown>(n)) : undefined);
      setLogConfig(ll && ll.ok ? await readJsonResponse<LogLevelConfiguration>(ll) : undefined);
      if (fo && fo.ok) {
        try {
          const rawFieldObs = await readJsonResponse<unknown>(fo);
          const report = normalizeFieldObservabilityReport(rawFieldObs);
          if (!report) {
            setFieldObs(undefined);
            setFieldObservabilityError(text('现场观测数据格式无效', 'Invalid field observability payload'));
          } else {
            setFieldObs(report);
            setFieldObservabilityError(undefined);
          }
        } catch {
          setFieldObs(undefined);
          setFieldObservabilityError(text('现场观测数据格式无效', 'Invalid field observability payload'));
        }
      } else if (fo) {
        setFieldObs(undefined);
        setFieldObservabilityError(text(`现场观测接口异常（HTTP ${fo.status}）`, `Field observability unavailable (HTTP ${fo.status})`));
      } else {
        setFieldObs(undefined);
        setFieldObservabilityError(undefined);
      }
    } catch (ex) { setError(ex instanceof Error ? ex.message : 'Diagnostics API unavailable'); }
  }, [text]);

  useEffect(() => {
    if (!open) return;
    void refresh();
    const connection = new HubConnectionBuilder()
      .withUrl('/hubs/diagnostics')
      .withAutomaticReconnect([0, 1000, 3000, 10000])
      .configureLogging(LogLevel.Warning)
      .build();

    connection.on('assetHealth', (asset: AssetHealthSnapshot) => {
      setAssets(current => {
        const next = current.filter(x => !(x.kind === asset.kind && x.id === asset.id));
        return [...next, asset].sort((x, y) => `${x.kind}:${x.id}`.localeCompare(`${y.kind}:${y.id}`));
      });
    });
    connection.on('assetEvent', (evt: AssetEventEnvelope) => {
      setEvents(current => [evt, ...current].slice(0, 500));
      // 删除事件必须同步移除资产，否则断线/事件期间已移除的资产会一直残留在列表里
      if (evt.type === 'AssetRemoved') {
        setAssets(current => current.filter(x => !(x.kind === evt.kind && x.id === evt.assetId)));
      }
    });
    connection.on('diagnosticsSummary', (next: DiagnosticsSummary) => setSummary(next));
    connection.onreconnecting(() => setLive('reconnecting'));
    // 重连后重新拉取快照与事件：断线期间的状态变化/删除可能已被广播错过，仅恢复连接标记会长期显示过期数据
    connection.onreconnected(() => { setLive('connected'); void refresh(); });
    connection.onclose(() => setLive('offline'));

    setLive('connecting');
    void connection.start().then(() => setLive('connected')).catch(() => setLive('offline'));
    return () => { if (connection.state !== HubConnectionState.Disconnected) void connection.stop(); };
  }, [open, refresh]);

  const filteredAssets = useMemo(() => assets.filter(x => filter === 'All' || x.kind === filter), [assets, filter]);
  const filteredEvents = useMemo(() => events.filter(x => filter === 'All' || x.kind === filter), [events, filter]);

  const saveZip = async (response: Response, fallback: string) => {
    // blob 与文件名都只在响应成功时读取；Content-Disposition 由后端给出，前端不猜文件内容。
    const blob = await response.blob();
    const disposition = response.headers.get('Content-Disposition') ?? '';
    const matched = disposition.match(/filename\*?=(?:UTF-8'')?["']?([^"';]+)["']?/i);
    const filename = matched?.[1] ?? fallback;
    const url = URL.createObjectURL(blob);
    const anchor = document.createElement('a');
    anchor.href = url;
    anchor.download = filename;
    document.body.appendChild(anchor);
    anchor.click();
    anchor.remove();
    URL.revokeObjectURL(url);
  };

  const downloadBundle = async () => {
    setBundleBusy(true);
    setBundleError(undefined);
    try {
      // 诊断包要打包全部日志与快照，时长由数据量决定。
      const response = await apiFetch(diagnostics.bundle, { timeoutMs: NO_TIMEOUT });
      if (!response.ok) throw new Error(await responseErrorMessage(response, `诊断包导出失败（HTTP ${response.status}）`));
      await saveZip(response, `visionstudio-diagnostics-${new Date().toISOString().replace(/[:.]/g, '-')}.zip`);
    } catch (ex) {
      setBundleError(ex instanceof Error ? ex.message : '诊断包导出失败');
    } finally {
      setBundleBusy(false);
    }
  };

  const downloadFieldPackage = async () => {
    setFieldBusy(true);
    setBundleError(undefined);
    try {
      const response = await apiFetch(diagnostics.fieldPackage, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          windowMinutes: fieldWindow,
          includeImages: fieldImages,
          redact: fieldRedact,
          note: fieldNote.trim() || undefined
        }),
        timeoutMs: NO_TIMEOUT
      });
      if (!response.ok) throw new Error(await responseErrorMessage(response, `现场诊断包导出失败（HTTP ${response.status}）`));
      await saveZip(response, 'VisionStudio-Diagnostic.zip');
      setFieldOpen(false);
    } catch (ex) {
      setBundleError(ex instanceof Error ? ex.message : '现场诊断包导出失败');
    } finally {
      setFieldBusy(false);
    }
  };

  const downloadReproPackage = async () => {
    setReproBusy(true);
    setBundleError(undefined);
    try {
      const response = await apiFetch(diagnostics.reproPackage, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ includeLogs: true, redact: fieldRedact }),
        timeoutMs: NO_TIMEOUT
      });
      if (!response.ok) throw new Error(await responseErrorMessage(response, `问题复现包导出失败（HTTP ${response.status}）`));
      await saveZip(response, `VisionStudio-Repro-${new Date().toISOString().replace(/[:.]/g, '-')}.zip`);
    } catch (ex) {
      setBundleError(ex instanceof Error ? ex.message : '问题复现包导出失败');
    } finally {
      setReproBusy(false);
    }
  };

  const updateLogConfig = async (patch: { defaultLevel?: LogLevelName; format?: RollingLogFormat }) => {
    setLogConfigBusy(true);
    try {
      const response = await apiFetch(diagnostics.logLevel, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(patch)
      });
      if (!response.ok) throw new Error(await responseErrorMessage(response, `日志配置更新失败（HTTP ${response.status}）`));
      setLogConfig(await readJsonResponse<LogLevelConfiguration>(response, { errorLabel: '日志配置更新失败' }));
    } catch (ex) {
      setBundleError(ex instanceof Error ? ex.message : '日志配置更新失败');
    } finally {
      setLogConfigBusy(false);
    }
  };

  const runPreflight = useCallback(async () => {
    setPreflightBusy(true);
    setPreflightError(undefined);
    try {
      const response = await apiFetch(diagnostics.deploymentPreflight(true));
      if (!response.ok) throw new Error(await responseErrorMessage(response, `部署前置检查失败（HTTP ${response.status}）`));
      setPreflight(await readJsonResponse<DeploymentPreflightReport>(response, { errorLabel: '部署前置检查失败' }));
    } catch (ex) {
      setPreflightError(ex instanceof Error ? ex.message : '部署前置检查接口不可用');
    } finally {
      setPreflightBusy(false);
    }
  }, []);

  const runCenterAiExplain = useCallback(async () => {
    setCenterAiBusy(true);
    setCenterAiError(undefined);
    try {
      const response = await apiFetch(ai.diagnosticsCenterExplain, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ eventTake: 200, useAiNarrative: true })
      });
      const fallback = text(`AI 现场排障解读失败（HTTP ${response.status}）`, `AI field troubleshooting failed (HTTP ${response.status})`);
      if (!response.ok) throw new Error(await responseErrorMessage(response, fallback));
      setCenterAi(await readJsonResponse<DiagnosticsAiExplainResponse>(response, { errorLabel: text('AI 现场排障解读失败', 'AI field troubleshooting failed') }));
    } catch (ex) {
      setCenterAiError(ex instanceof Error ? ex.message : text('AI 现场排障解读失败', 'AI field troubleshooting failed'));
    } finally {
      setCenterAiBusy(false);
    }
  }, [text]);

  const runPreflightAiExplain = useCallback(async () => {
    setPreflightAiBusy(true);
    setPreflightAiError(undefined);
    try {
      const response = await apiFetch(ai.diagnosticsPreflightExplain, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ probeBrowserVersion: true, useAiNarrative: true })
      });
      const fallback = text(`AI 预检修复引导失败（HTTP ${response.status}）`, `AI preflight fix guide failed (HTTP ${response.status})`);
      if (!response.ok) throw new Error(await responseErrorMessage(response, fallback));
      setPreflightAi(await readJsonResponse<DiagnosticsAiExplainResponse>(response, { errorLabel: text('AI 预检修复引导失败', 'AI preflight fix guide failed') }));
    } catch (ex) {
      setPreflightAiError(ex instanceof Error ? ex.message : text('AI 预检修复引导失败', 'AI preflight fix guide failed'));
    } finally {
      setPreflightAiBusy(false);
    }
  }, [text]);

  useEffect(() => {
    if (open && activeTab === 'preflight' && !preflight && !preflightBusy) {
      void runPreflight();
    }
  }, [open, activeTab, preflight, preflightBusy, runPreflight]);

  const filteredPreflightChecks = useMemo(() => {
    if (!preflight) return [];
    return preflight.checks.filter(item => preflightFilter === 'All' || item.status === preflightFilter);
  }, [preflight, preflightFilter]);

  const downloadPreflightJson = () => {
    if (!preflight) return;
    const blob = new Blob([JSON.stringify(preflight, null, 2)], { type: 'application/json' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = `visionstudio-deployment-preflight-${new Date().toISOString().slice(0, 19).replace(/[:T]/g, '-')}.json`;
    link.click();
    URL.revokeObjectURL(url);
  };

  return <Modal open={open} onCancel={onClose} footer={null} width="min(1280px, calc(100vw - 32px))" title={text('诊断中心 · 资产健康 / 部署前置检查', 'Diagnostics · Asset health / Deployment preflight')} destroyOnHidden>
    <div style={{ marginBottom: 12 }}>
      <Segmented<PanelTab>
        value={activeTab}
        onChange={setActiveTab}
        options={[
          { label: text('资产健康与实时事件', 'Asset health & live events'), value: 'runtime' },
          { label: text('部署前置检查 (12 项)', 'Deployment preflight (12 checks)'), value: 'preflight' }
        ]}
      />
    </div>
    {activeTab === 'preflight' ? (
      <div>
        <Space wrap className="diagnostics-toolbar" style={{ marginBottom: 12 }}>
          <Segmented<PreflightStatusFilter>
            value={preflightFilter}
            onChange={setPreflightFilter}
            options={[
              { label: text('全部', 'All'), value: 'All' },
              { label: text('通过', 'Pass'), value: 'Pass' },
              { label: text('警告', 'Warn'), value: 'Warn' },
              { label: text('失败', 'Fail'), value: 'Fail' },
              { label: text('跳过', 'Skip'), value: 'Skip' }
            ]}
          />
          <Button type="primary" loading={preflightBusy} onClick={() => void runPreflight()}>
            {text('重新检测', 'Re-run checks')}
          </Button>
          <Button loading={preflightAiBusy} onClick={() => void runPreflightAiExplain()}>
            {text('AI 预检修复引导', 'AI Preflight Fix Guide')}
          </Button>
          {preflight && (
            <Button onClick={downloadPreflightJson}>
              {text('导出 JSON 报告', 'Export JSON')}
            </Button>
          )}
          {preflight && (
            <Tag color={preflightStatusColor[preflight.overallStatus]}>
              {preflight.ready ? text('可部署 / 就绪', 'Ready') : text('存在阻断项', 'Blocked')} · {preflight.osDescription}
            </Tag>
          )}
        </Space>
        {preflightError && <Alert type="error" showIcon title={text('部署前置检查失败', 'Deployment preflight failed')} description={preflightError} style={{ marginBottom: 12 }} />}
        {preflightAiError && <Alert type="error" showIcon title={text('AI 预检修复引导失败', 'AI preflight fix guide failed')} description={preflightAiError} style={{ marginBottom: 12 }} />}
        {preflightAi && <DiagnosticsAiCard title={text('AI 预检修复引导（只读）', 'AI Preflight Fix Guide (Read-Only)')} result={preflightAi} text={text} />}
        {preflight && (
          <>
            <div className="diagnostics-summary" style={{ marginBottom: 12 }}>
              <Statistic title={text('检查总项', 'Total')} value={preflight.summary.total} />
              <Statistic title={text('通过', 'Passed')} value={preflight.summary.passed} />
              <Statistic title={text('警告', 'Warned')} value={preflight.summary.warned} />
              <Statistic title={text('失败', 'Failed')} value={preflight.summary.failed} />
              <Statistic title={text('跳过', 'Skipped')} value={preflight.summary.skipped} />
            </div>
            <Table<DeploymentCheckItem>
              size="small"
              pagination={false}
              rowKey="id"
              loading={preflightBusy}
              dataSource={filteredPreflightChecks}
              columns={[
                { title: text('分类', 'Category'), dataIndex: 'category', width: 96 },
                {
                  title: text('检查项', 'Check'),
                  width: 190,
                  render: (_, item) => (
                    <>
                      <b>{item.name}</b>
                      {item.blocking && <Tag color="volcano" style={{ marginLeft: 6 }}>{text('阻断项', 'Blocking')}</Tag>}
                      <div className="muted-code">{item.id}</div>
                    </>
                  )
                },
                {
                  title: text('状态', 'Status'),
                  dataIndex: 'status',
                  width: 84,
                  render: (v: DeploymentCheckStatus) => <Tag color={preflightStatusColor[v]}>{v}</Tag>
                },
                {
                  title: text('结果与建议', 'Summary & Remediation'),
                  render: (_, item) => (
                    <div>
                      <div>{item.summary}</div>
                      {item.detail && <div className="muted-code" style={{ marginTop: 2 }}>{item.detail}</div>}
                      {item.remediation && (
                        <Typography.Text type="warning" style={{ display: 'block', marginTop: 4 }}>
                          {text('建议：', 'Fix: ')}{item.remediation}
                        </Typography.Text>
                      )}
                    </div>
                  )
                }
              ]}
            />
          </>
        )}
      </div>
    ) : (
    <>
    <Space wrap className="diagnostics-toolbar">
      <Segmented<Filter> value={filter} onChange={setFilter} options={[{ label: '全部', value: 'All' }, { label: '相机', value: 'Camera' }, { label: '设备', value: 'Device' }, { label: '机器人', value: 'Robot' }]} />
      <Tag color={live === 'connected' ? 'green' : live === 'reconnecting' || live === 'connecting' ? 'orange' : 'red'}>
        实时连接 {live === 'connected' ? '已连接' : live === 'reconnecting' ? '正在重连' : live === 'connecting' ? '连接中' : '已断开'}
      </Tag>
      <Button onClick={() => void refresh()}>{text('刷新状态', 'Refresh')}</Button>
      <Button loading={centerAiBusy} onClick={() => void runCenterAiExplain()}>{text('AI 现场排障解读', 'AI Field Troubleshooting')}</Button>
      {canDownloadBundle && <Button ghost onClick={() => setFieldOpen(true)}>{text('一键现场诊断包…', 'Field diagnostic package…')}</Button>}
      {canDownloadBundle && <Button ghost loading={reproBusy} onClick={() => void downloadReproPackage()}>{text('导出问题复现包', 'Export repro package')}</Button>}
      {canDownloadBundle && <Button type="primary" ghost loading={bundleBusy} onClick={() => void downloadBundle()}>{text('下载诊断包', 'Download bundle')}</Button>}
      {logConfig && (
        <Space size={6} align="center">
          <Typography.Text type="secondary">{text('日志等级', 'Log level')}:</Typography.Text>
          <Select<LogLevelName>
            size="small"
            value={logConfig.defaultLevel}
            disabled={!canDownloadBundle || logConfigBusy}
            style={{ width: 120 }}
            onChange={defaultLevel => void updateLogConfig({ defaultLevel })}
            options={['Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical'].map(v => ({ label: v, value: v as LogLevelName }))}
          />
          <Select<RollingLogFormat>
            size="small"
            value={logConfig.format}
            disabled={!canDownloadBundle || logConfigBusy}
            style={{ width: 88 }}
            onChange={format => void updateLogConfig({ format })}
            options={[{ label: 'Text', value: 'Text' }, { label: 'Json', value: 'Json' }]}
          />
        </Space>
      )}
      <Typography.Text type="secondary">{text('仅当状态、健康度或错误发生变化时才会发送事件，不会在每次轮询时重复发送。', 'Events are emitted only when state, health or errors change, not on every poll.')}</Typography.Text>
    </Space>
    {bundleError && <Alert type="error" showIcon title={text('诊断包导出失败', 'Diagnostic bundle export failed')} description={bundleError} style={{ marginBottom: 12 }} />}
    {centerAiError && <Alert type="error" showIcon title={text('AI 现场排障解读失败', 'AI field troubleshooting failed')} description={centerAiError} style={{ marginBottom: 12 }} />}
    {centerAi && <DiagnosticsAiCard title={text('AI 现场排障解读（只读）', 'AI Field Troubleshooting (Read-Only)')} result={centerAi} text={text} />}
    {error && <Alert type="warning" showIcon title={error} style={{ marginBottom: 12 }} />}
    {fieldObservabilityError && <Alert type="warning" showIcon title={fieldObservabilityError} style={{ marginBottom: 12 }} />}
    {summary?.staleProviders && summary.staleProviders.length > 0 && (
      <Alert
        type="warning"
        showIcon
        style={{ marginBottom: 12 }}
        title={`诊断采样故障：${summary.staleProviders.join('、')} 的数据可能过期（已保留上次快照，暂不作为删除处理）`}
      />
    )}
    {counters?.degraded && (
      <Alert
        type="error"
        showIcon
        style={{ marginBottom: 12 }}
        title={`跨轮计数未落盘：已连续失败 ${counters.consecutiveFailures} 次，磁盘副本落后于内存（共 ${counters.counterCount} 个计数器）。此时重启会让"本班次良率 / 连续 NG"倒退。`}
        description={counters.lastError ? `最近错误：${counters.lastError}` : undefined}
      />
    )}

    <div className="diagnostics-summary">
      <Statistic title={text('资产总数', 'Total Assets')} value={summary?.total ?? assets.length} />
      <Statistic title={text('正常', 'Healthy')} value={summary?.healthy ?? assets.filter(x => x.level === 'Healthy').length} />
      <Statistic title={text('降级', 'Degraded')} value={summary?.degraded ?? assets.filter(x => x.level === 'Degraded').length} />
      <Statistic title={text('故障', 'Faulted')} value={summary?.faulted ?? assets.filter(x => x.level === 'Faulted').length} />
      <Statistic title={text('离线', 'Offline')} value={summary?.offline ?? assets.filter(x => x.level === 'Offline').length} />
      {fieldObs?.resources && fieldObs?.quality && fieldObs?.signals && (
        <>
          <Statistic title={text('CPU 使用率', 'CPU %')} value={`${(fieldObs.resources.cpuUsagePercent ?? 0).toFixed(1)}%`} />
          <Statistic title={text('内存 (MB)', 'Memory (MB)')} value={Math.round((fieldObs.resources.memoryBytes ?? 0) / (1024 * 1024))} />
          <Statistic title={text('误检 / 漏检', 'FP / FN')} value={`${fieldObs.quality.falsePositivesSinceStart ?? 0} / ${fieldObs.quality.falseNegativesSinceStart ?? 0}`} />
          <Statistic title={text('设备超时', 'Device Timeouts')} value={sumSignalValues(fieldObs.signals.deviceTimeouts)} />
          <Statistic title={text('追溯失败', 'Trace Failures')} value={sumSignalValues(fieldObs.signals.traceWriteFailures)} />
          <Statistic title={text('AI 操作', 'AI Ops')} value={sumSignalValues(fieldObs.signals.aiOperations)} />
        </>
      )}
    </div>

    <div className="diagnostics-grid">
      <section>
        <Typography.Title level={5}>{text('资产健康状况', 'Asset Health')}</Typography.Title>
        <Table<AssetHealthSnapshot> size="small" pagination={false} rowKey={x => `${x.kind}:${x.id}`} dataSource={filteredAssets}
          columns={[
            { title: '类别', dataIndex: 'kind', width: 76, render: (v: string) => localizeStatus(v) },
            { title: '资产', width: 170, render: (_, x) => <><b>{x.name}</b><div className="muted-code">{x.id}</div></> },
            { title: '健康度', dataIndex: 'level', width: 90, render: (v: AssetHealthLevel) => <Tag color={levelColor[v]}>{localizeStatus(v)}</Tag> },
            { title: '状态', dataIndex: 'state', width: 170, render: (v: string) => localizeStatus(v) },
            { title: '活动', dataIndex: 'activity', width: 170, render: (v: string) => localizeStatus(v) },
            { title: '驱动', dataIndex: 'driver', width: 120, ellipsis: true },
            { title: '错误', dataIndex: 'error', ellipsis: true, render: (v?: string) => v ? <span className="diagnostic-error">{v}</span> : '—' }
          ]} />
      </section>
      <section>
        <Typography.Title level={5}>{text('实时事件流', 'Live Event Stream')}</Typography.Title>
        <Table<AssetEventEnvelope> size="small" pagination={{ pageSize: 12, size: 'small' }} rowKey="eventId" dataSource={filteredEvents}
          columns={[
            { title: '时间', width: 94, render: (_, x) => new Date(x.timestamp).toLocaleTimeString('zh-CN') },
            { title: '级别', dataIndex: 'severity', width: 86, render: (v: string) => <Tag color={severityColor[v] ?? 'default'}>{localizeStatus(v)}</Tag> },
            { title: '资产', width: 140, render: (_, x) => <>{x.assetName}<div className="muted-code">{localizeStatus(x.kind)}/{x.assetId}</div></> },
            { title: '事件', dataIndex: 'type', width: 110, render: (v: string) => localizeStatus(v) },
            { title: '消息', dataIndex: 'message', ellipsis: true }
          ]} />
      </section>
    </div>

    {/* 单次执行事实（2026-11-12）：分位数（node-durations）回答"平时多慢"，
        这里回答"刚才那一次为什么慢"。数据来自引擎侧进程内环形缓冲，重启清零。 */}
    {spans && (
      <section className="diagnostics-spans">
        <Typography.Title level={5}>
          最近节点执行
          <Typography.Text type="secondary" className="diagnostics-spans-note">
            显示 {spans.recent.length} 条 / 本次进程共捕获 {spans.captured} 条
            {spans.overwritten > 0 ? `；已回卷 ${spans.overwritten} 条，以下不是全量` : ''}
          </Typography.Text>
        </Typography.Title>
        <Table<NodeSpanRecord> size="small" pagination={false} rowKey={x => String(x.sequence)} dataSource={spans.recent}
          scroll={{ y: 220 }}
          columns={[
            { title: '时间', width: 96, render: (_, x) => new Date(x.at).toLocaleTimeString('zh-CN', { hour12: false }) },
            { title: '节点', width: 210, render: (_, x) => <><b>{x.nodeType}</b><div className="muted-code">{x.nodeId}</div></> },
            { title: '运行 / 作用域', width: 160, ellipsis: true, render: (_, x) => <span className="muted-code">{x.runId ?? '—'}{x.scope ? ` / ${x.scope}` : ''}</span> },
            {
              title: '耗时', width: 96, align: 'right',
              render: (_, x) => <span className={x.timedOut ? 'diagnostic-error' : undefined}>{x.durationMs.toFixed(1)} ms</span>
            },
            {
              title: '状态', width: 96,
              render: (_, x) => x.timedOut
                ? <Tag color="orange">超时</Tag>
                : x.status === 'Error' ? <Tag color="red">失败</Tag> : <Tag color="green">成功</Tag>
            },
            { title: '错误', dataIndex: 'error', ellipsis: true, render: (v?: string | null) => v ? <span className="diagnostic-error">{v}</span> : '—' }
          ]} />
      </section>
    )}

    {/* 一键现场诊断包：导出前先让工程师明确图片与脱敏取舍，避免把客户产品外观或条码直接带出。 */}
    <Modal
      open={fieldOpen}
      onCancel={() => setFieldOpen(false)}
      title={text('一键现场诊断包', 'One-click field diagnostic package')}
      width={560}
      destroyOnHidden
      footer={[
        <Button key="cancel" onClick={() => setFieldOpen(false)}>{text('取消', 'Cancel')}</Button>,
        <Button key="export" type="primary" loading={fieldBusy} onClick={() => void downloadFieldPackage()}>{text('导出 VisionStudio-Diagnostic.zip', 'Export VisionStudio-Diagnostic.zip')}</Button>
      ]}
    >
      <Space direction="vertical" size={12} style={{ width: '100%' }}>
        <Typography.Text type="secondary">
          {text('打包工作流、配方清单、追溯、测量、报警、性能、日志与自动故障分析；Report.html 给出离线复现步骤。', 'Bundle workflows, recipe manifests, traceability, measurement, alarms, performance, logs and automatic fault analysis; Report.html lists offline reproduction steps.')}
          {' '}
          {text('单个数据源读取失败只会在报告里标注，不会阻断整包导出。', 'A single data source failure is noted in the report and never blocks the export.')}
        </Typography.Text>
        <div>
          <Typography.Text>{text('回溯窗口（分钟，0 表示全部）', 'Lookback window (minutes; 0 = all)')}</Typography.Text>
          <InputNumber min={0} max={43200} value={fieldWindow} onChange={value => setFieldWindow(value ?? 60)} style={{ width: 160, marginLeft: 12 }} />
        </div>
        <Checkbox checked={fieldImages} onChange={event => setFieldImages(event.target.checked)}>
          {text('包含 NG 留证图（最多 12 张，可能含客户产品外观）', 'Include NG evidence images (up to 12; may contain customer product appearance)')}
        </Checkbox>
        <Checkbox checked={fieldRedact} onChange={event => setFieldRedact(event.target.checked)}>
          {text('脱敏设备标识、人员与路径（强烈建议开启）', 'Redact device identifiers, personnel and paths (strongly recommended)')}
        </Checkbox>
        {!fieldRedact && (
          <Alert type="warning" showIcon title={text('已关闭脱敏：包内含机器名、路径与设备标识，请仅通过内部渠道转发给开发人员。', 'Redaction is off: the package contains machine names, paths and device identifiers; share only through internal channels.')} />
        )}
        <Input.TextArea rows={3} value={fieldNote} maxLength={500} showCount
          onChange={event => setFieldNote(event.target.value)} placeholder={text('现场现象（可选），例如：换型后连续 NG，PLC 未收到结果', 'Field symptom (optional), e.g. consecutive NG after changeover, PLC received no result')} />
      </Space>
    </Modal>
    </>
    )}
  </Modal>;
}
