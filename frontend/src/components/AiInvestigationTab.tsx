import { useState } from 'react';
import { Alert, Button, Card, Col, Descriptions, Empty, Input, InputNumber, Row, Space, Table, Tag, Typography } from 'antd';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import type { AiCaseMatchResult, AiInvestigationEvidence, AiInvestigationReport, AiToolCallRecord } from '../domain/aiAssistant';

type Props = {
  text: (zh: string, en: string) => string;
  workflowId?: string;
};

const severityColor = (sev: string) =>
  sev === 'Critical' ? 'red' : sev === 'Warning' ? 'orange' : 'blue';

export default function AiInvestigationTab({ text, workflowId }: Props) {
  const [question, setQuestion] = useState(
    text('为什么近期产线漏检率升高，是否存在节点超时或最近变更？', 'Why did false negatives increase recently? Are there node timeouts or recent changes?')
  );
  const [jobId, setJobId] = useState('');
  const [baselineRunId, setBaselineRunId] = useState('');
  const [targetRunId, setTargetRunId] = useState('');
  const [lookbackDays, setLookbackDays] = useState<number>(7);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const [report, setReport] = useState<AiInvestigationReport>();
  const [caseQuery, setCaseQuery] = useState('');
  const [caseMatches, setCaseMatches] = useState<AiCaseMatchResult[]>([]);
  const [searchingCases, setSearchingCases] = useState(false);

  const searchCases = async () => {
    setSearchingCases(true);
    try {
      const res = await apiJson<AiCaseMatchResult[]>(ai.cases(caseQuery.trim() || undefined, undefined, 10));
      setCaseMatches(res);
    } catch {
      // 忽略检索异常，保持界面稳定
    } finally {
      setSearchingCases(false);
    }
  };

  const runInvestigation = async () => {
    if (!question.trim()) return;
    setBusy(true);
    setError(undefined);
    try {
      const res = await apiJson<AiInvestigationReport>(ai.investigate, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          question: question.trim(),
          jobId: jobId.trim() || undefined,
          workflowId: workflowId || undefined,
          baselineRunId: baselineRunId.trim() || undefined,
          targetRunId: targetRunId.trim() || undefined,
          lookbackDays,
          useAiNarrative: true
        }),
        errorLabel: text('智能排查失败', 'Investigation failed')
      });
      setReport(res);
    } catch (err) {
      setError(err instanceof Error ? err.message : text('智能排查失败', 'Investigation failed'));
    } finally {
      setBusy(false);
    }
  };

  return <Row gutter={10}>
    <Col span={9}>
      <Card size="small" title={text('只读调查型 Agent', 'Read-only Investigation Agent')}>
        <Alert type="info" showIcon style={{ marginBottom: 8 }}
          title={text('Agent 仅调用只读工具（追溯统计、Run 对比、节点耗时、审计变更），绝不直接修改任何工作流或设备配置。',
            'Agent only calls read-only tools (trace stats, run diff, node duration, audit changes) and never mutates workflows or devices.')} />
        <Input.TextArea rows={4} value={question} onChange={(e) => setQuestion(e.target.value)} />
        <Space direction="vertical" style={{ width: '100%', marginTop: 8 }} size={6}>
          <Input placeholder={text('配方 ID（可选）', 'Job ID (optional)')} value={jobId} onChange={(e) => setJobId(e.target.value)} />
          <Space wrap>
            <Input style={{ width: 150 }} placeholder={text('基线 Run ID（可选）', 'Baseline Run ID')} value={baselineRunId} onChange={(e) => setBaselineRunId(e.target.value)} />
            <Input style={{ width: 150 }} placeholder={text('目标 Run ID（可选）', 'Target Run ID')} value={targetRunId} onChange={(e) => setTargetRunId(e.target.value)} />
          </Space>
          <Space>
            <span>{text('回溯天数', 'Lookback days')}</span>
            <InputNumber min={1} max={90} value={lookbackDays} onChange={(v) => setLookbackDays(v ?? 7)} />
            <Button type="primary" loading={busy} disabled={!question.trim()} onClick={() => void runInvestigation()}>
              {text('开始只读排查', 'Start investigation')}
            </Button>
          </Space>
        </Space>
        {error && <Alert type="error" showIcon style={{ marginTop: 8 }} message={error} />}
      </Card>
      <Card size="small" style={{ marginTop: 10 }} title={text('历史成功案例库 (Case Memory)', 'Case Memory Search')}>
        <Space.Compact style={{ width: '100%' }}>
          <Input placeholder={text('输入症状/节点/参数关键词', 'Symptom, node or parameter')} value={caseQuery}
            onChange={(e) => setCaseQuery(e.target.value)} onPressEnter={() => void searchCases()} />
          <Button loading={searchingCases} onClick={() => void searchCases()}>{text('检索案例', 'Search')}</Button>
        </Space.Compact>
        {caseMatches.length > 0 && <Table<AiCaseMatchResult>
          size="small"
          style={{ marginTop: 8 }}
          rowKey={(r) => r.case.caseId}
          dataSource={caseMatches}
          pagination={false}
          columns={[
            { title: text('案例', 'Case'), render: (_: unknown, r) => r.case.title },
            { title: text('匹配度', 'Score'), width: 80, render: (_: unknown, r) => <Tag color="green">{Math.round(r.similarityScore * 100)}%</Tag> },
            { title: text('有效方案', 'Resolution'), render: (_: unknown, r) => r.case.resolutionSummary }
          ]}
        />}
      </Card>
    </Col>
    <Col span={15}>
      <Card size="small" title={text('排查证据链与工具调用轨迹', 'Investigation Evidence & Tool Calls')}>
        {!report && <Empty description={text('输入排查问题并点击开始', 'Enter a question to investigate')} />}
        {report && <Space direction="vertical" style={{ width: '100%' }} size={10}>
          <Descriptions size="small" column={2} bordered>
            <Descriptions.Item label={text('排查编号', 'ID')}>{report.investigationId}</Descriptions.Item>
            <Descriptions.Item label={text('模型版本', 'Model')}>{report.providerId} / {report.modelVersion}</Descriptions.Item>
            <Descriptions.Item label={text('摘要', 'Summary')} span={2}>{report.summary}</Descriptions.Item>
            <Descriptions.Item label={text('审计追溯 ID', 'Audit Trace')}>{report.auditTraceId}</Descriptions.Item>
            <Descriptions.Item label={text('AI 总结', 'AI Narrative')}>{report.aiUsed ? 'Yes' : 'Local Rules'}</Descriptions.Item>
          </Descriptions>

          <Typography.Text strong>{text('观测证据', 'Observed Evidences')}</Typography.Text>
          <Table<AiInvestigationEvidence>
            size="small"
            rowKey={(r) => `${r.category}-${r.title}`}
            dataSource={report.evidences}
            pagination={false}
            columns={[
              { title: text('级别', 'Severity'), dataIndex: 'severity', width: 90, render: (v: string) => <Tag color={severityColor(v)}>{v}</Tag> },
              { title: text('类别', 'Category'), dataIndex: 'category', width: 120 },
              { title: text('标题', 'Title'), dataIndex: 'title', width: 170 },
              { title: text('详情', 'Detail'), dataIndex: 'detail' }
            ]}
          />

          <Typography.Text strong>{text('只读工具调用序列', 'Read-Only Tool Calls')}</Typography.Text>
          <Table<AiToolCallRecord>
            size="small"
            rowKey={(r, idx) => `${r.toolName}-${idx}`}
            dataSource={report.toolCalls}
            pagination={false}
            columns={[
              { title: text('工具', 'Tool'), dataIndex: 'toolName', width: 210 },
              { title: text('参数', 'Args'), dataIndex: 'argumentsSummary' },
              { title: text('状态', 'Status'), dataIndex: 'status', width: 90, render: (v: string) => <Tag color={v === 'Success' ? 'green' : 'orange'}>{v}</Tag> },
              { title: text('耗时(ms)', 'Duration'), dataIndex: 'durationMs', width: 90 }
            ]}
          />

          <Typography.Text strong>{text('排查总结与建议', 'Narrative & Next Steps')}</Typography.Text>
          <pre style={{ whiteSpace: 'pre-wrap', margin: 0, padding: 8, background: 'rgba(0,0,0,0.03)', borderRadius: 6 }}>{report.narrative}</pre>
        </Space>}
      </Card>
    </Col>
  </Row>;
}
