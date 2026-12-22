import { Alert, Card, Empty, Progress, Space, Statistic, Table, Tag, Typography } from 'antd';
import type { TableColumnsType } from 'antd';
import { useI18n } from '../i18n/provider';
import {
  buildComparisonRows,
  buildRanking,
  buildTimeline,
  cycleAlert,
  formatMs,
  formatPct,
  severityColor,
  type ComparisonRowView,
  type MemoryTrendView,
  type PerformanceComparisonView,
  type PerformanceRankingRow,
  type WorkflowPerformanceReportView,
} from '../domain/workflowPerformanceView';

export interface WorkflowPerformancePanelProps {
  report: WorkflowPerformanceReportView;
  /** 可选：修改前后性能对比。 */
  comparison?: PerformanceComparisonView;
}

/**
 * 工作流性能分析可视化面板（2026-12）：
 * 节拍超限告警 + 汇总指标 + 节点耗时排行榜（Avg/P95/P99/占比）+ 执行时间轴 +
 * 关键路径/并行分支 + 内存增长趋势 + 优化建议 + 修改前后对比。
 * 纯展示组件：接收后端 WorkflowPerformanceAnalyzer 报告与可选对比，不自行取数。
 */
export function WorkflowPerformancePanel({ report, comparison }: WorkflowPerformancePanelProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const ranking = buildRanking(report);
  const timeline = buildTimeline(report);
  const alert = cycleAlert(report);
  const suggestions = report.suggestions ?? [];
  const criticalPath = report.criticalPath ?? [];
  const parallelLevels = report.parallelLevels ?? [];
  const memoryTrend = report.memoryTrend ?? [];

  const rankingColumns: TableColumnsType<PerformanceRankingRow> = [
    {
      title: text('节点', 'Node'),
      dataIndex: 'nodeId',
      render: (_: unknown, row: PerformanceRankingRow) => (
        <span>
          <Typography.Text strong>{row.nodeId}</Typography.Text>
          <Typography.Text type="secondary" style={{ marginLeft: 6 }}>{row.nodeType}</Typography.Text>
        </span>
      ),
    },
    { title: text('平均耗时', 'Avg time'), dataIndex: 'avgMs', width: 100, render: (value: number) => formatMs(value) },
    { title: 'P95', dataIndex: 'p95Ms', width: 90, render: (value: number) => formatMs(value) },
    { title: 'P99', dataIndex: 'p99Ms', width: 90, render: (value: number) => formatMs(value) },
    {
      title: text('耗时占比', 'Share'),
      dataIndex: 'sharePct',
      width: 160,
      render: (value: number, row: PerformanceRankingRow) => (
        <Space size={6}>
          <Progress percent={Math.round(value)} size="small" style={{ width: 80 }} showInfo={false} />
          <span>{formatPct(value)}</span>
          <span style={{ opacity: 0.5 }}>({row.barPct}%)</span>
        </Space>
      ),
    },
    { title: text('热度', 'Heat'), dataIndex: 'heatLevel', width: 70, render: (value: number) => <Tag color={value >= 3 ? 'red' : value >= 2 ? 'orange' : 'green'}>L{value}</Tag> },
  ];

  const memoryColumns: TableColumnsType<MemoryTrendView> = [
    { title: text('节点', 'Node'), dataIndex: 'nodeId' },
    { title: text('平均内存', 'Avg memory'), dataIndex: 'avgMemoryBytes', render: (value: number) => `${(value / 1024).toFixed(1)} KB` },
    { title: text('累计内存', 'Cumulative memory'), dataIndex: 'cumulativeMemoryBytes', render: (value: number) => `${(value / 1024).toFixed(1)} KB` },
  ];

  const comparisonRows = comparison ? buildComparisonRows(comparison) : [];
  const comparisonColumns: TableColumnsType<ComparisonRowView> = [
    { title: text('节点', 'Node'), dataIndex: 'nodeId' },
    { title: text('修改前', 'Before'), dataIndex: 'beforeAvgMs', render: (value: number) => formatMs(value) },
    { title: text('修改后', 'After'), dataIndex: 'afterAvgMs', render: (value: number) => formatMs(value) },
    {
      title: text('变化', 'Delta'),
      dataIndex: 'deltaMs',
      render: (value: number, row: ComparisonRowView) => (
        <Tag color={row.direction === 'slower' ? 'red' : row.direction === 'faster' ? 'green' : 'default'}>
          {value > 0 ? '+' : ''}{formatMs(value)}{text('（', ' (')}{row.deltaPct > 0 ? '+' : ''}{row.deltaPct.toFixed(1)}%{text('）', ')')}
        </Tag>
      ),
    },
  ];

  const timelineTotal = timeline.reduce((sum, segment) => sum + segment.avgMs, 0);

  return (
    <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
      {alert.over && <Alert type="error" showIcon title={text('节拍超限', 'Cycle over target')} description={alert.message} />}

      <div style={{ display: 'flex', gap: 24, flexWrap: 'wrap' }}>
        <Statistic title={text('节点数', 'Nodes')} value={report.nodeCount} />
        <Statistic title={text('平均节拍', 'Average cycle')} value={report.totalAvgMs} precision={2} suffix="ms" />
        <Statistic title={text('CPU 累计', 'CPU total')} value={report.totalCpuMs} precision={2} suffix="ms" />
        <Statistic title={text('GPU 累计', 'GPU total')} value={report.totalGpuMs} precision={2} suffix="ms" />
        <Statistic title={text('平均内存', 'Avg memory')} value={report.totalAvgMemoryBytes / 1024} precision={1} suffix="KB" />
      </div>

      <Card size="small" title={text('节点耗时排行榜（Avg / P95 / P99 / 占比）', 'Node duration ranking (Avg / P95 / P99 / share)')}>
        <Table
          size="small"
          rowKey="nodeId"
          pagination={false}
          columns={rankingColumns}
          dataSource={ranking}
        />
      </Card>

      <Card size="small" title={text('执行时间轴', 'Execution timeline')}>
        {timeline.length === 0 ? (
          <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('无执行样本', 'No execution samples')} />
        ) : (
          <>
            <div style={{ display: 'flex', width: '100%', height: 28, borderRadius: 4, overflow: 'hidden' }}>
              {timeline.map((segment) => (
                <div
                  key={segment.nodeId}
                  title={`${segment.nodeId} · ${formatMs(segment.avgMs)}`}
                  style={{
                    width: `${segment.widthPct}%`,
                    background: 'var(--vs-accent)',
                    color: 'var(--vs-text-on-color)',
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    fontSize: 12,
                    overflow: 'hidden',
                    whiteSpace: 'nowrap',
                  }}
                >
                  {segment.widthPct >= 8 ? segment.nodeId : ''}
                </div>
              ))}
            </div>
            <Typography.Text type="secondary">{text('总耗时', 'Total')} {formatMs(timelineTotal)}</Typography.Text>
          </>
        )}
      </Card>

      <Card size="small" title={text('关键路径与并行分支', 'Critical path and parallel branches')}>
        <Space orientation="vertical" size="small" style={{ width: '100%' }}>
          <div>
            <Typography.Text strong>{text('关键路径：', 'Critical path:')}</Typography.Text>
            {criticalPath.length === 0
              ? <Typography.Text type="secondary">{text('（未提供工作流结构）', '(workflow structure not provided)')}</Typography.Text>
              : criticalPath.map((id, index) => (
                <span key={id}>
                  <Tag color="volcano">{id}</Tag>
                  {index < criticalPath.length - 1 ? ' → ' : ''}
                </span>
              ))}
          </div>
          <div>
            <Typography.Text strong>{text('并行层级：', 'Parallel levels:')}</Typography.Text>
            {parallelLevels.length === 0
              ? <Typography.Text type="secondary">{text('（未提供工作流结构）', '(workflow structure not provided)')}</Typography.Text>
              : parallelLevels.map((level, index) => (
                <Tag key={`level-${index}`} color="blue">L{index}: {level.join(text('、', ', '))}</Tag>
              ))}
          </div>
        </Space>
      </Card>

      <Card size="small" title={text('内存增长趋势（按执行顺序累计）', 'Memory growth (cumulative in execution order)')}>
        {memoryTrend.length === 0 ? (
          <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('无内存样本', 'No memory samples')} />
        ) : (
          <Table size="small" rowKey="nodeId" pagination={false} columns={memoryColumns} dataSource={memoryTrend} />
        )}
      </Card>

      <Card size="small" title={text('优化建议', 'Optimization suggestions')}>
        {suggestions.length === 0 ? (
          <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('暂无优化建议', 'No suggestions yet')} />
        ) : (
          <Space orientation="vertical" size="small" style={{ width: '100%' }}>
            {suggestions.map((suggestion, index) => (
              <div key={`${suggestion.code}-${index}`}>
                <Tag color={severityColor(suggestion.severity)}>{suggestion.severity}</Tag>
                {suggestion.nodeId && <Tag>{suggestion.nodeId}</Tag>}
                <Typography.Text>{suggestion.message}</Typography.Text>
              </div>
            ))}
          </Space>
        )}
      </Card>

      {comparison && (
        <Card size="small" title={text(`修改前后性能对比（总变化 ${comparison.deltaMs > 0 ? '+' : ''}${comparison.deltaMs.toFixed(2)} ms）`,
          `Before/after performance comparison (total delta ${comparison.deltaMs > 0 ? '+' : ''}${comparison.deltaMs.toFixed(2)} ms)`)}>
          <Table size="small" rowKey="nodeId" pagination={false} columns={comparisonColumns} dataSource={comparisonRows} />
        </Card>
      )}
    </Space>
  );
}