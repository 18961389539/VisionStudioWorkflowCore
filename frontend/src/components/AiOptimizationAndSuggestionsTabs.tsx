import { useMemo, useState } from 'react';
import { Alert, Button, Card, Descriptions, Input, InputNumber, Row, Col, Select, Space, Spin, Table, Tag, Typography } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import type {
  AiSuggestionSummary, OptimizationPlan, OptimizationRanking, OptimizationSession, ParameterRange
} from '../domain/aiAssistant';
import type { WorkflowPayload } from '../domain/types';

type WorkflowNodePayload = WorkflowPayload['nodes'][number];
import AiManualOptimizationSection from './AiManualOptimizationSection';
import AiOptimizationReportCard from './AiOptimizationReportCard';
import { autoSessionColor, statusColor } from './aiAssistantSupport';

export function AiOptimizationTab({
  text, optimizationNodes, optimizeNodeId, setOptimizeNodeId, optimizeNode,
  datasets, datasetsError, datasetId, setDatasetId,
  autoRequirement, setAutoRequirement, autoMaxCandidates, setAutoMaxCandidates,
  autoRunning, autoSession, autoError, autoSessions,
  adoptJobId, setAdoptJobId, startAutoOptimization, loadOptimizationSession,
  adoptAutoSession, rejectAutoSession, createPlanForOptimization, autoSessionLabel,
  objective, setObjective, ranges, plan, trialsText, setTrialsText,
  ranking, rankingError, optimizing, createPlan, rankPlan
}: {
  text: (zh: string, en: string) => string;
  optimizationNodes: WorkflowNodePayload[];
  optimizeNodeId?: string;
  setOptimizeNodeId: (id?: string) => void;
  optimizeNode?: WorkflowNodePayload;
  datasets: Array<{ id: string; name: string; itemCount?: number }>;
  datasetsError?: string;
  datasetId?: string;
  setDatasetId: (id?: string) => void;
  autoRequirement: string;
  setAutoRequirement: (value: string) => void;
  autoMaxCandidates: number;
  setAutoMaxCandidates: (value: number) => void;
  autoRunning: boolean;
  autoSession?: OptimizationSession;
  autoError?: string;
  autoSessions: OptimizationSession[];
  adoptJobId: string;
  setAdoptJobId: (value: string) => void;
  startAutoOptimization: () => void;
  loadOptimizationSession: (id: string) => void;
  adoptAutoSession: () => void;
  rejectAutoSession: () => void;
  createPlanForOptimization?: (sessionId: string) => void;
  autoSessionLabel: (status: string) => string;
  objective: string;
  setObjective: (value: string) => void;
  ranges: ParameterRange[];
  plan?: OptimizationPlan;
  trialsText: string;
  setTrialsText: (value: string) => void;
  ranking?: OptimizationRanking;
  rankingError?: string;
  optimizing: boolean;
  createPlan: () => void;
  rankPlan: () => void;
}) {
  const autoReport = autoSession?.report ?? null;

  return <>
    <Row gutter={10}>
      <Col span={10}>
        <Card size="small" title={text('自动调参（自然语言 + 已标注数据集）', 'Auto-tuning (natural language + labelled dataset)')}>
          <Select style={{ width: '100%' }} value={optimizeNodeId} onChange={setOptimizeNodeId}
            placeholder={text('选择视觉节点', 'Select vision node')}
            options={optimizationNodes.map((node) => ({ value: node.id, label: `${node.name ?? node.id} · ${node.type}` }))} />
          <Select style={{ width: '100%', marginTop: 8 }} value={datasetId} onChange={setDatasetId}
            placeholder={text('选择已标注数据集', 'Select labelled dataset')}
            notFoundContent={text('暂无已标注数据集', 'No labelled dataset')}
            options={datasets.map((dataset) => ({
              value: dataset.id,
              label: `${dataset.name} (${dataset.itemCount ?? 0} ${text('样本', 'samples')})`,
            }))} />
          {datasetsError && <Alert type="warning" showIcon style={{ marginTop: 8 }} title={datasetsError} />}
          <Input.TextArea rows={4} style={{ marginTop: 8 }} value={autoRequirement}
            onChange={(event) => setAutoRequirement(event.target.value)}
            placeholder={text('例如：帮我优化圆拟合节点，优先降低漏检率，单次执行时间不能超过15ms，重复测量标准差小于0.05像素。',
              'Example: optimize the circle fit node, minimize false negatives, cycle time <= 15ms, repeatability std < 0.05px')} />
          <Space style={{ marginTop: 8 }} wrap>
            <span>{text('最多候选', 'Max candidates')}</span>
            <InputNumber min={2} max={64} value={autoMaxCandidates}
              onChange={(value) => setAutoMaxCandidates(value ?? 16)} />
            <Button type="primary" loading={autoRunning}
              disabled={!optimizeNode || !datasetId || !autoRequirement.trim()}
              onClick={startAutoOptimization}>
              {text('开始自动调参', 'Start auto-tuning')}
            </Button>
          </Space>
          {autoSessions.length > 0 && <Select style={{ width: '100%', marginTop: 8 }}
            value={autoSession?.sessionId} onChange={loadOptimizationSession}
            placeholder={text('历史调参会话', 'Recent optimization sessions')}
            options={autoSessions.map((item) => ({
              value: item.sessionId,
              label: `${item.sessionId.slice(0, 18)} · ${autoSessionLabel(item.status)}`,
            }))} />}
          {autoError && <Alert type="error" showIcon style={{ marginTop: 8 }} title={autoError} />}
          {autoSession && <Space wrap style={{ marginTop: 8 }}>
            <span>{text('会话状态', 'Session')}</span>
            <Tag color={autoSessionColor(autoSession.status)}>{autoSessionLabel(autoSession.status)}</Tag>
            <span className="ai-mono">{autoSession.sessionId}</span>
          </Space>}
          {(autoRunning || autoSession?.status === 'Pending' || autoSession?.status === 'Running') && <div className="ai-loading" style={{ marginTop: 8 }} role="status">
            <Spin size="small" />
            <span>{text('正在隔离执行候选参数验证与独立复核…', 'Running isolated candidate trials and holdout validation…')}</span>
          </div>}
          {autoSession?.status === 'Failed' && <Alert type="error" showIcon style={{ marginTop: 8 }}
            title={text('调参会话失败', 'Optimization session failed')} description={autoSession.error} />}
          <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
            {text('流程：解析自然语言目标/约束 → 生成候选 → 隔离离线回放批量验证 → 证据/约束评估 → Pareto 前沿 → 独立验证集复核。不会发布配方或触发设备动作。',
              'Flow: parse goal/constraints → generate candidates → isolated offline replay validation → evidence/constraint evaluation → Pareto front → holdout validation. No recipe publication or device action.')}
          </Typography.Paragraph>
        </Card>
      </Col>
      <Col span={14}>
        <AiOptimizationReportCard report={autoReport} session={autoSession}
          adoptJobId={adoptJobId} onAdoptJobIdChange={setAdoptJobId} busy={autoRunning}
          onAdopt={adoptAutoSession} onReject={rejectAutoSession} />
        {autoSession && autoReport?.recommended && createPlanForOptimization && <Space style={{ marginTop: 8 }}>
          <Button onClick={() => createPlanForOptimization(autoSession.sessionId)}>
            {text('生成修改计划（安全审查）', 'Create safety plan')}
          </Button>
        </Space>}
      </Col>
    </Row>
    <AiManualOptimizationSection
      optimizeNodeId={optimizeNodeId} setOptimizeNodeId={setOptimizeNodeId}
      optimizationNodes={optimizationNodes} optimizeNodePresent={Boolean(optimizeNode)}
      objective={objective} setObjective={setObjective} ranges={ranges} plan={plan}
      trialsText={trialsText} setTrialsText={setTrialsText} ranking={ranking} rankingError={rankingError}
      optimizing={optimizing} createPlan={createPlan} rankPlan={rankPlan} />
  </>;
}

export function AiSuggestionsTab({
  text, suggestions, suggestionsError, undoPreviewing, undoTarget,
  undoStatusLabel, undoStatusColor, startUndo, changeSuggestionStatus
}: {
  text: (zh: string, en: string) => string;
  suggestions: AiSuggestionSummary[];
  suggestionsError?: string;
  undoPreviewing: boolean;
  undoTarget?: AiSuggestionSummary;
  undoStatusLabel: (record: AiSuggestionSummary) => string;
  undoStatusColor: (record: AiSuggestionSummary) => string;
  startUndo: (record: AiSuggestionSummary) => void;
  changeSuggestionStatus: (suggestionId: string, action: 'apply' | 'undo' | 'reject') => void;
}) {
  const [kindFilter, setKindFilter] = useState<string>();
  const [statusFilter, setStatusFilter] = useState<string>();

  const filteredSuggestions = useMemo(() => suggestions.filter((item) => {
    if (kindFilter && item.kind !== kindFilter) return false;
    if (statusFilter && item.status !== statusFilter) return false;
    return true;
  }), [suggestions, kindFilter, statusFilter]);

  const kindOptions = useMemo(
    () => Array.from(new Set(suggestions.map((s) => s.kind))).map((k) => ({ value: k, label: k })),
    [suggestions]
  );
  const statusOptions = useMemo(
    () => Array.from(new Set(suggestions.map((s) => s.status))).map((s) => ({ value: s, label: s })),
    [suggestions]
  );

  const suggestionColumns: ColumnsType<AiSuggestionSummary> = [
    { title: text('建议', 'Suggestion'), dataIndex: 'title', ellipsis: true },
    { title: text('类型', 'Kind'), dataIndex: 'kind', width: 130 },
    { title: text('状态', 'Status'), dataIndex: 'status', width: 100, render: (value: string) => <Tag color={statusColor(value)}>{value}</Tag> },
    {
      title: text('撤销状态', 'Undo status'), key: 'undoStatus', width: 130,
      render: (_value, record) => <Tag color={undoStatusColor(record)}>{undoStatusLabel(record)}</Tag>
    },
    { title: text('提供者', 'Provider'), dataIndex: 'providerId', width: 160, ellipsis: true },
    { title: text('创建时间', 'Created'), dataIndex: 'createdAt', width: 180, render: (value: string) => new Date(value).toLocaleString() },
    {
      title: text('操作', 'Actions'), key: 'actions', width: 300,
      render: (_value, record) => <Space size={4}>
        {(record.status === 'Proposed' || record.status === 'Undone') && <Button size="small" onClick={() => changeSuggestionStatus(record.suggestionId, 'apply')}>{text('标记已应用', 'Mark applied')}</Button>}
        {record.status === 'Applied' && (record.hasChangeTransaction
          ? <Button size="small" type="primary"
              loading={undoPreviewing && undoTarget?.suggestionId === record.suggestionId}
              onClick={() => startUndo(record)}>{text('撤销并恢复参数', 'Undo & restore')}</Button>
          : <Button size="small" onClick={() => changeSuggestionStatus(record.suggestionId, 'undo')}>{text('标记已撤销', 'Mark undone')}</Button>)}
        {record.status === 'Proposed' && <Button size="small" danger onClick={() => changeSuggestionStatus(record.suggestionId, 'reject')}>{text('拒绝', 'Reject')}</Button>}
      </Space>
    }
  ];

  return (
    <Card size="small" title={text('AI 建议存证（可追溯 / 可撤销）', 'AI suggestion ledger (traceable / undoable)')}
      extra={<Space size={6}>
        <Select allowClear size="small" style={{ width: 150 }} value={kindFilter} onChange={setKindFilter}
          placeholder={text('按类型筛选', 'Filter kind')} options={kindOptions} />
        <Select allowClear size="small" style={{ width: 130 }} value={statusFilter} onChange={setStatusFilter}
          placeholder={text('按状态筛选', 'Filter status')} options={statusOptions} />
      </Space>}>
      {suggestionsError && <Alert type="warning" showIcon title={suggestionsError} style={{ marginBottom: 8 }} />}
      <Table size="small" rowKey="suggestionId" dataSource={filteredSuggestions} columns={suggestionColumns}
        pagination={{ pageSize: 10 }}
        expandable={{
          expandedRowRender: (record) => (
            <Descriptions size="small" column={2} bordered>
              <Descriptions.Item label={text('建议编号', 'ID')}>{record.suggestionId}</Descriptions.Item>
              <Descriptions.Item label={text('节点 / 流程', 'Node / Workflow')}>
                {record.nodeId ?? '—'} / {record.workflowId ?? '—'}
              </Descriptions.Item>
              <Descriptions.Item label={text('摘要', 'Summary')} span={2}>{record.summary}</Descriptions.Item>
            </Descriptions>
          )
        }} />
      <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
        {text('“标记已应用 / 标记已撤销”只记录建议处置状态，不会修改参数；通过诊断“应用建议到设计器”会记录参数变更事务，“撤销并恢复参数”将检查节点与人工修改、展示差异、恢复原始参数并重新编译。没有事务的旧记录只能“标记已撤销”。',
          '“Mark applied / Mark undone” only record disposition status and never change parameters. Applying diagnosis advice to the designer records a parameter change transaction; “Undo & restore” checks the node and manual edits, shows the diff, restores original parameters and recompiles. Legacy records without a transaction can only be marked undone.')}
      </Typography.Paragraph>
    </Card>
  );
}
