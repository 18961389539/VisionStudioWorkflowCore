import { Alert, Card, Empty, Progress, Space, Statistic, Table, Tag, Typography } from 'antd';
import type { TableColumnsType } from 'antd';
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
  const ranking = buildRanking(report);
  const timeline = buildTimeline(report);
  const alert = cycleAlert(report);
  const suggestions = report.suggestions ?? [];
  const criticalPath = report.criticalPath ?? [];
  const parallelLevels = report.parallelLevels ?? [];
  const memoryTrend = report.memoryTrend ?? [];

  const rankingColumns: TableColumnsType<PerformanceRankingRow> = [
    {
      title: '节点',
      dataIndex: 'nodeId',
      render: (_: unknown, row: PerformanceRankingRow) => (
        <span>
          <Typography.Text strong>{row.nodeId}</Typography.Text>
          <Typography.Text type="secondary" style={{ marginLeft: 6 }}>{row.nodeType}</Typography.Text>
        </span>
      ),
    },
    { title: '平均耗时', dataIndex: 'avgMs', width: 100, render: (value: number) => formatMs(value) },
    { title: 'P95', dataIndex: 'p95Ms', width: 90, render: (value: number) => formatMs(value) },
    { title: 'P99', dataIndex: 'p99Ms', width: 90, render: (value: number) => formatMs(value) },
    {
      title: '耗时占比',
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
    { title: '热度', dataIndex: 'heatLevel', width: 70, render: (value: number) => <Tag color={value >= 3 ? 'red' : value >= 2 ? 'orange' : 'green'}>L{value}</Tag> },
  ];

  const memoryColumns: TableColumnsType<MemoryTrendView> = [
    { title: '节点', dataIndex: 'nodeId' },
    { title: '平均内存', dataIndex: 'avgMemoryBytes', render: (value: number) => `${(value / 1024).toFixed(1)} KB` },
    { title: '累计内存', dataIndex: 'cumulativeMemoryBytes', render: (value: number) => `${(value / 1024).toFixed(1)} KB` },
  ];

  const comparisonRows = comparison ? buildComparisonRows(comparison) : [];
  const comparisonColumns: TableColumnsType<ComparisonRowView> = [
    { title: '节点', dataIndex: 'nodeId' },
    { title: '修改前', dataIndex: 'beforeAvgMs', render: (value: number) => formatMs(value) },
    { title: '修改后', dataIndex: 'afterAvgMs', render: (value: number) => formatMs(value) },
    {
      title: '变化',
      dataIndex: 'deltaMs',
      render: (value: number, row: ComparisonRowView) => (
        <Tag color={row.direction === 'slower' ? 'red' : row.direction === 'faster' ? 'green' : 'default'}>
          {value > 0 ? '+' : ''}{formatMs(value)}（{row.deltaPct > 0 ? '+' : ''}{row.deltaPct.toFixed(1)}%）
        </Tag>
      ),
    },
  ];

  const timelineTotal = timeline.reduce((sum, segment) => sum + segment.avgMs, 0);

  return (
    <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
      {alert.over && <Alert type="error" showIcon title="节拍超限" description={alert.message} />}

      <div style={{ display: 'flex', gap: 24, flexWrap: 'wrap' }}>
        <Statistic title="节点数" value={report.nodeCount} />
        <Statistic title="平均节拍" value={report.totalAvgMs} precision={2} suffix="ms" />
        <Statistic title="CPU 累计" value={report.totalCpuMs} precision={2} suffix="ms" />
        <Statistic title="GPU 累计" value={report.totalGpuMs} precision={2} suffix="ms" />
        <Statistic title="平均内存" value={report.totalAvgMemoryBytes / 1024} precision={1} suffix="KB" />
      </div>

      <Card size="small" title="节点耗时排行榜（Avg / P95 / P99 / 占比）">
        <Table
          size="small"
          rowKey="nodeId"
          pagination={false}
          columns={rankingColumns}
          dataSource={ranking}
        />
      </Card>

      <Card size="small" title="执行时间轴">
        {timeline.length === 0 ? (
          <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="无执行样本" />
        ) : (
          <>
            <div style={{ display: 'flex', width: '100%', height: 28, borderRadius: 4, overflow: 'hidden' }}>
              {timeline.map((segment) => (
                <div
                  key={segment.nodeId}
                  title={`${segment.nodeId} · ${formatMs(segment.avgMs)}`}
                  style={{
                    width: `${segment.widthPct}%`,
                    background: '#1677ff',
                    color: '#fff',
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
            <Typography.Text type="secondary">总耗时 {formatMs(timelineTotal)}</Typography.Text>
          </>
        )}
      </Card>

      <Card size="small" title="关键路径与并行分支">
        <Space orientation="vertical" size="small" style={{ width: '100%' }}>
          <div>
            <Typography.Text strong>关键路径：</Typography.Text>
            {criticalPath.length === 0
              ? <Typography.Text type="secondary">（未提供工作流结构）</Typography.Text>
              : criticalPath.map((id, index) => (
                <span key={id}>
                  <Tag color="volcano">{id}</Tag>
                  {index < criticalPath.length - 1 ? ' → ' : ''}
                </span>
              ))}
          </div>
          <div>
            <Typography.Text strong>并行层级：</Typography.Text>
            {parallelLevels.length === 0
              ? <Typography.Text type="secondary">（未提供工作流结构）</Typography.Text>
              : parallelLevels.map((level, index) => (
                <Tag key={`level-${index}`} color="blue">L{index}: {level.join('、')}</Tag>
              ))}
          </div>
        </Space>
      </Card>

      <Card size="small" title="内存增长趋势（按执行顺序累计）">
        {memoryTrend.length === 0 ? (
          <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="无内存样本" />
        ) : (
          <Table size="small" rowKey="nodeId" pagination={false} columns={memoryColumns} dataSource={memoryTrend} />
        )}
      </Card>

      <Card size="small" title="优化建议">
        {suggestions.length === 0 ? (
          <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="暂无优化建议" />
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
        <Card size="small" title={`修改前后性能对比（总变化 ${comparison.deltaMs > 0 ? '+' : ''}${comparison.deltaMs.toFixed(2)} ms）`}>
          <Table size="small" rowKey="nodeId" pagination={false} columns={comparisonColumns} dataSource={comparisonRows} />
        </Card>
      )}
    </Space>
  );
}