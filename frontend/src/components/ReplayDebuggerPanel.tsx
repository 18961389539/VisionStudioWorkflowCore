import { useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Card, Checkbox, Col, Input, Modal, Row, Space, Statistic, Table, Tag, Typography, message } from 'antd';
import type { NodeRunReport, OfflineReplayContext, OfflineReplayResult, WorkflowPayload } from '../domain/types';
import { apiJson, apiJsonResult, NO_TIMEOUT } from '../services/apiClient';
import { ai, runs, traces } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type Props = { open: boolean; runId?: string; initialNodeId?: string; onClose: () => void };
type DebugMode = 'Full' | 'RunNode' | 'RunFromNode' | 'Breakpoints';

type ShadowDisagreementCluster = {
  clusterKey: string;
  direction: string;
  tendency: string;
  differenceHint: string;
  count: number;
  pendingReviewCount: number;
  confirmedCount: number;
  averagePrimaryDurationMs: number;
  averageShadowDurationMs: number;
  sampleDisagreementIds: string[];
  reviewAdvice: string;
};

type ShadowDisagreementExplainResponse = {
  analysisId: string;
  stationId: string;
  shadowSessionId?: string | null;
  sessionActive: boolean;
  totalCompared: number;
  totalDisagreements: number;
  overkillRiskCount: number;
  missRiskCount: number;
  errorDisagreementCount: number;
  otherDisagreementCount: number;
  dominantTendency: string;
  clusters: ShadowDisagreementCluster[];
  reviewRecommendations: string[];
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

const tendencyColor = (tendency: string) => {
  if (tendency === 'OverkillRisk') return 'orange';
  if (tendency === 'MissRisk') return 'red';
  if (tendency === 'ExecutionError') return 'volcano';
  if (tendency === 'Balanced') return 'gold';
  return 'default';
};

function cloneWorkflow(workflow: WorkflowPayload): WorkflowPayload {
  return JSON.parse(JSON.stringify(workflow)) as WorkflowPayload;
}

export default function ReplayDebuggerPanel({ open, runId, initialNodeId, onClose }: Props) {
  const { t } = useI18n();
  const [context, setContext] = useState<OfflineReplayContext>();
  const [workflow, setWorkflow] = useState<WorkflowPayload>();
  const [result, setResult] = useState<OfflineReplayResult>();
  const [selectedNodeId, setSelectedNodeId] = useState<string>();
  const [breakpoints, setBreakpoints] = useState<string[]>([]);
  const [parameterText, setParameterText] = useState('{}');
  const [running, setRunning] = useState(false);
  const [shadowLoading, setShadowLoading] = useState(false);
  const [shadowError, setShadowError] = useState<string>();
  const [shadowReport, setShadowReport] = useState<ShadowDisagreementExplainResponse>();
  const [messageApi, holder] = message.useMessage();
  // 运行切换/关闭面板时中止在途请求；迟到的上下文或回放结果不能落到新的 runId 上。
  const loadRequest = useRef(0);
  const loadAbort = useRef<AbortController | null>(null);
  const executeAbort = useRef<AbortController | null>(null);
  const shadowAbort = useRef<AbortController | null>(null);
  const runIdRef = useRef(runId);
  runIdRef.current = runId;

  const selectedNode = workflow?.nodes.find((x) => x.id === selectedNodeId);
  const selectedReport: NodeRunReport | undefined = result?.nodeReports.find((x) => x.nodeId === selectedNodeId);

  const load = async () => {
    if (!runId) return;
    const request = ++loadRequest.current;
    loadAbort.current?.abort();
    const controller = new AbortController();
    loadAbort.current = controller;
    try {
      const next = await apiJson<OfflineReplayContext>(traces.replayContext(runId), {
        signal: controller.signal,
        errorLabel: '加载回放上下文失败'
      });
      if (request !== loadRequest.current || controller.signal.aborted) return;
      setContext(next);
      setWorkflow(cloneWorkflow(next.workflow));
      const preferred = initialNodeId && next.workflow.nodes.some((x) => x.id === initialNodeId) ? initialNodeId : undefined;
      setSelectedNodeId(preferred ?? next.orderedNodeIds[0] ?? next.workflow.nodes[0]?.id);
      setResult(undefined);
      setBreakpoints([]);
    } catch (error) {
      if (controller.signal.aborted || request !== loadRequest.current) return;
      messageApi.error(error instanceof Error ? `加载回放上下文失败：${error.message}` : '加载回放上下文失败：网络请求未完成');
    }
  };

  const loadRef = useRef(load);
  loadRef.current = load;
  useEffect(() => {
    const loadController = loadAbort;
    const executeController = executeAbort;
    const shadowController = shadowAbort;
    if (!open || !runId) return;
    setContext(undefined);
    setResult(undefined);
    setSelectedNodeId(undefined);
    setRunning(false);
    setShadowReport(undefined);
    setShadowError(undefined);
    setShadowLoading(false);
    void loadRef.current();
    return () => {
      loadController.current?.abort();
      executeController.current?.abort();
      shadowController.current?.abort();
    };
  }, [open, runId, initialNodeId]);
  useEffect(() => () => {
    loadAbort.current?.abort();
    executeAbort.current?.abort();
    shadowAbort.current?.abort();
  }, []);
  useEffect(() => {
    const node = workflow?.nodes.find((x) => x.id === selectedNodeId);
    setParameterText(JSON.stringify(node?.parameters ?? {}, null, 2));
  }, [selectedNodeId, workflow]);

  const applyParameters = () => {
    if (!workflow || !selectedNodeId) return;
    try {
      const parsed = JSON.parse(parameterText) as Record<string, unknown>;
      setWorkflow({ ...workflow, nodes: workflow.nodes.map((node) => node.id === selectedNodeId ? { ...node, parameters: parsed } : node) });
      messageApi.success('参数已应用到回放工作区');
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : '参数 JSON 格式无效');
    }
  };

  const execute = async (mode: DebugMode) => {
    if (!runId || !workflow || !context?.replayable) return;
    if ((mode === 'RunNode' || mode === 'RunFromNode') && !selectedNodeId) return messageApi.warning('请先选择节点');
    if (mode === 'Breakpoints' && breakpoints.length === 0) return messageApi.warning('请至少选择一个断点');
    const targetRunId = runId;
    executeAbort.current?.abort();
    const controller = new AbortController();
    executeAbort.current = controller;
    setRunning(true);
    try {
      const result = await apiJsonResult<OfflineReplayResult>(traces.replay(targetRunId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        signal: controller.signal,
        // 回放要跑完整条流程（可能到断点），时长由配方决定；取消仍走上面的 signal。
        timeoutMs: NO_TIMEOUT,
        body: JSON.stringify({
          workflow,
          options: {
            mode,
            targetNodeId: mode === 'RunNode' || mode === 'RunFromNode' ? selectedNodeId : null,
            breakpoints: mode === 'Breakpoints' ? breakpoints : []
          }
        }),
        errorLabel: '回放失败'
      });
      if (controller.signal.aborted || runIdRef.current !== targetRunId) return;
      if (!result.ok) {
        // 离线回放失败以 400 + OfflineReplayResult 返回：保留对比明细，同时展示错误。
        const failed = result.raw && typeof result.raw === 'object' ? result.raw as OfflineReplayResult : undefined;
        if (failed) setResult(failed);
        const detail = (result.raw as { error?: unknown } | null)?.error;
        messageApi.error(typeof detail === 'string' && detail ? detail : result.message);
        return;
      }
      const data = result.data;
      setResult(data);
      messageApi.success(`${mode === 'Full' ? '完整回放' : mode === 'RunNode' ? '运行节点' : mode === 'RunFromNode' ? '从此处运行' : '运行到断点'}已完成 · ${Number(data.totalDurationMs).toFixed(2)} 毫秒`);
    } catch (error) {
      if (controller.signal.aborted || runIdRef.current !== targetRunId) return;
      messageApi.error(error instanceof Error ? error.message : '回放失败');
    } finally {
      if (!controller.signal.aborted && runIdRef.current === targetRunId) setRunning(false);
    }
  };

  const explainShadowDisagreements = async () => {
    const targetRunId = runId;
    shadowAbort.current?.abort();
    const controller = new AbortController();
    shadowAbort.current = controller;
    setShadowLoading(true);
    setShadowError(undefined);
    try {
      const stationId = (context?.trace as { stationId?: string | null } | undefined)?.stationId ?? null;
      const data = await apiJson<ShadowDisagreementExplainResponse>(ai.shadowExplainDisagreements, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        signal: controller.signal,
        body: JSON.stringify({ stationId, take: 200, useAiNarrative: true }),
        errorLabel: 'AI 影子分歧归因失败'
      });
      if (controller.signal.aborted || runIdRef.current !== targetRunId) return;
      setShadowReport(data);
    } catch (error) {
      if (controller.signal.aborted || runIdRef.current !== targetRunId) return;
      const msg = error instanceof Error ? error.message : 'AI 影子分歧归因失败';
      setShadowError(msg);
      messageApi.error(msg);
    } finally {
      if (!controller.signal.aborted && runIdRef.current === targetRunId) setShadowLoading(false);
    }
  };

  const comparisonById = useMemo(() => new Map((result?.comparison ?? []).map((x) => [x.nodeId, x])), [result]);

  return (
    <Modal open={open} width="min(1480px, calc(100vw - 32px))" mask={false} title={`离线回放 / 工作流调试器${runId ? ` · ${runId.slice(0, 12)}` : ''}`} footer={null} onCancel={onClose} destroyOnHidden>
      {holder}
      {!context ? <Alert type="info" showIcon title="正在加载回放上下文…" /> : <>
        <Alert
          type={context.replayable ? 'success' : 'warning'} showIcon
          title={context.replayable
            ? t(context.hasReplayFrameSet ? 'replay.readyWithFrameSet' : context.hasReplayInput ? 'replay.readyWithInput' : 'replay.readyOptionalInput')
            : '此追溯记录无法离线回放'}
          description={context.blockReason ?? context.executionModel}
          style={{ marginBottom: 12 }}
        />
        <Space wrap style={{ marginBottom: 12 }}>
          <Button type="primary" loading={running} disabled={!context.replayable} onClick={() => void execute('Full')}>完整回放</Button>
          <Button loading={running} disabled={!context.replayable || !selectedNodeId} onClick={() => void execute('RunNode')}>单步运行所选节点</Button>
          <Button loading={running} disabled={!context.replayable || !selectedNodeId} onClick={() => void execute('RunFromNode')}>从此处运行</Button>
          <Button loading={running} disabled={!context.replayable || breakpoints.length === 0} onClick={() => void execute('Breakpoints')}>运行到断点</Button>
          <Button onClick={() => context && setWorkflow(cloneWorkflow(context.workflow))}>重置参数</Button>
          {context.hasReplayInput && <Button onClick={() => window.open(traces.replayInput(context.sourceRunId), '_blank')}>回放输入</Button>}
          {result?.previewAvailable && <Button onClick={() => window.open(runs.preview(result.runId, `t=${Date.now()}`), '_blank')}>回放预览</Button>}
          <Button loading={shadowLoading} onClick={() => void explainShadowDisagreements()}>AI 影子分歧归因</Button>
        </Space>

        {shadowError && (
          <Alert
            type="error"
            showIcon
            title="AI 影子分歧归因失败"
            description={shadowError}
            style={{ marginBottom: 12 }}
          />
        )}

        {shadowReport && (
          <Card
            size="small"
            title="AI 影子分歧归因（只读）"
            extra={(
              <Space size={6} wrap>
                <Tag>{`工位 ${shadowReport.stationId}`}</Tag>
                {shadowReport.shadowSessionId && (
                  <Tag color={shadowReport.sessionActive ? 'green' : 'default'}>
                    {`${shadowReport.shadowSessionId} · ${shadowReport.sessionActive ? '运行中' : '已停止'}`}
                  </Tag>
                )}
                <Tag color={tendencyColor(shadowReport.dominantTendency)}>{`主导倾向: ${shadowReport.dominantTendency}`}</Tag>
                <Tag color={shadowReport.aiUsed ? 'blue' : 'default'}>
                  {shadowReport.aiUsed ? shadowReport.modelVersion : '离线规则'}
                </Tag>
              </Space>
            )}
            style={{ marginBottom: 12 }}
          >
            <Row gutter={12} style={{ marginBottom: 12 }}>
              <Col span={4}><Statistic title="累计对比样本" value={shadowReport.totalCompared} /></Col>
              <Col span={4}><Statistic title="分歧样本数" value={shadowReport.totalDisagreements} /></Col>
              <Col span={4}><Statistic title="OverkillRisk" value={shadowReport.overkillRiskCount} /></Col>
              <Col span={4}><Statistic title="MissRisk" value={shadowReport.missRiskCount} /></Col>
              <Col span={4}><Statistic title="ExecutionError" value={shadowReport.errorDisagreementCount} /></Col>
              <Col span={4}><Statistic title="其他分歧" value={shadowReport.otherDisagreementCount} /></Col>
            </Row>

            {shadowReport.clusters.length > 0 && (
              <Table
                size="small"
                pagination={false}
                rowKey="clusterKey"
                dataSource={shadowReport.clusters}
                style={{ marginBottom: 12 }}
                columns={[
                  { title: '分歧方向', dataIndex: 'direction', width: 170 },
                  {
                    title: '风险倾向',
                    dataIndex: 'tendency',
                    width: 130,
                    render: (v: string) => <Tag color={tendencyColor(v)}>{v}</Tag>
                  },
                  { title: '差异特征', dataIndex: 'differenceHint', width: 170 },
                  {
                    title: '样本数',
                    dataIndex: 'count',
                    width: 120,
                    render: (v: number, row: ShadowDisagreementCluster) => `${v}（待复核 ${row.pendingReviewCount}）`
                  },
                  {
                    title: '平均耗时',
                    width: 150,
                    render: (_: unknown, row: ShadowDisagreementCluster) => `主 ${row.averagePrimaryDurationMs}ms / 影 ${row.averageShadowDurationMs}ms`
                  },
                  { title: '复核建议', dataIndex: 'reviewAdvice' }
                ]}
              />
            )}

            {shadowReport.reviewRecommendations.length > 0 && (
              <div style={{ marginBottom: 10 }}>
                <Typography.Text strong>复核建议</Typography.Text>
                <ul style={{ margin: '4px 0 0', paddingLeft: 20 }}>
                  {shadowReport.reviewRecommendations.map((item, idx) => (
                    <li key={idx}>{item}</li>
                  ))}
                </ul>
              </div>
            )}

            <div>
              <Typography.Text strong>分析总结</Typography.Text>
              <Typography.Paragraph style={{ whiteSpace: 'pre-wrap', margin: '4px 0 0' }}>
                {shadowReport.narrative}
              </Typography.Paragraph>
            </div>
          </Card>
        )}

        <Row gutter={12}>
          <Col span={9}>
            <div className="panel-title">执行顺序 / 断点</div>
            <Table
              size="small" pagination={false} rowKey="id" scroll={{ y: 410 }}
              dataSource={(context.orderedNodeIds.length ? context.orderedNodeIds : workflow?.nodes.map((x) => x.id) ?? []).map((id, index) => {
                const node = workflow?.nodes.find((x) => x.id === id);
                const compare = comparisonById.get(id);
                return { id, index: index + 1, type: node?.type ?? '', compare };
              })}
              onRow={(row) => ({ onClick: () => setSelectedNodeId(row.id) })}
              rowClassName={(row) => row.id === selectedNodeId ? 'trace-selected-row' : ''}
              columns={[
                { title: '#', dataIndex: 'index', width: 42 },
                { title: '节点', dataIndex: 'id', width: 150 },
                { title: '类型', dataIndex: 'type' },
                { title: '差异', width: 82, render: (_: unknown, row) => row.compare ? <Tag color={row.compare.status === 'Same' ? 'green' : 'orange'}>{row.compare.status === 'Same' ? '无变化' : '已变化'}</Tag> : '-' },
                { title: 'BP', width: 48, render: (_: unknown, row) => <Checkbox checked={breakpoints.includes(row.id)} onChange={(e) => setBreakpoints((current) => e.target.checked ? [...current, row.id] : current.filter((x) => x !== row.id))} /> }
              ]}
            />
          </Col>
          <Col span={7}>
            <div className="panel-title">参数调整</div>
            <Typography.Text strong>{selectedNode?.name ?? selectedNode?.id ?? '请选择节点'}</Typography.Text>
            <Input.TextArea rows={17} value={parameterText} onChange={(e) => setParameterText(e.target.value)} style={{ marginTop: 8, fontFamily: 'monospace' }} />
            <Button block style={{ marginTop: 8 }} onClick={applyParameters}>应用参数 / 感兴趣区域</Button>
          </Col>
          <Col span={8}>
            <div className="panel-title">节点输入 / 输出检查</div>
            {!selectedReport ? <Alert type="info" title="执行回放或单步运行以查看运行时数据。" /> : <>
              <Alert type={selectedReport.success ? 'success' : 'error'} showIcon title={`${selectedReport.nodeType} · ${selectedReport.durationMs.toFixed(2)} 毫秒`} description={selectedReport.error ?? undefined} />
              <Typography.Title level={5}>输入</Typography.Title>
              <pre className="debug-json">{JSON.stringify(selectedReport.inputs ?? {}, null, 2)}</pre>
              <Typography.Title level={5}>输出</Typography.Title>
              <pre className="debug-json">{JSON.stringify(selectedReport.outputs ?? {}, null, 2)}</pre>
              <Typography.Title level={5}>摘要</Typography.Title>
              <pre className="debug-json">{JSON.stringify(selectedReport.summary ?? {}, null, 2)}</pre>
            </>}
          </Col>
        </Row>

        {result && <>
          <div className="panel-title" style={{ marginTop: 14 }}>基线与回放对比</div>
          <Alert
            type={!result.success || result.dispositionChanged ? 'warning' : 'success'} showIcon
            title={`回放${result.success ? '已完成' : '失败'} · ${result.totalDurationMs.toFixed(2)} 毫秒 · 基线判定 ${result.baselineDisposition ?? '-'}${result.dispositionChanged ? ' · 判定已变化' : ''}`}
            description={result.error ?? result.haltReason ?? result.executionModel}
            style={{ marginBottom: 8 }}
          />
          <Table
            size="small" pagination={false} rowKey="nodeId" dataSource={result.comparison}
            columns={[
              { title: '节点 ID', dataIndex: 'nodeId', width: 180 },
              { title: '类型', dataIndex: 'nodeType', width: 170 },
              { title: '基线耗时', dataIndex: 'baselineDurationMs', width: 90, render: (v?: number | null) => v == null ? '-' : `${v.toFixed(2)} 毫秒` },
              { title: '回放耗时', dataIndex: 'replayDurationMs', width: 90, render: (v?: number | null) => v == null ? '-' : `${v.toFixed(2)} 毫秒` },
              { title: '耗时变化（毫秒）', dataIndex: 'durationDeltaMs', width: 120, render: (v?: number | null) => v == null ? '-' : `${v >= 0 ? '+' : ''}${v.toFixed(2)}` },
              { title: '摘要', dataIndex: 'summaryChanged', width: 90, render: (v: boolean) => <Tag color={v ? 'orange' : 'green'}>{v ? '已变化' : '无变化'}</Tag> },
              { title: '状态', dataIndex: 'status', render: (v: string) => <Tag color={v === 'Same' ? 'green' : 'gold'}>{v === 'Same' ? '无变化' : '已变化'}</Tag> }
            ]}
          />
        </>}
      </>}
    </Modal>
  );
}
