import { Alert, Button, Card, Empty, Input, Space, Table, Tag, Typography } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import type {
  OptimizationCandidateReport, OptimizationReport, OptimizationSession
} from '../domain/aiAssistant';
import { useI18n } from '../i18n/provider';
import { autoEvidenceColor } from './aiAssistantSupport';

type Props = {
  report: OptimizationReport | null;
  session?: OptimizationSession;
  adoptJobId: string;
  onAdoptJobIdChange: (value: string) => void;
  busy: boolean;
  onAdopt: () => void;
  onReject: () => void;
};

/** 「优化报告」卡片：汇总自动调参结果、候选排名、独立验证与采用/拒绝操作。 */
export default function AiOptimizationReportCard({
  report: autoReport, session: autoSession, adoptJobId, onAdoptJobIdChange, busy: autoRunning, onAdopt, onReject
}: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const candidateColumns: ColumnsType<OptimizationCandidateReport> = [
    { title: '#', key: 'rank', width: 44, render: (_value, _row, index) => index + 1 },
    { title: text('候选', 'Candidate'), dataIndex: 'candidateId', width: 84 },
    {
      title: text('证据', 'Evidence'), dataIndex: 'evidenceStatus', width: 104,
      render: (status: string) => <Tag color={autoEvidenceColor(status)}>{status}</Tag>,
    },
    {
      title: text('约束', 'Constraints'), dataIndex: 'constraintsSatisfied', width: 70,
      render: (passed: boolean) => <Tag color={passed ? 'green' : 'red'}>{passed ? text('通过', 'Pass') : text('未通过', 'Fail')}</Tag>,
    },
    {
      title: 'Pareto', dataIndex: 'onParetoFront', width: 72,
      render: (on: boolean) => on ? <Tag color="blue">{text('前沿', 'Front')}</Tag> : '—',
    },
    {
      title: text('复核', 'Holdout'), dataIndex: 'holdoutPassed', width: 76,
      render: (passed: boolean, row) => row.holdoutEvaluated
        ? <Tag color={passed ? 'green' : 'red'}>{passed ? text('通过', 'Pass') : text('失败', 'Fail')}</Tag> : '—',
    },
    { title: text('评分', 'Score'), dataIndex: 'score', width: 88, align: 'right', render: (value: number) => value.toFixed(3) },
    { title: text('指标', 'Metrics'), dataIndex: 'metricNotes', render: (notes: string[]) => notes.join(' · '), ellipsis: true },
  ];
  const holdoutView = autoReport?.holdout;
  const autoRecommended = autoReport?.recommended ?? null;

  return <Card size="small" title={text('优化报告', 'Optimization report')}>
    {!autoReport && (autoSession?.status === 'Pending' || autoSession?.status === 'Running'
      ? <Empty description={text('正在生成优化报告…', 'Generating optimization report…')} />
      : <Empty description={text('输入自然语言需求并选择数据集后开始自动调参', 'Enter a natural-language requirement and select a dataset to start')} />)}
    {autoReport && <>
      <Alert type={autoRecommended ? 'success' : 'warning'} showIcon title={autoReport.summary} />
      <Space wrap style={{ marginTop: 8 }}>
        <Tag color="blue">{autoReport.objective}</Tag>
        <Tag>{text('调参样本', 'Tuning samples')} {autoReport.baseline?.metrics.sampleCount ?? 0}</Tag>
        <Tag>{text('独立验证样本', 'Holdout samples')} {autoReport.holdout?.itemCount ?? 0}</Tag>
        <Tag>{text('Pareto 前沿', 'Pareto front')} {autoReport.paretoFrontCandidateIds.length}</Tag>
        {autoReport.recognizedClauses.map((clause) => <Tag key={clause} color="cyan">{clause}</Tag>)}
      </Space>
      {autoReport.warnings.length > 0 && <Alert type="warning" showIcon style={{ marginTop: 8 }}
        title={text('执行提示', 'Warnings')}
        description={<ul>{autoReport.warnings.map((item) => <li key={item}>{item}</li>)}</ul>} />}
      {autoReport.beforeAfter.length > 0 && <>
        <Typography.Paragraph strong style={{ marginTop: 10 }}>{text('优化前后对比', 'Before / after comparison')}</Typography.Paragraph>
        <Table size="small" rowKey="metric" pagination={false} dataSource={autoReport.beforeAfter} columns={[
          { title: text('指标', 'Metric'), dataIndex: 'metric', width: 150 },
          { title: text('优化前', 'Before'), dataIndex: 'before' },
          { title: text('优化后', 'After'), dataIndex: 'after' },
        ]} />
      </>}
      {holdoutView && <Alert type={holdoutView.passed ? 'success' : 'warning'} showIcon style={{ marginTop: 8 }}
        title={holdoutView.passed ? text('独立验证集复核通过', 'Holdout validation passed') : text('独立验证集复核未通过', 'Holdout validation failed')}
        description={<>
          <div>{holdoutView.summary}</div>
          {holdoutView.violations.length > 0 && <ul>{holdoutView.violations.slice(0, 5).map((item) => <li key={item}>{item}</li>)}</ul>}
        </>} />}
      <Typography.Paragraph strong style={{ marginTop: 10 }}>{text('候选方案（按评分排序）', 'Candidates (ranked)')}</Typography.Paragraph>
      <Table<OptimizationCandidateReport> size="small" rowKey="candidateId" pagination={{ pageSize: 8 }}
        dataSource={autoReport.candidates} columns={candidateColumns} />
      {autoRecommended && <div style={{ marginTop: 8 }}>
        <Typography.Text strong>{text('推荐参数', 'Recommended parameters')}: </Typography.Text>
        {Object.entries(autoRecommended.values).map(([name, value]) => <Tag key={name}>{name}={value}</Tag>)}
      </div>}
      {autoReport.baselineFailedSamples.length > 0 && <Typography.Paragraph type="secondary" style={{ marginTop: 6 }}>
        {text('基线失败样本', 'Baseline failed samples')} {autoReport.baselineFailedSamples.length}：
        {autoReport.baselineFailedSamples.slice(0, 6).map((item) => `${item.itemId}:${item.expectedDisposition}→${item.actualDisposition}`).join(', ')}
      </Typography.Paragraph>}
      <Space style={{ marginTop: 8 }} wrap>
        <Input style={{ width: 210 }} value={adoptJobId} onChange={(event) => onAdoptJobIdChange(event.target.value)}
          placeholder={text('配方 ID（可选，生成新版本）', 'Recipe ID (optional, create new version)')} />
        <Button type="primary" loading={autoRunning}
          disabled={!autoRecommended || autoSession?.status !== 'AwaitingApproval'}
          onClick={onAdopt}>
          {text('采用并载入设计器', 'Adopt and load into designer')}
        </Button>
        <Button danger loading={autoRunning}
          disabled={!(autoSession?.status === 'AwaitingApproval' || autoSession?.status === 'NoUsableCandidate')}
          onClick={onReject}>
          {text('拒绝方案', 'Reject')}
        </Button>
      </Space>
      {autoSession?.decidedAt && <Typography.Paragraph type="secondary" style={{ marginTop: 6 }}>
        {text('决定', 'Decision')}: {autoSession.decidedBy ?? '—'} · {new Date(autoSession.decidedAt).toLocaleString()} {autoSession.decisionNote ?? ''}
      </Typography.Paragraph>}
    </>}
  </Card>;
}
