/**
 * 运行结果区的基线对比（2026-12-11）。
 *
 * 复用追溯的 compare 能力，但只回答调参后最常问的三件事：总耗时变化、哪些节点变了、
 * 有没有性能下降。故障特征分析与回放入口仍留在追溯面板，不在这里重复。
 */
import { useCallback, useEffect, useMemo, useState } from 'react';
import { Alert, Button, Spin, Statistic, Table, Tag, Typography } from 'antd';
import type { RunTraceComparison, TraceNodeDelta } from '../domain/types';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { apiJson } from '../services/apiClient';
import { traces } from '../services/endpoints';

const statusColor: Record<string, string> = {
  Same: 'green',
  Added: 'blue',
  Missing: 'default',
  TypeChanged: 'purple',
  StatusChanged: 'red',
  OutputChanged: 'orange',
  PerformanceRegression: 'volcano'
};

export default function RunComparisonSummary({ runId }: { runId: string }) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [comparison, setComparison] = useState<RunTraceComparison>();
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string>();
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setError(undefined);
    void apiJson<RunTraceComparison>(traces.compare(runId), {
      signal: controller.signal,
      errorLabel: text('对比基线失败', 'Baseline comparison failed')
    }).then((data) => {
      if (!controller.signal.aborted) setComparison(data);
    }).catch((reason) => {
      if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : text('对比基线失败', 'Baseline comparison failed'));
    }).finally(() => {
      if (!controller.signal.aborted) setLoading(false);
    });
    return () => controller.abort();
  }, [runId, attempt, text]);

  const changedNodes = useMemo(
    () => (comparison?.nodes ?? []).filter((node) => node.status !== 'Same' || node.performanceStatus === 'Slow' || node.performanceStatus === 'VerySlow'),
    [comparison]
  );

  if (loading) return <div className="trace-analysis-loading"><Spin size="small" />{text('正在查找合格基线并对比…', 'Finding a passing baseline…')}</div>;
  if (error) return <Alert type="error" showIcon title={text('基线对比不可用', 'Baseline comparison unavailable')}
    description={error} action={<Button size="small" onClick={() => setAttempt((value) => value + 1)}>{text('重试', 'Retry')}</Button>} />;
  if (!comparison) return null;
  if (!comparison.baselineAvailable) return <Alert type="info" showIcon
    title={text('还没有可对比的合格基线', 'No passing baseline yet')}
    description={text('同一工作流、来源和作业版本至少需要一条更早完成且判定合格的运行记录。先完成一次合格运行，再回来对比。',
      'The same workflow, source and job version need an earlier completed passing run. Finish one passing run, then compare again.')} />;

  return <section className="trace-analysis" aria-label={text('运行基线对比', 'Run baseline comparison')}>
    <div className="trace-analysis-heading">
      <div>
        <Typography.Text strong>{text('与合格基线对比', 'Compared with a passing baseline')}</Typography.Text>
        <div>{text('自动选择最近的合格基线；绿色为无变化节点', 'Latest passing baseline selected automatically; green means unchanged')}</div>
      </div>
      <Tag color="blue">{text('基线', 'Baseline')} {comparison.baselineRunId?.slice(0, 8) ?? '—'}</Tag>
    </div>
    <div className="trace-analysis-stats">
      <Statistic title={text('基线耗时', 'Baseline duration')} value={comparison.baselineDurationMs ?? 0} precision={1} suffix={text('毫秒', 'ms')} />
      <Statistic title={text('当前耗时', 'Current duration')} value={comparison.currentDurationMs} precision={1} suffix={text('毫秒', 'ms')} />
      <Statistic title={text('耗时变化', 'Duration change')} value={comparison.durationDeltaMs ?? 0} precision={1} suffix={text('毫秒', 'ms')}
        styles={(comparison.durationDeltaMs ?? 0) > 0 ? { content: { color: 'var(--vs-text-brand)' } } : undefined} />
      <Statistic title={text('变更节点', 'Changed nodes')} value={comparison.changedNodeCount} />
      <Statistic title={text('性能下降节点', 'Slower nodes')} value={comparison.performanceRegressionNodeCount} />
    </div>
    {comparison.workflowHashChanged && <Alert type="warning" showIcon title={text('当前工作流与基线版本不同，节点差异包含结构变化',
      'The workflow differs from the baseline; node differences include structural changes')} />}
    <Table
      size="small"
      pagination={false}
      rowKey={(row) => row.nodeId}
      dataSource={changedNodes.length ? changedNodes : comparison.nodes.slice(0, 5)}
      locale={{ emptyText: text('节点结果与基线一致', 'Node results match the baseline') }}
      columns={[
        { title: text('节点', 'Node'), dataIndex: 'nodeType', width: 160, render: (value: string, row: TraceNodeDelta) => <span title={row.nodeId}>{value}</span> },
        { title: text('基线', 'Baseline'), dataIndex: 'baselineDurationMs', width: 90, render: (value?: number | null) => value == null ? '—' : `${value.toFixed(2)}` },
        { title: text('当前', 'Current'), dataIndex: 'currentDurationMs', width: 90, render: (value?: number | null) => value == null ? '—' : `${value.toFixed(2)}` },
        { title: 'Δ', dataIndex: 'durationDeltaMs', width: 80, render: (value?: number | null) => value == null ? '—' : `${value >= 0 ? '+' : ''}${value.toFixed(2)}` },
        { title: '×', dataIndex: 'durationRatio', width: 64, render: (value?: number | null) => value == null ? '—' : `${value.toFixed(2)}×` },
        { title: text('变更字段', 'Changed fields'), dataIndex: 'summaryChangedKeys', render: (value: string[]) => value.length ? value.slice(0, 3).join('、') : '—' },
        { title: text('性能', 'Performance'), dataIndex: 'performanceStatus', width: 86, render: (value: string) => <Tag color={value === 'VerySlow' ? 'red' : value === 'Slow' ? 'orange' : value === 'Normal' ? 'green' : 'default'}>{localizeStatus(value)}</Tag> },
        { title: text('差异', 'Difference'), dataIndex: 'status', width: 112, render: (value: string) => <Tag color={statusColor[value] ?? 'default'}>{localizeStatus(value)}</Tag> }
      ]}
    />
  </section>;
}
