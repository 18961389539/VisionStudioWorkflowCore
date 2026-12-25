import { useEffect, useMemo, useState } from 'react';
import { Button, Card, Col, Row, Segmented, Select, Space, Statistic, Table, Tag, Typography } from 'antd';
import type { ValidationResultRecord, ValidationRunRecord } from '../../domain/types';
import { apiJsonResult } from '../../services/apiClient';
import { validation } from '../../services/endpoints';
import { computeAbSampleDiff, type AbDiffKind, type AbSampleDiffItem } from './validationUtils';

type Props = {
  open: boolean;
  runs: ValidationRunRecord[];
  baselineRunId?: string;
  candidateRunId?: string;
  onBaselineChange: (runId: string) => void;
  onCandidateChange: (runId: string) => void;
  onOpenTrace?: (runId: string) => void;
  onClosePanel: () => void;
  text: (zh: string, en: string) => string;
};

const diffTagColor: Record<AbDiffKind, string> = {
  regression: 'red',
  fixed: 'green',
  bothWrong: 'orange',
};

export default function ValidationComparisonCard({
  open,
  runs,
  baselineRunId,
  candidateRunId,
  onBaselineChange,
  onCandidateChange,
  onOpenTrace,
  onClosePanel,
  text,
}: Props) {
  const baseline = runs.find((x) => x.runId === baselineRunId)?.summary;
  const candidate = runs.find((x) => x.runId === candidateRunId)?.summary;
  const [baselineResults, setBaselineResults] = useState<ValidationResultRecord[]>([]);
  const [candidateResults, setCandidateResults] = useState<ValidationResultRecord[]>([]);
  const [diffFilter, setDiffFilter] = useState<'all' | AbDiffKind>('all');

  useEffect(() => {
    if (!open || !baselineRunId) { setBaselineResults([]); return; }
    const existing = runs.find((x) => x.runId === baselineRunId)?.results;
    if (existing) { setBaselineResults(existing); return; }
    const controller = new AbortController();
    void apiJsonResult<ValidationRunRecord>(validation.run(baselineRunId), {
      signal: controller.signal,
      errorLabel: text('读取基线运行详情失败', 'Failed to read baseline run details'),
    }).then((result) => {
      if (!controller.signal.aborted && result.ok) setBaselineResults(result.data.results ?? []);
    });
    return () => controller.abort();
  }, [open, baselineRunId, runs, text]);

  useEffect(() => {
    if (!open || !candidateRunId) { setCandidateResults([]); return; }
    const existing = runs.find((x) => x.runId === candidateRunId)?.results;
    if (existing) { setCandidateResults(existing); return; }
    const controller = new AbortController();
    void apiJsonResult<ValidationRunRecord>(validation.run(candidateRunId), {
      signal: controller.signal,
      errorLabel: text('读取候选运行详情失败', 'Failed to read candidate run details'),
    }).then((result) => {
      if (!controller.signal.aborted && result.ok) setCandidateResults(result.data.results ?? []);
    });
    return () => controller.abort();
  }, [open, candidateRunId, runs, text]);

  const diffs = useMemo(
    () => (baselineRunId && candidateRunId ? computeAbSampleDiff(baselineResults, candidateResults) : []),
    [baselineRunId, candidateRunId, baselineResults, candidateResults]
  );
  const filteredDiffs = useMemo(
    () => (diffFilter === 'all' ? diffs : diffs.filter((item) => item.diffKind === diffFilter)),
    [diffs, diffFilter]
  );
  const regressionCount = diffs.filter((x) => x.diffKind === 'regression').length;
  const fixedCount = diffs.filter((x) => x.diffKind === 'fixed').length;

  return (
    <Card size="small" title={text('A/B 验证对比', 'A/B validation comparison')} style={{ marginTop: 12 }}>
      <Space wrap style={{ marginBottom: 10 }}>
        <Select
          style={{ width: 250 }}
          placeholder={text('选择基线运行', 'Select baseline run')}
          value={baselineRunId}
          onChange={onBaselineChange}
          options={runs.filter((x) => x.summary).map((x) => ({
            value: x.runId,
            label: `${x.runId.slice(0, 12)} · ${typeof x.summary?.accuracy === 'number' ? `${(x.summary.accuracy * 100).toFixed(1)}%` : '-'}`,
          }))}
        />
        <Select
          style={{ width: 250 }}
          placeholder={text('选择候选运行', 'Select candidate run')}
          value={candidateRunId}
          onChange={onCandidateChange}
          options={runs.filter((x) => x.summary).map((x) => ({
            value: x.runId,
            label: `${x.runId.slice(0, 12)} · ${typeof x.summary?.accuracy === 'number' ? `${(x.summary.accuracy * 100).toFixed(1)}%` : '-'}`,
          }))}
        />
      </Space>
      {baseline && candidate ? <>
        <Row gutter={8} style={{ marginBottom: 12 }}>
          <Col xs={12} sm={6}><Statistic title={text('准确率变化', 'Accuracy change')} value={typeof candidate.accuracy === 'number' && typeof baseline.accuracy === 'number' ? (candidate.accuracy - baseline.accuracy) * 100 : '-'} precision={typeof candidate.accuracy === 'number' && typeof baseline.accuracy === 'number' ? 1 : undefined} suffix={typeof candidate.accuracy === 'number' && typeof baseline.accuracy === 'number' ? text('百分点', 'pp') : undefined} /></Col>
          <Col xs={12} sm={6}><Statistic title={text('误判为 OK 变化', 'False OK change')} value={candidate.falseOk - baseline.falseOk} /></Col>
          <Col xs={12} sm={6}><Statistic title={text('误判为 NG 变化', 'False NG change')} value={candidate.falseNg - baseline.falseNg} /></Col>
          <Col xs={12} sm={6}><Statistic title={text('耗时 P95 变化', 'P95 duration change')} value={candidate.p95DurationMs - baseline.p95DurationMs} precision={1} suffix={text('毫秒', 'ms')} /></Col>
        </Row>
        <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 8, marginBottom: 8 }}>
          <Typography.Text strong>{text('样本级回归对比', 'Sample-level diff')}</Typography.Text>
          <Segmented
            size="small"
            value={diffFilter}
            onChange={(value) => setDiffFilter(value as typeof diffFilter)}
            options={[
              { label: text(`全部差异 (${diffs.length})`, `All diffs (${diffs.length})`), value: 'all' },
              { label: text(`新增回归 (${regressionCount})`, `Regressions (${regressionCount})`), value: 'regression' },
              { label: text(`已修复 (${fixedCount})`, `Fixed (${fixedCount})`), value: 'fixed' },
              { label: text('均异常', 'Both wrong'), value: 'bothWrong' },
            ]}
          />
        </div>
        <Table<AbSampleDiffItem>
          size="small"
          pagination={{ pageSize: 5 }}
          rowKey="itemId"
          dataSource={filteredDiffs}
          locale={{ emptyText: text('两条运行在所有样本上的正误表现一致', 'Both runs agree on every sample') }}
          columns={[
            {
              title: text('变化', 'Diff'),
              dataIndex: 'diffKind',
              width: 100,
              render: (v: AbDiffKind) => (
                <Tag color={diffTagColor[v]}>
                  {v === 'regression' ? text('新增回归', 'Regression') : v === 'fixed' ? text('已修复', 'Fixed') : text('均异常', 'Both wrong')}
                </Tag>
              ),
            },
            {
              title: text('来源', 'Source'),
              dataIndex: 'sourceRef',
              render: (v: string) => <Typography.Text code>{v.length > 26 ? `${v.slice(0, 23)}…` : v}</Typography.Text>,
            },
            { title: text('基线分类', 'Baseline'), dataIndex: 'baselineClassification', width: 110 },
            { title: text('候选分类', 'Candidate'), dataIndex: 'candidateClassification', width: 110 },
            {
              title: '',
              width: 120,
              render: (_: unknown, row) => {
                const targetRunId = row.candidateReplayRunId ?? (row.sourceKind === 'TRACE' ? row.sourceRef : undefined);
                if (!targetRunId || !onOpenTrace) return <Typography.Text type="secondary">—</Typography.Text>;
                return (
                  <Button size="small" type="link" style={{ padding: 0, height: 'auto' }} onClick={() => { onClosePanel(); onOpenTrace(targetRunId); }}>
                    {text('查看图像与结果', 'View image & result')}
                  </Button>
                );
              },
            },
          ]}
        />
      </> : <Typography.Text type="secondary">{text('请选择两条已完成的验证运行记录，以比较参数集。', 'Select two completed validation runs to compare parameter sets.')}</Typography.Text>}
    </Card>
  );
}
