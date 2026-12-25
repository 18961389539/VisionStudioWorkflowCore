import { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Card, Descriptions, Input, Space, Table, Tag, Typography } from 'antd';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import type {
  AiInvocationTrace,
  AiModificationPlan,
  AiStructuredParameterChange
} from '../domain/aiAssistant';

type Props = {
  text: (zh: string, en: string) => string;
  onApplied: () => void;
  refreshKey?: number;
};

const riskColor = (risk: string) =>
  risk === 'Critical' ? 'red' : risk === 'High' ? 'orange' : risk === 'Medium' ? 'gold' : 'green';

const planStatusColor = (status: string) =>
  status === 'Executed' ? 'green'
    : status === 'PendingApproval' ? 'orange'
      : status === 'RolledBack' ? 'default'
        : status === 'Failed' || status === 'Rejected' ? 'red'
          : 'blue';

export default function AiModificationPlanPanel({ text, onApplied, refreshKey }: Props) {
  const [plans, setPlans] = useState<AiModificationPlan[]>([]);
  const [traces, setTraces] = useState<AiInvocationTrace[]>([]);
  const [selectedPlan, setSelectedPlan] = useState<AiModificationPlan | null>(null);
  const [approvalIdInput, setApprovalIdInput] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  const load = useCallback(async () => {
    try {
      const [loadedPlans, loadedTraces] = await Promise.all([
        apiJson<AiModificationPlan[]>(ai.plans),
        apiJson<AiInvocationTrace[]>(ai.auditTraces(50))
      ]);
      setPlans(loadedPlans);
      setTraces(loadedTraces);
      setSelectedPlan((prev) => (prev ? loadedPlans.find((p) => p.planId === prev.planId) ?? loadedPlans[0] ?? null : loadedPlans[0] ?? null));
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load, refreshKey]);

  const executePlan = useCallback(async (plan: AiModificationPlan) => {
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      const headers: Record<string, string> = {};
      if (approvalIdInput.trim()) {
        headers['X-VS-Approval-Id'] = approvalIdInput.trim();
      }
      const res = await apiJson<AiModificationPlan | { approvalId?: string; message?: string }>(
        ai.executePlan(plan.planId),
        {
          method: 'POST',
          headers,
          body: JSON.stringify({ note: 'Executed from AI Safety Panel', datasetId: plan.datasetId })
        }
      );
      if ('planId' in res) {
        setNotice(text(`计划 ${res.planId} 已执行（版本快照：${res.preExecutionVersionId ?? '无'}）`, `Plan ${res.planId} executed (snapshot: ${res.preExecutionVersionId ?? 'none'})`));
        onApplied();
      } else if (res.approvalId) {
        setApprovalIdInput(res.approvalId);
        setNotice(res.message ?? text(`已生成审批单 ${res.approvalId}，需二人审批后执行。`, `Approval ${res.approvalId} created; two-person approval required.`));
      }
      await load();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }, [approvalIdInput, load, onApplied, text]);

  const rollbackPlan = useCallback(async (plan: AiModificationPlan) => {
    setBusy(true);
    setError(null);
    try {
      await apiJson<AiModificationPlan>(ai.rollbackPlan(plan.planId), {
        method: 'POST',
        body: JSON.stringify({ note: 'Rollback from AI Safety Panel' })
      });
      setNotice(text(`已回滚至执行前版本 ${plan.preExecutionVersionId ?? ''}`, `Rolled back to ${plan.preExecutionVersionId ?? ''}`));
      onApplied();
      await load();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }, [load, onApplied, text]);

  const relatedTrace = selectedPlan?.auditTraceId
    ? traces.find((t) => t.traceId === selectedPlan.auditTraceId)
    : undefined;

  return <Space direction="vertical" style={{ width: '100%' }} size={12}>
    <Alert type="info" showIcon
      title={text(
        '安全边界：AI 默认仅生成修改计划与影响范围，不直接执行。高危操作（生产运行、删除数据、修改标定、判定阈值）强制要求二人审批；执行前自动创建工作流版本，执行后自动运行回归测试。',
        'Safety boundary: AI only generates modification plans and impact scopes by default. High-risk actions require two-person approval, automatic pre-execution workflow versioning, and post-execution regression testing.'
      )} />
    {error && <Alert type="error" showIcon message={error} />}
    {notice && <Alert type="success" showIcon message={notice} />}

    <Card size="small" title={text('AI 修改计划清单', 'AI Modification Plans')}
      extra={<Button size="small" onClick={() => void load()}>{text('刷新', 'Refresh')}</Button>}>
      <Table<AiModificationPlan>
        size="small"
        rowKey="planId"
        dataSource={plans}
        pagination={{ pageSize: 5 }}
        onRow={(record) => ({ onClick: () => setSelectedPlan(record) })}
        columns={[
          { title: text('计划 ID', 'Plan ID'), dataIndex: 'planId', width: 170 },
          { title: text('标题', 'Title'), dataIndex: 'title' },
          {
            title: text('状态', 'Status'), dataIndex: 'status', width: 130,
            render: (status: string) => <Tag color={planStatusColor(status)}>{status}</Tag>
          },
          {
            title: text('最高风险', 'Risk'), width: 100,
            render: (_: unknown, row) => <Tag color={riskColor(row.impactScope.highestRiskLevel)}>{row.impactScope.highestRiskLevel}</Tag>
          },
          {
            title: text('审批', 'Approval'), width: 110,
            render: (_: unknown, row) => row.requiresApproval
              ? <Tag color="orange">{row.requiredCriticalActionId ?? 'Required'}</Tag>
              : <Tag color="green">{text('无需审批', 'None')}</Tag>
          }
        ]}
      />
    </Card>

    {selectedPlan && <Card size="small" title={`${selectedPlan.title} (${selectedPlan.planId})`}
      extra={<Space>
        {selectedPlan.requiresApproval && <Input size="small" style={{ width: 200 }}
          placeholder={text('审批单 ID (X-VS-Approval-Id)', 'Approval ID')}
          value={approvalIdInput} onChange={(e) => setApprovalIdInput(e.target.value)} />}
        <Button type="primary" size="small" loading={busy}
          disabled={selectedPlan.status === 'Executed' || selectedPlan.status === 'RolledBack'}
          onClick={() => void executePlan(selectedPlan)}>
          {text('审批后执行', 'Execute Plan')}
        </Button>
        {selectedPlan.preExecutionVersionId && <Button danger size="small" loading={busy}
          onClick={() => void rollbackPlan(selectedPlan)}>
          {text('回滚至执行前版本', 'Rollback')}
        </Button>}
      </Space>}>
      <Descriptions size="small" column={2} bordered style={{ marginBottom: 12 }}>
        <Descriptions.Item label={text('影响范围摘要', 'Impact Scope')} span={2}>{selectedPlan.impactScope.summary}</Descriptions.Item>
        <Descriptions.Item label={text('受影响节点', 'Affected Nodes')}>
          {selectedPlan.impactScope.affectedNodeIds.join(', ') || '-'}
        </Descriptions.Item>
        <Descriptions.Item label={text('下游波及节点', 'Downstream Nodes')}>
          {selectedPlan.impactScope.downstreamNodeIds.join(', ') || '-'}
        </Descriptions.Item>
        <Descriptions.Item label={text('执行前版本快照', 'Pre-Execution Version')}>
          {selectedPlan.preExecutionVersionId ?? text('未执行', 'Not executed')}
        </Descriptions.Item>
        <Descriptions.Item label={text('回归测试结果', 'Regression Result')}>
          {selectedPlan.regressionResult
            ? `${selectedPlan.regressionResult.status} · ${selectedPlan.regressionResult.message}`
            : text('未运行', 'Not run')}
        </Descriptions.Item>
      </Descriptions>

      <Typography.Text strong>{text('结构化参数变更清单', 'Structured Parameter Changes')}</Typography.Text>
      <Table<AiStructuredParameterChange>
        size="small"
        rowKey="changeId"
        dataSource={selectedPlan.changes}
        pagination={false}
        style={{ marginTop: 6, marginBottom: 12 }}
        columns={[
          { title: text('节点', 'Node'), dataIndex: 'nodeId', width: 130 },
          { title: text('参数', 'Parameter'), dataIndex: 'parameter', width: 150 },
          { title: text('变更前', 'Before'), render: (_: unknown, r) => JSON.stringify(r.beforeValue ?? null) },
          { title: text('变更后', 'After'), render: (_: unknown, r) => JSON.stringify(r.afterValue ?? null) },
          { title: text('安全域', 'Domain'), dataIndex: 'safetyDomain', width: 140 },
          { title: text('风险', 'Risk'), dataIndex: 'riskLevel', width: 90, render: (v: string) => <Tag color={riskColor(v)}>{v}</Tag> },
          { title: text('波及节点', 'Downstream'), render: (_: unknown, r) => r.affectedNodeIds.join(', ') || '-' }
        ]}
      />

      {relatedTrace && <Descriptions size="small" column={2} bordered title={text('AI 调用审计追溯', 'AI Invocation Audit Trace')}>
        <Descriptions.Item label={text('模型版本', 'Model Version')}>{relatedTrace.providerId} / {relatedTrace.modelVersion}</Descriptions.Item>
        <Descriptions.Item label={text('最终状态', 'Final Status')}>{relatedTrace.finalStatus}</Descriptions.Item>
        <Descriptions.Item label={text('提示词', 'Prompt')} span={2}>{relatedTrace.userPrompt ?? '-'}</Descriptions.Item>
        <Descriptions.Item label={text('工具调用', 'Tool Calls')} span={2}>
          {relatedTrace.toolCalls.map((t) => `${t.toolName}(${t.status})`).join(' → ') || '-'}
        </Descriptions.Item>
      </Descriptions>}
    </Card>}
  </Space>;
}
