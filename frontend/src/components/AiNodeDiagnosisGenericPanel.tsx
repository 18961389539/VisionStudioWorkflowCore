import { useEffect, useState } from 'react';
import { Alert, Button, Card, Col, Divider, Empty, InputNumber, Row, Space, Table, Tag, Typography, message } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import { useI18n } from '../i18n/provider';
import type {
  NodeDiagnosisAdvisorDescriptor, NodeDiagnosisRecommendation, NodeDiagnosisResponse
} from '../domain/aiAssistant';
import { isNodeDiagnosisResponse } from '../domain/aiAssistant';
import type { NodeRunReport, WorkflowPayload } from '../domain/types';
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';
import { extractGenericNodeMetrics, parseSuggestedValue, severityColor } from './aiAssistantSupport';

type Props = {
  workflow: WorkflowPayload;
  node: WorkflowPayload['nodes'][number];
  descriptor: NodeDiagnosisAdvisorDescriptor;
  lastNodeReport?: NodeRunReport;
  prepareWorkflowChange: PrepareWorkflowChange;
  onApplied: () => void;
};

const canApplyRecommendation = (rec: NodeDiagnosisRecommendation): boolean =>
  rec.canOneClickApply !== false
  && rec.actionKind !== 'CanvasManual'
  && rec.actionKind !== 'FieldReference'
  && !/roi$/i.test(rec.parameter);

const actionKindTag = (rec: NodeDiagnosisRecommendation, text: (zh: string, en: string) => string) => {
  if (rec.actionKind === 'CanvasManual' || /roi$/i.test(rec.parameter))
    return <Tag color="orange">{text('画布手动调整', 'Canvas manual')}</Tag>;
  if (rec.actionKind === 'FieldReference' || rec.canOneClickApply === false)
    return <Tag color="default">{text('现场排查参考', 'Field reference')}</Tag>;
  return <Tag color="green">{text('可直接应用', 'Direct apply')}</Tag>;
};

/** 通用节点诊断卡片：按 INodeTuningAdvisor 描述动态生成指标输入，规则结果全部由后端确定性引擎给出。 */
export default function AiNodeDiagnosisGenericPanel({ workflow, node, descriptor, lastNodeReport, prepareWorkflowChange, onApplied }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, holder] = message.useMessage();
  const [values, setValues] = useState<Record<string, number | undefined>>({});
  const [diagnosing, setDiagnosing] = useState(false);
  const [error, setError] = useState<string>();
  const [diagnosis, setDiagnosis] = useState<NodeDiagnosisResponse>();
  const [selectedParams, setSelectedParams] = useState<string[]>([]);

  useEffect(() => {
    const parameters = (node.parameters ?? {}) as Record<string, unknown>;
    const telemetry = extractGenericNodeMetrics(lastNodeReport, descriptor.metrics);
    const next: Record<string, number | undefined> = {};
    for (const metric of descriptor.metrics) {
      if (metric in telemetry) {
        next[metric] = telemetry[metric];
        continue;
      }
      const raw = parameters[metric];
      const parsed = typeof raw === 'number' ? raw : typeof raw === 'string' ? Number(raw) : NaN;
      if (Number.isFinite(parsed)) next[metric] = parsed;
    }
    setValues(next);
    setError(undefined);
    setDiagnosis(undefined);
    setSelectedParams([]);
  }, [node.id, node.type, descriptor.advisorId, descriptor.metrics, node.parameters, lastNodeReport]);

  useEffect(() => {
    setSelectedParams(
      diagnosis?.result.recommendations
        .filter((r) => canApplyRecommendation(r))
        .map((r) => r.parameter) ?? []
    );
  }, [diagnosis]);

  const fillTelemetry = () => {
    const telemetry = extractGenericNodeMetrics(lastNodeReport, descriptor.metrics);
    if (Object.keys(telemetry).length === 0) {
      messageApi.info(text('最近一次运行中未包含该节点的匹配观测指标。', 'No matching observation metrics in the latest run.'));
      return;
    }
    setValues((current) => ({ ...current, ...telemetry }));
    messageApi.info(text('已从最近一次运行回填节点观测指标。', 'Filled observations from the latest run.'));
  };

  const run = async () => {
    setDiagnosing(true);
    setError(undefined);
    try {
      const metrics = Object.fromEntries(
        Object.entries(values).filter((entry): entry is [string, number] => typeof entry[1] === 'number' && Number.isFinite(entry[1]))
      );
      const response = await apiJson<NodeDiagnosisResponse>(ai.nodeDiagnosis, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          context: {
            nodeId: node.id,
            nodeType: node.type,
            parameters: (node.parameters ?? {}) as Record<string, unknown>,
            metrics,
          },
          useAiNarrative: true,
        }),
        errorLabel: text('节点诊断失败', 'Node diagnosis failed'),
      });
      if (!isNodeDiagnosisResponse(response)) throw new Error(text('诊断响应格式无效', 'Invalid diagnosis response'));
      setDiagnosis(response);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : text('节点诊断失败', 'Node diagnosis failed'));
    } finally {
      setDiagnosing(false);
    }
  };

  const apply = async () => {
    if (!diagnosis) return;
    const parameters = { ...((node.parameters ?? {}) as Record<string, unknown>) };
    const allowSet = new Set(selectedParams);
    let appliedCount = 0;
    for (const recommendation of diagnosis.result.recommendations) {
      if (!canApplyRecommendation(recommendation) || !allowSet.has(recommendation.parameter)) continue;
      parameters[recommendation.parameter] = parseSuggestedValue(recommendation.recommendedValue);
      appliedCount += 1;
    }
    if (appliedCount === 0) {
      messageApi.warning(text('本次建议仅涉及 ROI/搜索区域等画布对象，请在画布中手动调整。',
        'These recommendations only concern canvas objects such as ROI; adjust them on the canvas.'));
      return;
    }
    const updated: WorkflowPayload = {
      ...workflow,
      nodes: workflow.nodes.map((item) => item.id === node.id ? { ...item, parameters } : item),
    };
    try {
      const change = prepareWorkflowChange(text('应用节点诊断建议', 'Apply node diagnosis advice'), 'edit');
      const applied = await change.apply(updated);
      if (!applied) return;
      await apiJson(ai.applySuggestion(diagnosis.suggestionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          note: 'engineer applied node diagnosis advice to designer',
          workflowId: updated.id,
          nodeId: node.id,
          beforeWorkflow: workflow,
          afterWorkflow: updated
        }),
      });
      messageApi.success(text(`已应用 ${appliedCount} 项参数建议到设计器，并记录可撤销的参数变更事务。`,
        `Applied ${appliedCount} parameter advice item(s) to the designer and recorded a restorable change transaction.`));
      onApplied();
    } catch (reason) {
      messageApi.error(reason instanceof Error ? reason.message : text('应用建议失败', 'Failed to apply advice'));
    }
  };

  const columns: ColumnsType<NodeDiagnosisRecommendation> = [
    { title: text('参数', 'Parameter'), dataIndex: 'parameter', width: 150 },
    {
      title: text('执行分类', 'Action'), key: 'actionKind', width: 115,
      render: (_, record) => actionKindTag(record, text),
    },
    { title: text('当前值', 'Current'), dataIndex: 'currentValue', width: 100 },
    { title: text('建议值', 'Suggested'), dataIndex: 'recommendedValue', width: 100 },
    {
      title: text('风险', 'Risk'), dataIndex: 'risk', width: 80,
      render: (value: string) => <Tag color={value === 'High' ? 'red' : value === 'Medium' ? 'orange' : 'green'}>{value}</Tag>,
    },
    {
      title: text('原因', 'Reason'), dataIndex: 'reason',
      render: (value: string, record) => <>
        <div>{value}</div>
        {record.validationNote && <Typography.Text type="secondary" style={{ fontSize: 12 }}>{record.validationNote}</Typography.Text>}
      </>
    },
    { title: text('置信度', 'Confidence'), dataIndex: 'confidence', width: 90, render: (value: number) => `${Math.round(value * 100)}%` },
  ];

  return <>
    {holder}
    <Row gutter={10}>
      <Col span={9}>
        <Card size="small" title={text(`2 · 观测指标（${descriptor.title}）`, `2 · Observations (${descriptor.title})`)}
          extra={lastNodeReport && <Space size={4}>
            <Tag color={lastNodeReport.success ? 'green' : 'red'}>
              {lastNodeReport.success ? text('最近运行成功', 'Last run OK') : text('最近运行失败', 'Last run Failed')}
            </Tag>
            <Button size="small" onClick={fillTelemetry}>{text('回填遥测', 'Fill telemetry')}</Button>
          </Space>}>
          <Typography.Paragraph type="secondary">
            {text('只填写已有观测指标；未填写的指标不参与规则判断，诊断值全部来自本地确定性规则。',
              'Fill the observed metrics you have; missing metrics are ignored by the deterministic rules.')}
          </Typography.Paragraph>
          <div className="ai-field-grid">
            {descriptor.metrics.map((metric) => <label key={metric}>
              {metric}
              <InputNumber value={values[metric]} placeholder={text('未观测', 'not observed')}
                onChange={(value) => setValues((current) => ({ ...current, [metric]: value ?? undefined }))} />
            </label>)}
          </div>
          {error && <Alert type="error" showIcon style={{ marginTop: 8 }} title={error} />}
          <Space style={{ marginTop: 10 }}>
            <Button type="primary" loading={diagnosing} onClick={() => void run()}>{text('开始诊断', 'Diagnose')}</Button>
          {diagnosis && <Button disabled={selectedParams.length === 0}
            onClick={() => void apply()}>
            {text(`应用选中建议 (${selectedParams.length})`, `Apply selected (${selectedParams.length})`)}
          </Button>}
          </Space>
          <Divider style={{ margin: '10px 0' }} />
          <Space wrap>
            {descriptor.capabilities.map((capability) => <Tag key={capability} color="cyan">{capability}</Tag>)}
          </Space>
        </Card>
      </Col>
      <Col span={15}>
        <Card size="small" title={text('诊断结果', 'Diagnosis result')}>
          {!diagnosis && <Empty description={text('填写观测指标后开始诊断', 'Enter observations and start diagnosis')} />}
          {diagnosis && <>
            <Space wrap>
              <Tag color={severityColor(diagnosis.result.severity)}>{diagnosis.result.severity}</Tag>
              <Tag color="blue">{diagnosis.result.advisorId}</Tag>
              <Typography.Text strong>{diagnosis.result.summary}</Typography.Text>
            </Space>
            <Divider style={{ margin: '10px 0' }} />
            <Typography.Text strong>{text('发现的问题', 'Findings')}</Typography.Text>
            <ul className="ai-findings">
              {diagnosis.result.findings.map((finding) => <li key={finding.reasonCode}>
                <Tag color={severityColor(finding.severity)}>{finding.severity}</Tag>{finding.message}
              </li>)}
            </ul>
            <Typography.Text strong>{text('参数建议（当前值 → 建议值）', 'Parameter advice (current → suggested)')}</Typography.Text>
            <Table size="small" rowKey="parameter" pagination={false} style={{ marginTop: 6 }}
              rowSelection={{
                selectedRowKeys: selectedParams,
                onChange: (keys) => setSelectedParams(keys.map(String)),
                getCheckboxProps: (record) => ({ disabled: !canApplyRecommendation(record) })
              }}
              dataSource={diagnosis.result.recommendations} columns={columns} />
            {diagnosis.result.evidence.length > 0 && <>
              <Divider style={{ margin: '10px 0' }} />
              <Typography.Text strong>{text('观测证据', 'Evidence')}</Typography.Text>
              <ul className="ai-findings">
                {diagnosis.result.evidence.map((item) => <li key={item}>{item}</li>)}
              </ul>
            </>}
            <Divider style={{ margin: '10px 0' }} />
            <Typography.Text strong>{text('诊断叙述', 'Narrative')}
              <Tag style={{ marginLeft: 8 }} color={diagnosis.narrative.aiUsed ? 'purple' : 'default'}>{diagnosis.narrative.source}</Tag>
            </Typography.Text>
            <pre className="ai-narrative">{diagnosis.narrative.text}</pre>
            <Typography.Text type="secondary">{text('建议编号', 'Suggestion')}：{diagnosis.suggestionId}</Typography.Text>
          </>}
        </Card>
      </Col>
    </Row>
  </>;
}
