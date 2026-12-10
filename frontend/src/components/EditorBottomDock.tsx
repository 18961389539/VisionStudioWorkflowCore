/**
 * 编辑器底部停靠区（App.tsx `Editor`）：结果区高度手柄 + 统一标签页
 * （运行结果 / 校验问题 / 运行观测，折叠态标签条保留为展开入口）。
 * 从 App.tsx 拆出（巨型组件拆分，2026-10-23）；纯展示组件，JSX 与原实现逐行一致。
 */
import { Button, Checkbox, Empty, Segmented, Tag } from 'antd';
import { memo, useMemo, useState } from 'react';
import SplitHandle from './SplitHandle';
import RunPanel from './RunPanel';
import RunObservabilityPanel from './RunObservabilityPanel';
import { LAYOUT_LIMITS, type LayoutState } from '../editor/layout';
import type { WorkflowIssue } from '../domain/validation';
import type { BottomTab } from '../hooks/useRunController';
import type { RunResult } from '../domain/types';
import { useI18n } from '../i18n/provider';

type EditorBottomDockProps = {
  layout: LayoutState;
  updateLayout: (patch: Partial<LayoutState>) => void;
  bottomMax: number;
  /** 当前布局预设下的默认底部高度（复位用） */
  presetBottom: number;
  shownBottomBase: number;
  bottomTab: BottomTab;
  onBottomTabChange: (tab: BottomTab) => void;
  /** 拖动手柄时的实时高度预览（写外壳 CSS 变量） */
  onPreviewHeight: (value: number) => void;
  validationIssues: WorkflowIssue[];
  locateIssue: (issue: WorkflowIssue) => void;
  /** 白名单修复动作（当前仅重复数据源）：修复前可定位，修复后可撤销。 */
  repairIssue?: (issue: WorkflowIssue) => void;
  result?: RunResult;
  resultStale: boolean;
  focusNode: (nodeId: string) => void;
  /** 打开追溯并定位到这次运行（失败排查的下一站，2026-10-25） */
  onOpenTrace?: (runId: string) => void;
  nodeLabels: Record<string, string>;
  nodeTypeLabels: Record<string, string>;
};

/**
 * 纯展示：props 全部来自编辑器外壳且已稳定化（布局字段、graph 回调、memo 过的标签映射、
 * 稳定的空校验问题数组）。加 memo 后拖拽画布时不再跟着重建整块结果区。
 */
export default memo(function EditorBottomDock({
  layout, updateLayout, bottomMax, presetBottom, shownBottomBase,
  bottomTab, onBottomTabChange, onPreviewHeight, validationIssues, locateIssue, repairIssue,
  result, resultStale, focusNode, onOpenTrace, nodeLabels, nodeTypeLabels
}: EditorBottomDockProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [issueFilter, setIssueFilter] = useState<'all' | 'errors'>('all');
  const [groupByNode, setGroupByNode] = useState(false);
  const [activeIssueId, setActiveIssueId] = useState<string>();
  const errorCount = validationIssues.filter((issue) => issue.severity === 'error').length;
  const filteredIssues = useMemo(
    () => issueFilter === 'errors' ? validationIssues.filter((issue) => issue.severity === 'error') : validationIssues,
    [validationIssues, issueFilter]
  );
  const locatableIssues = useMemo(
    () => filteredIssues.filter((issue) => Boolean(issue.nodeId || issue.edgeId)),
    [filteredIssues]
  );
  const activeIndex = activeIssueId ? locatableIssues.findIndex((issue) => issue.id === activeIssueId) : -1;
  const focusIssue = (issue: WorkflowIssue) => {
    setActiveIssueId(issue.id);
    locateIssue(issue);
  };
  const nextIssue = () => {
    if (locatableIssues.length === 0) return;
    focusIssue(locatableIssues[(activeIndex + 1) % locatableIssues.length]);
  };
  const groupedIssues = useMemo(() => {
    if (!groupByNode) return [];
    const groups = new Map<string, WorkflowIssue[]>();
    for (const issue of filteredIssues) {
      const key = issue.nodeId ?? '__unlinked__';
      const list = groups.get(key);
      if (list) list.push(issue); else groups.set(key, [issue]);
    }
    return [...groups.entries()];
  }, [filteredIssues, groupByNode]);

  const issueGuidance = (issue: WorkflowIssue) => {
    if (issue.port) return text('从上游输出拖线接到该输入；每个数据输入只保留 1 条线。', 'Drag from an upstream output to this input; keep exactly one data edge.');
    if (issue.parameter) return text('按提示修改该参数，再点「校验」复核。', 'Fix the parameter as prompted, then validate again.');
    if (issue.edgeId) return text('检查连线两端和端口类型，删除或重连后复核。', 'Check both ends and port types; delete or reconnect, then validate.');
    if (issue.nodeId) return text('检查节点类型、插件和端口，修复后重新校验。', 'Check node type, plugin and ports, then validate again.');
    return text('该问题无法自动定位，请按描述人工排查。', 'This issue cannot be located automatically; inspect manually.');
  };
  const issueAction = (issue: WorkflowIssue) => issue.port
    ? text('定位到输入端口', 'Locate input port')
    : issue.parameter ? text('定位到参数', 'Locate parameter')
      : issue.edgeId ? text('定位到连线', 'Locate edge') : text('定位到节点', 'Locate node');
  const renderIssue = (issue: WorkflowIssue) => {
    const locatable = Boolean(issue.nodeId || issue.edgeId);
    const warning = issue.severity === 'warning';
    const active = activeIssueId === issue.id;
    const location = issue.edgeId
      ? `${text('连线', 'Edge')} ${issue.edgeId}`
      : issue.nodeId ? `${text('节点', 'Node')} ${nodeLabels[issue.nodeId] ?? issue.nodeId}` : '';
    return <div
      key={issue.id}
      role={locatable ? 'button' : undefined}
      tabIndex={locatable ? 0 : undefined}
      aria-current={active ? 'true' : undefined}
      onClick={() => { if (locatable) focusIssue(issue); }}
      onKeyDown={(event) => {
        if (locatable && (event.key === 'Enter' || event.key === ' ')) { event.preventDefault(); focusIssue(issue); }
      }}
      title={locatable ? text('点击定位到节点/连线', 'Click to locate the node or edge') : text('该问题无法自动定位，请根据描述排查', 'This issue cannot be located automatically; use the description')}
      style={{
        display: 'flex', gap: 6, alignItems: 'flex-start', padding: '4px 6px', borderRadius: 6,
        cursor: locatable ? 'pointer' : 'default', fontSize: 12, lineHeight: 1.55,
        background: active ? 'var(--vs-accent-soft)' : undefined,
        boxShadow: active ? 'inset 2px 0 0 var(--vs-accent)' : undefined
      }}
    >
      <Tag color={warning ? 'gold' : issue.source === 'server' ? 'red' : 'orange'} style={{ marginInlineEnd: 0, flexShrink: 0 }}>
        {warning ? text('提示', 'Warning') : issue.source === 'server' ? text('编译器', 'Compiler') : text('预检', 'Precheck')}
      </Tag>
      <span>
        {issue.message}
        {locatable && <small style={{ color: 'var(--vs-text-4)' }}>（{location}）</small>}
        {locatable && <span className="issue-guidance">
          {issueGuidance(issue)} <strong>{issueAction(issue)}</strong>
          {repairIssue && issue.id.startsWith('port-dup-') && <Button size="small" type="link" style={{ padding: 0, height: 'auto', marginLeft: 6 }}
            onClick={(event) => { event.stopPropagation(); repairIssue(issue); }}>
            {text('删除多余连线', 'Remove extra edge')}
          </Button>}
        </span>}
      </span>
    </div>;
  };
  return (
    <>
      <SplitHandle
        axis="y"
        label="调整结果区高度"
        value={shownBottomBase}
        min={LAYOUT_LIMITS.bottom.min}
        max={bottomMax}
        invert
        collapsed={layout.bottomCollapsed}
        collapseGlyph="⌄"
        expandGlyph="⌃"
        maximize={{
          active: layout.bottomMaximized,
          title: layout.bottomMaximized ? '还原结果区高度' : '最大化结果区',
          onToggle: () => updateLayout({ bottomMaximized: !layout.bottomMaximized, bottomCollapsed: false })
        }}
        preview={(value) => onPreviewHeight(value)}
        commit={(value) => updateLayout({ bottom: value, bottomSizing: 'manual', bottomMaximized: false, bottomCollapsed: false, preset: 'custom' })}
        reset={() => updateLayout({ bottom: presetBottom, bottomSizing: 'auto', bottomMaximized: false, bottomCollapsed: false })}
        onToggleCollapse={() => updateLayout({ bottomCollapsed: !layout.bottomCollapsed })}
      />

      <footer className={`bottom-panel${layout.bottomCollapsed ? ' collapsed' : ''}`}>
        {/* 底部统一标签页：运行结果 / 校验问题（带数量）/ 运行观测；布局切换已移至画布右上角（P1）。
            折叠态（P1）：标签条保留为展开入口——点击任一标签即展开对应页签 */}
        <div className="bottom-tabs-bar">
          {/* 折叠态点击即展开：Segmented 点击“已选中项”不触发 onChange，必须由外层点击区域兜底 */}
          <span className="bottom-tabs-expand" title={layout.bottomCollapsed ? '展开结果区' : undefined}
            onClick={() => { if (layout.bottomCollapsed) updateLayout({ bottomCollapsed: false }); }}>
            <Segmented
              size="small"
              value={bottomTab}
              onChange={(value) => {
                onBottomTabChange(value as typeof bottomTab);
                if (layout.bottomCollapsed) updateLayout({ bottomCollapsed: false });
              }}
              options={[
                { label: text('运行结果', 'Results'), value: 'result' },
                { label: `${text('校验问题', 'Issues')}${validationIssues.length > 0 ? ` · ${validationIssues.length}` : ''}`, value: 'issues' },
                { label: text('运行观测', 'Observability'), value: 'observability' }
              ]}
            />
          </span>
          {result && !result.success && <Button size="small" danger onClick={() => {
            onBottomTabChange('result');
            updateLayout({ bottomCollapsed: false, bottomMaximized: false });
            const failed = result.nodeReports.find((report) => !report.success);
            if (failed) focusNode(failed.nodeId);
          }}>{resultStale ? text('查看上次错误', 'View last error') : text('查看运行错误', 'View run error')}{result.nodeReports.some((report) => !report.success) ? ` · ${result.nodeReports.filter((report) => !report.success).length}` : ''}</Button>}
          {result && onOpenTrace && <Button size="small" type="link" title={text('在追溯中打开这次运行：失败帧、节点时间线、诊断与调查', 'Open this run in Traceability')}
            onClick={() => onOpenTrace(result.runId)}>{text('在追溯中打开', 'Open in Trace')}</Button>}
          {layout.bottomCollapsed && <span className="bottom-collapsed-hint">{text('点击标签展开结果区', 'Click tab to expand')}</span>}
        </div>
        {!layout.bottomCollapsed && bottomTab === 'result' && (
          <RunPanel result={result} nodeLabels={nodeLabels} onSelectNode={focusNode} stale={resultStale} embedded />
        )}
        {!layout.bottomCollapsed && bottomTab === 'issues' && (
          validationIssues.length === 0 ? (
            <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('点击顶部“校验”检查流程；发现的问题将显示在这里，点击可定位到画布', 'Click "Validate" above to check the workflow; issues will appear here')} />
          ) : (
            <div className="bottom-issues">
              <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap', padding: '4px 6px', marginBottom: 4, borderBottom: '1px solid var(--vs-border-subtle)' }}>
                <Segmented size="small" value={issueFilter} onChange={(value) => setIssueFilter(value as 'all' | 'errors')}
                  options={[
                    { label: text('全部', 'All'), value: 'all' },
                    { label: `${text('仅错误', 'Errors')}${errorCount > 0 ? ` · ${errorCount}` : ''}`, value: 'errors' }
                  ]} />
                <Checkbox checked={groupByNode} onChange={(event) => setGroupByNode(event.target.checked)}>
                  {text('按节点分组', 'Group by node')}
                </Checkbox>
                <Button size="small" disabled={locatableIssues.length === 0} onClick={nextIssue}>
                  {text('下一条问题', 'Next issue')}
                </Button>
                {activeIndex >= 0 && <span style={{ fontSize: 11, color: 'var(--vs-text-4)' }}>{activeIndex + 1}/{locatableIssues.length}</span>}
              </div>
              {filteredIssues.length === 0 ? (
                <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('当前筛选下没有问题', 'No issues match this filter')} />
              ) : groupByNode ? (
                groupedIssues.map(([key, issues]) => <div key={key}>
                  <div style={{ display: 'flex', alignItems: 'center', gap: 6, padding: '6px 6px 2px', fontSize: 11, fontWeight: 600, color: 'var(--vs-text-3)' }}>
                    {key === '__unlinked__' ? text('未关联节点', 'Unlinked') : `${text('节点', 'Node')} · ${nodeLabels[key] ?? key}`}
                    <span style={{ fontWeight: 400, color: 'var(--vs-text-4)' }}>{issues.length}</span>
                  </div>
                  {issues.map(renderIssue)}
                </div>)
              ) : filteredIssues.map(renderIssue)}
            </div>
          )
        )}
        {!layout.bottomCollapsed && bottomTab === 'observability' && <RunObservabilityPanel runId={result?.runId} nodeLabels={nodeLabels} nodeTypeLabels={nodeTypeLabels} />}
      </footer>
    </>
  );
});
