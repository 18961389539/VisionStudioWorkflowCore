import { useEffect, useState } from 'react';
import { Button, Card, Col, Divider, Empty, InputNumber, Row, Select, Space, Table, Tag, Typography } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import type { CircleDiagnosticResponse, NodeDiagnosisAdvisorDescriptor } from '../domain/aiAssistant';
import type { NodeRunReport, WorkflowPayload } from '../domain/types';

type WorkflowNodePayload = WorkflowPayload['nodes'][number];
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';
import AiNodeDiagnosisGenericPanel from './AiNodeDiagnosisGenericPanel';
import { severityColor, type DiagnosisForm } from './aiAssistantSupport';

type Props = {
  text: (zh: string, en: string) => string;
  currentWorkflow: WorkflowPayload;
  diagnosableNodes: WorkflowNodePayload[];
  diagnoseNodeId?: string;
  setDiagnoseNodeId: (id?: string) => void;
  diagnosisDescriptor?: NodeDiagnosisAdvisorDescriptor;
  diagnosisNode?: WorkflowNodePayload;
  diagnoseNode?: WorkflowNodePayload;
  isCircleDiagnosisNode: boolean;
  diagnoseForm: DiagnosisForm;
  updateDiagnosis: (patch: Partial<DiagnosisForm>) => void;
  diagnosing: boolean;
  diagnosis?: CircleDiagnosticResponse;
  lastNodeReport?: NodeRunReport;
  fillFromLastRun?: () => void;
  runDiagnosis: () => void;
  applyDiagnosis: (selectedParameters?: string[]) => void;
  createPlanForDiagnosis?: (suggestionId: string) => void;
  prepareWorkflowChange: PrepareWorkflowChange;
  onApplied: () => void;
};

export default function AiCircleDiagnosisTab({
  text, currentWorkflow, diagnosableNodes, diagnoseNodeId, setDiagnoseNodeId,
  diagnosisDescriptor, diagnosisNode, diagnoseNode, isCircleDiagnosisNode,
  diagnoseForm, updateDiagnosis, diagnosing, diagnosis, lastNodeReport, fillFromLastRun,
  runDiagnosis, applyDiagnosis, createPlanForDiagnosis, prepareWorkflowChange, onApplied
}: Props) {
  const [selectedParams, setSelectedParams] = useState<string[]>([]);

  useEffect(() => {
    setSelectedParams(
      diagnosis?.analysis.recommendations
        .filter((r) => r.canOneClickApply !== false && r.actionKind !== 'CanvasManual' && r.actionKind !== 'FieldReference')
        .map((r) => r.parameter) ?? []
    );
  }, [diagnosis]);
  const metricColumns: ColumnsType<NonNullable<CircleDiagnosticResponse['analysis']['metrics']>[number]> = [
    { title: text('参数名称', 'Metric'), dataIndex: 'name', width: 120 },
    { title: text('实际值', 'Actual'), dataIndex: 'actualValue', width: 90, render: (value?: string | null) => value ?? '-' },
    { title: text('允许值', 'Allowed'), dataIndex: 'allowedValue', width: 90, render: (value?: string | null) => value ?? '-' },
    { title: text('偏差', 'Deviation'), dataIndex: 'deviation', width: 85, render: (value?: string | null) => value ?? '-' },
    { title: text('数据来源', 'Source'), dataIndex: 'dataSource', width: 105 },
    { title: text('数据有效性', 'Validity'), dataIndex: 'validity', width: 90, render: (value: string) => <Tag color={value === '有效' ? 'green' : 'default'}>{value}</Tag> },
    { title: text('是否超限', 'Out of limit'), dataIndex: 'isOutOfLimit', width: 85, render: (value: string) => <Tag color={value === '是' ? 'red' : value === '否' ? 'green' : 'default'}>{value}</Tag> }
  ];

  const recommendationColumns: ColumnsType<CircleDiagnosticResponse['analysis']['recommendations'][number]> = [
    { title: text('参数', 'Parameter'), dataIndex: 'parameter', width: 150 },
    {
      title: text('执行分类', 'Action'), key: 'actionKind', width: 115,
      render: (_, record) => record.actionKind === 'CanvasManual'
        ? <Tag color="orange">{text('画布手动调整', 'Canvas manual')}</Tag>
        : record.actionKind === 'FieldReference' || record.canOneClickApply === false
          ? <Tag color="default">{text('现场排查参考', 'Field reference')}</Tag>
          : <Tag color="green">{text('可直接应用', 'Direct apply')}</Tag>
    },
    { title: text('当前值', 'Current'), dataIndex: 'currentValue', width: 100 },
    { title: text('建议值', 'Suggested'), dataIndex: 'recommendedValue', width: 100 },
    { title: text('风险', 'Risk'), dataIndex: 'risk', width: 80, render: (value: string) => <Tag color={value === 'High' ? 'red' : value === 'Medium' ? 'orange' : 'green'}>{value}</Tag> },
    { title: text('原因', 'Reason'), dataIndex: 'reason' },
    { title: text('置信度', 'Confidence'), dataIndex: 'confidence', width: 90, render: (value: number) => `${Math.round(value * 100)}%` }
  ];

  return <>
    <Card size="small" title={text('1 · 选择诊断节点', '1 · Select diagnosis node')} style={{ marginBottom: 10 }}>
      <Select style={{ width: '100%' }} value={diagnoseNodeId} onChange={setDiagnoseNodeId}
        placeholder={text('选择节点', 'Select node')}
        options={diagnosableNodes.map((node) => ({ value: node.id, label: `${node.name ?? node.id} · ${node.type}` }))} />
      {diagnosisDescriptor && <Space wrap style={{ marginTop: 8 }}>
        <Tag color="blue">{diagnosisDescriptor.title}</Tag>
        {diagnosisDescriptor.capabilities.map((capability) => <Tag key={capability} color="cyan">{capability}</Tag>)}
        <Typography.Text type="secondary">{text('适用节点', 'Node types')}：{diagnosisDescriptor.nodeTypes.join(', ')}</Typography.Text>
      </Space>}
      {diagnosableNodes.length === 0 && <Typography.Paragraph type="warning" style={{ marginTop: 8 }}>
        {text('当前工作流没有可诊断节点（支持卡尺、直线/圆拟合、模板匹配、Blob、二值化、划痕、缺陷对比、OCR、ONNX 检测、相机采集与标定）。',
          'No diagnosable node in the current workflow (caliper, line/circle fit, template match, blob, threshold, scratch, defect compare, OCR, ONNX detection, camera acquisition, calibration).')}
      </Typography.Paragraph>}
    </Card>
    {diagnosisNode && diagnosisDescriptor && !isCircleDiagnosisNode
      ? <AiNodeDiagnosisGenericPanel workflow={currentWorkflow} node={diagnosisNode} descriptor={diagnosisDescriptor}
          lastNodeReport={lastNodeReport} prepareWorkflowChange={prepareWorkflowChange} onApplied={onApplied} />
      : <Row gutter={10}>
        <Col span={9}>
          <Card size="small" title={text('2 · 本次观测', '2 · Observation')}
            extra={lastNodeReport && fillFromLastRun && <Space size={4}>
              <Tag color={lastNodeReport.success ? 'green' : 'red'}>
                {lastNodeReport.success ? text('最近运行成功', 'Last run OK') : text('最近运行失败', 'Last run Failed')}
              </Tag>
              <Button size="small" onClick={fillFromLastRun}>{text('回填遥测', 'Fill telemetry')}</Button>
            </Space>}>
            <div className="ai-field-grid">
              <label>{text('是否找到圆', 'Circle found')}<Select allowClear value={diagnoseForm.found === null ? undefined : diagnoseForm.found}
                onChange={(value) => updateDiagnosis({ found: value ?? null })}
                options={[
                  { value: true, label: text('是', 'Yes') },
                  { value: false, label: text('否', 'No') }
                ]} /></label>
              <label>{text('有效卡尺', 'Valid calipers')}<InputNumber min={0} max={361} value={diagnoseForm.validCaliperCount ?? undefined} onChange={(value) => updateDiagnosis({ validCaliperCount: value ?? null })} /></label>
              <label>{text('卡尺总数', 'Caliper count')}<InputNumber min={3} max={361} value={diagnoseForm.caliperCount} onChange={(value) => updateDiagnosis({ caliperCount: value ?? 72 })} /></label>
              <label>{text('拟合残差 (px)', 'Fit error (px)')}<InputNumber min={0} step={0.1} value={diagnoseForm.fitError ?? undefined} onChange={(value) => updateDiagnosis({ fitError: value ?? null })} /></label>
              <label>{text('名义半径 (px)', 'Nominal radius (px)')}<InputNumber min={1} value={diagnoseForm.nominalRadius} onChange={(value) => updateDiagnosis({ nominalRadius: value ?? 100 })} /></label>
              <label>{text('平均边缘对比度', 'Mean edge contrast')}<InputNumber min={0} value={diagnoseForm.meanEdgeContrast ?? undefined} onChange={(value) => updateDiagnosis({ meanEdgeContrast: value ?? null })} /></label>
              <label>{text('最小对比度', 'Min contrast')}<InputNumber min={0} value={diagnoseForm.minContrast} onChange={(value) => updateDiagnosis({ minContrast: value ?? 8 })} /></label>
              <label>{text('径向带宽 (px)', 'Radial band (px)')}<InputNumber min={1} value={diagnoseForm.radialBand} onChange={(value) => updateDiagnosis({ radialBand: value ?? 8 })} /></label>
              <label>{text('Sigma', 'Sigma')}<InputNumber min={0.4} step={0.1} value={diagnoseForm.sigma} onChange={(value) => updateDiagnosis({ sigma: value ?? 1 })} /></label>
              <label>{text('过曝比例', 'Overexposed ratio')}<InputNumber min={0} max={1} step={0.01} value={diagnoseForm.overexposedRatio ?? undefined} onChange={(value) => updateDiagnosis({ overexposedRatio: value ?? null })} /></label>
              <label>{text('角度覆盖 (deg)', 'Coverage (deg)')}<InputNumber min={0} max={360} value={diagnoseForm.coverageDeg ?? undefined} onChange={(value) => updateDiagnosis({ coverageDeg: value ?? null })} /></label>
              <label>{text('最大角度缺口 (deg)', 'Max angular gap (deg)')}<InputNumber min={0} max={360} value={diagnoseForm.maxAngularGapDeg ?? undefined} onChange={(value) => updateDiagnosis({ maxAngularGapDeg: value ?? null })} /></label>
              <label>{text('运行失败原因', 'Failure reason')}<Select allowClear value={diagnoseForm.failureReason || undefined}
                onChange={(value) => updateDiagnosis({ failureReason: value ?? '' })}
                options={[
                  { value: 'insufficient-valid-calipers', label: 'insufficient-valid-calipers' },
                  { value: 'too-few-edge-points', label: 'too-few-edge-points' },
                  { value: 'fit-error-exceeds-tolerance', label: 'fit-error-exceeds-tolerance' },
                  { value: 'fitted-radius-outside-tolerance', label: 'fitted-radius-outside-tolerance' },
                  { value: 'degenerate-circle-fit', label: 'degenerate-circle-fit' }
                ]} /></label>
            </div>
            <Space style={{ marginTop: 10 }} wrap>
              <Button type="primary" loading={diagnosing} disabled={!diagnoseNode} onClick={runDiagnosis}>{text('开始诊断', 'Diagnose')}</Button>
              {diagnosis && <Button disabled={diagnosis.analysis.recommendations.length > 0 && selectedParams.length === 0}
                onClick={() => applyDiagnosis(selectedParams)}>
                {text(`应用选中建议 (${selectedParams.length})`, `Apply selected (${selectedParams.length})`)}
              </Button>}
              {diagnosis && createPlanForDiagnosis && <Button onClick={() => createPlanForDiagnosis(diagnosis.suggestionId)}>
                {text('生成修改计划（安全审查）', 'Create safety plan')}
              </Button>}
            </Space>
          </Card>
        </Col>
        <Col span={15}>
          <Card size="small" title={text('诊断结果', 'Diagnosis result')}>
            {!diagnosis && <Empty description={text('填写观测值后开始诊断', 'Enter observations and start diagnosis')} />}
            {diagnosis && <>
              <Space wrap><Tag color={severityColor(diagnosis.analysis.severity)}>{diagnosis.analysis.severity}</Tag>
                <Typography.Text strong>{diagnosis.analysis.summary}</Typography.Text></Space>
              <Divider style={{ margin: '10px 0' }} />
              {diagnosis.analysis.metrics && diagnosis.analysis.metrics.length > 0 && <>
                <Typography.Text strong>{text('诊断指标明细', 'Diagnostic metrics')}</Typography.Text>
                <Table size="small" rowKey="name" pagination={false} style={{ marginTop: 6, marginBottom: 10 }}
                  scroll={{ x: 'max-content' }}
                  dataSource={diagnosis.analysis.metrics} columns={metricColumns} />
              </>}
              <Typography.Text strong>{text('发现的问题', 'Findings')}</Typography.Text>
              <ul className="ai-findings">
                {diagnosis.analysis.findings.map((finding) => <li key={finding.reasonCode}>
                  <Tag color={severityColor(finding.severity)}>{finding.severity}</Tag>{finding.message}
                </li>)}
              </ul>
              <Typography.Text strong>{text('参数建议（当前值 → 建议值）', 'Parameter advice (current → suggested)')}</Typography.Text>
              <Table size="small" rowKey="parameter" pagination={false} style={{ marginTop: 6 }}
                rowSelection={{
                  selectedRowKeys: selectedParams,
                  onChange: (keys) => setSelectedParams(keys.map(String)),
                  getCheckboxProps: (record) => ({
                    disabled: record.canOneClickApply === false || record.actionKind === 'CanvasManual' || record.actionKind === 'FieldReference'
                  })
                }}
                dataSource={diagnosis.analysis.recommendations} columns={recommendationColumns} />
              <Divider style={{ margin: '10px 0' }} />
              <Typography.Text strong>{text('诊断叙述', 'Narrative')}
                <Tag style={{ marginLeft: 8 }} color={diagnosis.narrative.aiUsed ? 'purple' : 'default'}>{diagnosis.narrative.source}</Tag>
              </Typography.Text>
              <pre className="ai-narrative">{diagnosis.narrative.text}</pre>
              <Typography.Text type="secondary">{text('建议编号', 'Suggestion')}：{diagnosis.suggestionId}</Typography.Text>
            </>}
          </Card>
        </Col>
      </Row>}
  </>;
}
