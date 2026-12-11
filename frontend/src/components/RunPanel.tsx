import { memo, useMemo, useState } from 'react';
import { Alert, Button, Empty, Segmented, Table, Tag, Typography } from 'antd';
import type { NodeRunReport, RunResult } from '../domain/types';
import ExecutionStatus from './ExecutionStatus';
import RunComparisonSummary from './RunComparisonSummary';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { summarizeScalars } from '../domain/summaryText';

type Props = {
  result?: RunResult;
  /** 画布节点 id → 显示名称，用于把运行结果对应回具体节点 */
  nodeLabels?: Record<string, string>;
  onSelectNode?: (nodeId: string) => void;
  /** 画布 payload 与提交时不一致：结果对应提交时的流程版本，提醒用户别把旧结果当成新参数的验证 */
  stale?: boolean;
  /** 嵌入底部标签页时隐藏自带面板标题（外层已有 Tab 名） */
  embedded?: boolean;
};

type FilterMode = 'all' | 'failed' | 'warmup';
type SortMode = 'sequence' | 'duration';

const INLINE_SCALARS = 3;

/** 摘要单元格：标量压成一行（规则见 summaryText），完整 JSON 放在可展开的详情里 */
function SummaryCell({ summary, typeKey }: { summary?: Record<string, unknown>; typeKey?: string }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [expanded, setExpanded] = useState(false);
  const entries = Object.entries(summary ?? {});
  // 与节点 footer 同一套“主结果字段”排序（measure.blob 先出面积，而不是 x/y）
  const line = summarizeScalars(summary, INLINE_SCALARS, undefined, typeKey) || '—';
  return (
    <div className="run-summary">
      <div className="run-summary-line" title={line}>{line}</div>
      {entries.length > 0 && (
        <button type="button" className="text-button" onClick={() => setExpanded((current) => !current)}>
          {expanded ? text('收起详情', 'Hide details') : text(`展开详情（${entries.length}）`, `Show details (${entries.length})`)}
        </button>
      )}
      {expanded && <pre className="debug-json run-summary-json">{JSON.stringify(summary ?? {}, null, 2)}</pre>}
    </div>
  );
}

function RunPanel({ result, nodeLabels = {}, onSelectNode, stale = false, embedded = false }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  if (!result) {
    return (
      <div className="run-panel">
        {!embedded && <div className="panel-title">{text('运行 / 调试结果', 'Run / Debug Results')}</div>}
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('点击“运行”“运行节点”或“调试”来执行工作流', 'Click “Run”, “Run node”, or “Debug” to execute the workflow')} />
      </div>
    );
  }
  return <RunPanelContent result={result} nodeLabels={nodeLabels} onSelectNode={onSelectNode} stale={stale} embedded={embedded} />;
}

type ReportRow = NodeRunReport & { key: string };

function RunPanelContent({ result, nodeLabels = {}, onSelectNode, stale = false, embedded = false }: Props & { result: RunResult }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [filter, setFilter] = useState<FilterMode>('all');
  const [sort, setSort] = useState<SortMode>('sequence');
  const [comparisonOpen, setComparisonOpen] = useState(false);

  const isPaused = result.debugState === 'Breakpoint' || (result.debugState === 'Stopped' && !result.success);
  const decisions = result.controlFlowDecisions ?? [];
  const nameOf = (nodeId: string) => nodeLabels[nodeId] ?? nodeId;
  const executionStateLabel = result.debugState === 'Stopped' && result.success
    ? text(`目标节点已执行${result.haltNodeId ? ` · ${nameOf(result.haltNodeId)}` : ''}`, `Target node executed${result.haltNodeId ? ` · ${nameOf(result.haltNodeId)}` : ''}`)
    : localizeStatus(result.debugState ?? 'Complete');

  // 失败节点与最早执行的失败节点：运行完成后先回答“判定、耗时、哪个节点失败”，一键定位无需先筛再点
  const failedCount = useMemo(() => result.nodeReports.filter((row) => !row.success).length, [result]);
  const firstFailed = useMemo(() => result.nodeReports.reduce<NodeRunReport | undefined>((best, row) => {
    if (row.success) return best;
    if (!best || (row.executionSequence ?? Number.MAX_SAFE_INTEGER) < (best.executionSequence ?? Number.MAX_SAFE_INTEGER)) return row;
    return best;
  }, undefined), [result]);

  // 筛选 + 排序（耗时降序时以执行序号做稳定次键）
  const rows = useMemo<ReportRow[]>(() => {
    let list: ReportRow[] = result.nodeReports.map((report, index) => ({ ...report, key: `${report.nodeId}-${index}` }));
    if (filter === 'failed') list = list.filter((row) => !row.success);
    if (filter === 'warmup') list = list.filter((row) => row.phase === 'Warmup');
    return [...list].sort(sort === 'duration'
      ? (a, b) => b.durationMs - a.durationMs || (a.executionSequence ?? 0) - (b.executionSequence ?? 0)
      : (a, b) => (a.executionSequence ?? 0) - (b.executionSequence ?? 0));
  }, [filter, result, sort]);

  // 最慢节点（在当前筛选内计算，让筛选后的“最慢”始终可见）
  const slowest = useMemo<ReportRow | undefined>(() => {
    if (rows.length === 0) return undefined;
    return rows.reduce((current, row) => (row.durationMs > current.durationMs ? row : current), rows[0]);
  }, [rows]);

  // 执行时间线：基于既有 startOffsetMs/endOffsetMs；比例尺用全部报告（筛选不改变刻度，便于对比）
  const timeline = useMemo(() => {
    const total = result.nodeReports.reduce((max, report) => Math.max(max, report.endOffsetMs ?? 0), 0);
    if (total <= 0) return undefined;
    const bars = rows
      .filter((row) => (row.endOffsetMs ?? 0) > 0)
      .map((row) => {
        const start = Math.max(0, row.startOffsetMs ?? 0);
        const end = Math.max(start, row.endOffsetMs ?? start);
        return { key: row.key, nodeId: row.nodeId, start, span: Math.max(end - start, 0), phase: row.phase, success: row.success, durationMs: row.durationMs };
      });
    return bars.length > 0 ? { total, bars } : undefined;
  }, [result, rows]);

  return (
    <div className="run-panel">
      {!embedded && <div className="panel-title">{text('运行 / 调试结果', 'Run / Debug Results')}</div>}
      <Alert
        type={!result.success || result.qualityDisposition === 'NG' ? 'error' : (isPaused ? 'info' : 'success')}
        showIcon
        title={
          <span>
            {result.success
              ? `${executionStateLabel} · ${result.qualityDisposition ? localizeStatus(result.qualityDisposition) : text('执行成功', 'passed')} · ${result.totalDurationMs.toFixed(2)} ${text('毫秒', 'ms')}`
              : `${text('执行失败', 'Failed')} · ${result.totalDurationMs.toFixed(2)} ${text('毫秒', 'ms')}`}
            <span className="run-outcome-count"> · {result.nodeReports.length}{text(' 次节点执行', ' node runs')} · {failedCount}{text(' 次失败', ' failed')}</span>
            {stale && (
              <Tag color="gold" style={{ marginInlineStart: 8 }} title={text('流程内容已变化，或结果未关联当前文档快照；下方状态与摘要不能作为当前参数的运行验证', 'The workflow changed, or this result is not tied to the current document snapshot; the status and summary below do not verify the current parameters')}>
                {text('当前流程尚未验证 · 上次结果', 'Not yet verified · Previous result')}
              </Tag>
            )}
          </span>
        }
        description={result.error ?? result.haltReason ?? (result.qualityDisposition ? text(`检测判定：${localizeStatus(result.qualityDisposition)}`, `Inspection verdict: ${localizeStatus(result.qualityDisposition)}`) : undefined)}
        action={firstFailed && onSelectNode ? (
          <Button
            size="small"
            danger
            onClick={() => onSelectNode(firstFailed.nodeId)}
            title={failedCount > 1 ? text(`共 ${failedCount} 个失败节点，定位最早执行的：${nameOf(firstFailed.nodeId)}`, `${failedCount} nodes failed; jumping to the earliest one: ${nameOf(firstFailed.nodeId)}`) : undefined}
          >
            {text('定位首个失败节点', 'Go to first failed node')}
          </Button>
        ) : undefined}
      />
      {decisions.length > 0 && (
        <div className="control-decisions">
          {decisions.map((decision) => (
            <Tag key={decision.nodeId}>
              {nameOf(decision.nodeId)}: {decision.selectedBranch ?? decision.activeBranches.join(' + ')}
            </Tag>
          ))}
        </div>
      )}

      <div className="run-toolbar">
        <Segmented
          size="small"
          value={filter}
          onChange={(value) => setFilter(value as FilterMode)}
          options={[
            { label: text('全部', 'All'), value: 'all' },
            { label: text('仅失败', 'Failed only'), value: 'failed' },
            { label: text('仅预热', 'Warmup only'), value: 'warmup' }
          ]}
        />
        <span className="run-toolbar-label">{text('排序', 'Sort')}</span>
        <Segmented
          size="small"
          value={sort}
          onChange={(value) => setSort(value as SortMode)}
          options={[
            { label: text('执行顺序', 'Execution order'), value: 'sequence' },
            { label: text('耗时降序', 'Slowest first'), value: 'duration' }
          ]}
        />
        {slowest && (
          <Tag color="gold" title={text('当前筛选内耗时最长的节点', 'Slowest node within the current filter')}>
            {text('最慢', 'Slowest')} · {nameOf(slowest.nodeId)} · {slowest.durationMs.toFixed(2)} {text('毫秒', 'ms')}
          </Tag>
        )}
        <Button size="small" type={comparisonOpen ? 'primary' : 'default'} aria-expanded={comparisonOpen}
          title={text('自动选取最近的合格运行作为基线，对比耗时与节点变化', 'Compare against the latest passing run automatically')}
          onClick={() => setComparisonOpen((value) => !value)}>
          {comparisonOpen ? text('收起基线对比', 'Hide baseline') : text('对比基线', 'Compare baseline')}
        </Button>
        <span className="run-toolbar-spacer" />
        <Typography.Text type="secondary" className="run-toolbar-hint">
          {text('共', 'Showing')} {result.nodeReports.length} {text('条报告，当前筛选', 'reports, filtered to')} {rows.length} {text('条', 'rows')}
        </Typography.Text>
      </div>

      {comparisonOpen && <RunComparisonSummary key={result.runId} runId={result.runId} />}

      {/* 少于四个节点时甘特没有洞察价值（表格里已有耗时列），却要占掉 87px 把表格挤出视口 */}
      {timeline && timeline.bars.length > 3 && (
        <div className="run-result-timeline">
          <div className="run-result-timeline-caption">
            {text('执行时间线（刻度 0 –', 'Execution timeline (scale 0 –')} {timeline.total.toFixed(1)} {text('毫秒 · 金色描边为最慢节点 · 条带重叠表示并行执行；点击定位节点）', 'ms · gold outline marks the slowest node · overlapping bars ran in parallel; click to locate the node)')}
          </div>
          {timeline.bars.map((bar) => (
            <div
              key={bar.key}
              className="timeline-row"
              onClick={() => onSelectNode?.(bar.nodeId)}
              title={`${nameOf(bar.nodeId)} · ${text('开始', 'start')} ${bar.start.toFixed(1)} ${text('毫秒 · 耗时', 'ms · duration')} ${bar.durationMs.toFixed(2)} ${text('毫秒（点击定位到画布）', 'ms (click to locate on the canvas)')}`}
            >
              <span className={`timeline-label${bar.key === slowest?.key ? ' slowest' : ''}`}>
                {nameOf(bar.nodeId)}{bar.key === slowest?.key ? text('（最慢）', ' (slowest)') : ''}
              </span>
              <div className="timeline-track">
                <div
                  className={`timeline-bar ${bar.success ? (bar.phase === 'Warmup' ? 'bar-warmup' : 'bar-ok') : 'bar-error'}${bar.key === slowest?.key ? ' bar-slowest' : ''}`}
                  style={{ left: `${(bar.start / timeline.total) * 100}%`, width: `${Math.max((bar.span / timeline.total) * 100, 0.4)}%` }}
                />
              </div>
              <span className="timeline-duration">{bar.durationMs.toFixed(2)} {text('毫秒', 'ms')}</span>
            </div>
          ))}
        </div>
      )}

      {rows.length === 0 ? (
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('当前筛选没有匹配的节点', 'No nodes match the current filter')} />
      ) : (
        <Table
          size="small"
          // 性能（2026-10-26）：大流程一次运行可能上百条节点报告，此前 pagination={false}
          // 会把这些行全渲染进底部结果区；分页后每页 50 行，单页时不显示分页条。
          pagination={{ pageSize: 50, hideOnSinglePage: true, showSizeChanger: false, showTotal: (total) => text(`共 ${total} 条`, `Total ${total}`) }}
          scroll={{ y: 320 }}
          rowKey="key"
          dataSource={rows}
          rowClassName={(record) => `${record.success ? '' : 'run-row-failed'}${record.key === slowest?.key ? ' run-row-slowest' : ''}`}
          onRow={(record) => ({
            onClick: () => onSelectNode?.(record.nodeId),
            title: `${nameOf(record.nodeId)} · ${record.nodeId}${text('（点击定位到画布）', ' (click to locate on the canvas)')}`
          })}
          columns={[
            { title: text('阶段', 'Phase'), dataIndex: 'phase', width: 76, render: (v: string) => <Tag>{v === 'Warmup' ? text('预热', 'Warmup') : text('运行', 'Run')}</Tag> },
            {
              title: text('节点', 'Node'),
              dataIndex: 'nodeId',
              width: 200,
              render: (nodeId: string, record) => (
                <div className="run-node-cell">
                  <span className="run-node-name">{nameOf(nodeId)}</span>
                  <Typography.Text type="secondary" className="run-node-type">{record.nodeType}</Typography.Text>
                </div>
              )
            },
            {
              title: text('状态', 'Status'),
              dataIndex: 'success',
              width: 100,
              render: (success: boolean, record) => (
                <Tag color={success ? (record.phase === 'Warmup' ? 'blue' : 'green') : 'red'} title={record.error ?? undefined}>
                  <ExecutionStatus status={success ? (record.phase === 'Warmup' ? 'warmup' : 'ok') : 'error'} />
                </Tag>
              )
            },
            { title: text('开始', 'Start'), dataIndex: 'startOffsetMs', width: 88, render: (v?: number) => (v === undefined ? '—' : `${v.toFixed(1)} ${text('毫秒', 'ms')}`) },
            {
              title: text('耗时', 'Duration'),
              dataIndex: 'durationMs',
              width: 128,
              render: (v: number, record) => (
                <span>
                  {v.toFixed(2)} {text('毫秒', 'ms')}
                  {record.key === slowest?.key && <Tag color="gold" style={{ marginLeft: 6 }}>{text('最慢', 'Slowest')}</Tag>}
                </span>
              )
            },
            ...(failedCount > 0 ? [{
              title: text('失败详情', 'Failure details'),
              dataIndex: 'error',
              width: 240,
              render: (_: string | null | undefined, record: ReportRow) => record.success
                ? '—'
                : <Typography.Text type="danger" ellipsis={{ tooltip: record.error ?? text('未提供错误详情', 'No error details') }}>
                  {record.error ?? text('未提供错误详情', 'No error details')}
                </Typography.Text>
            }] : []),
            {
              title: text('摘要', 'Summary'),
              dataIndex: 'summary',
              render: (summary: Record<string, unknown>, record) => <SummaryCell summary={summary} typeKey={record.nodeType} />
            }
          ]}
        />
      )}
    </div>
  );
}

/** 拖拽/选中节点等画布高频更新不应重渲染整张结果表：props 稳定时直接跳过（2026-10-26）。 */
export default memo(RunPanel);
