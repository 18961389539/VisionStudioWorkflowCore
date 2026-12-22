import { Empty, Table, Tag, Typography } from 'antd';
import type { TableColumnsType } from 'antd';
import { useI18n } from '../i18n/provider';
import type { WorkflowDiff } from '../domain/workflowDiff';
import { buildWorkflowDiffView, formatDiffValue, type EdgeDiffRow, type NodeDiffRow } from '../domain/workflowDiffView';

export interface WorkflowVersionDiffPanelProps {
  diff: WorkflowDiff;
  title?: string;
}

const changeColor: Record<string, string> = {
  added: 'green',
  removed: 'red',
  changed: 'orange',
  unchanged: 'default',
};

/**
 * 工作流版本对比视图（2026-12）：把 domain/workflowDiff 引擎的差异结果版式化为
 * “节点变更 / 连线变更”两张表，补齐此前"只有引擎、无 UI"的短板。纯展示组件。
 */
export function WorkflowVersionDiffPanel({ diff, title }: WorkflowVersionDiffPanelProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const changeLabel: Record<string, string> = {
    added: text('新增', 'Added'),
    removed: text('删除', 'Removed'),
    changed: text('修改', 'Modified'),
    unchanged: text('未变', 'Unchanged'),
  };
  const view = buildWorkflowDiffView(diff);

  if (!view.hasChanges) {
    return <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('两个版本没有差异', 'No differences between versions')} />;
  }

  const nodeColumns: TableColumnsType<NodeDiffRow> = [
    { title: text('节点', 'Node'), dataIndex: 'id' },
    {
      title: text('变更', 'Change'),
      dataIndex: 'change',
      width: 90,
      render: (change: string) => <Tag color={changeColor[change] ?? 'default'}>{changeLabel[change] ?? change}</Tag>,
    },
    {
      title: text('类型', 'Type'),
      dataIndex: 'typeChanged',
      width: 80,
      render: (changed: boolean) => (changed ? <Tag color="orange">{text('类型变更', 'Type changed')}</Tag> : <span />),
    },
    {
      title: text('参数变更（修改前 → 修改后）', 'Parameter changes (before → after)'),
      dataIndex: 'parameterChanges',
      render: (_: unknown, row: NodeDiffRow) => (row.parameterChanges.length === 0 ? '—' : row.parameterChanges.map((change) => (
        <div key={change.key} style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 4, marginBottom: 3 }}>
          <Tag key={change.key} color="volcano" style={{ marginInlineEnd: 0 }}>{change.key}</Tag>
          <code className="diff-before">{formatDiffValue(change.before)}</code><span>→</span>
          <code className="diff-after" style={{ fontWeight: 600 }}>{formatDiffValue(change.after)}</code>
        </div>
      ))),
    },
    {
      title: text('属性变更', 'Attribute changes'),
      dataIndex: 'attributeKeys',
      render: (_: unknown, row: NodeDiffRow) => (row.attributeChanges.length === 0 ? '—' : row.attributeChanges.map((change) => (
        <span key={change.key} style={{ marginRight: 6 }}><Tag key={change.key} color="blue">{change.key}</Tag>{formatDiffValue(change.before)} → {formatDiffValue(change.after)}</span>
      ))),
    },
  ];

  const edgeColumns: TableColumnsType<EdgeDiffRow> = [
    { title: text('连线', 'Edge'), dataIndex: 'key' },
    {
      title: text('变更', 'Change'),
      dataIndex: 'change',
      width: 90,
      render: (change: string) => <Tag color={changeColor[change] ?? 'default'}>{changeLabel[change] ?? change}</Tag>,
    },
    {
      title: text('变化字段（修改前 → 修改后）', 'Changed fields (before → after)'),
      dataIndex: 'fieldChanges',
      render: (_: unknown, row: EdgeDiffRow) => (row.fieldChanges.length === 0 ? '—' : row.fieldChanges.map((change) => (
        <span key={change.field} style={{ marginRight: 10 }}>
          <Tag key={change.field} color="volcano">{change.field}</Tag>
          <code className="diff-before">{formatDiffValue(change.before)}</code> → <code className="diff-after" style={{ fontWeight: 600 }}>{formatDiffValue(change.after)}</code>
        </span>
      ))),
    },
  ];

  return (
    <div>
      <Typography.Title level={5}>{title ?? text('版本对比', 'Version comparison')}</Typography.Title>
      <Typography.Paragraph strong>{view.summary}</Typography.Paragraph>
      <Typography.Title level={5}>{text('节点变更', 'Node changes')}</Typography.Title>
      <Table size="small" rowKey="id" pagination={false} columns={nodeColumns} dataSource={view.nodes} />
      <Typography.Title level={5} style={{ marginTop: 16 }}>
        {text('连线变更', 'Edge changes')}
      </Typography.Title>
      {view.edges.length === 0 ? (
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('连线无变化', 'No edge changes')} />
      ) : (
        <Table size="small" rowKey="key" pagination={false} columns={edgeColumns} dataSource={view.edges} />
      )}
    </div>
  );
}