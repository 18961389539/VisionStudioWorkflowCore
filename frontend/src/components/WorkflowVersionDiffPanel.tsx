import { Empty, Table, Tag, Typography } from 'antd';
import type { TableColumnsType } from 'antd';
import type { WorkflowDiff } from '../domain/workflowDiff';
import { buildWorkflowDiffView, type EdgeDiffRow, type NodeDiffRow } from '../domain/workflowDiffView';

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

const changeLabel: Record<string, string> = {
  added: '新增',
  removed: '删除',
  changed: '修改',
  unchanged: '未变',
};

/**
 * 工作流版本对比视图（2026-12）：把 domain/workflowDiff 引擎的差异结果版式化为
 * “节点变更 / 连线变更”两张表，补齐此前"只有引擎、无 UI"的短板。纯展示组件。
 */
export function WorkflowVersionDiffPanel({ diff, title = '版本对比' }: WorkflowVersionDiffPanelProps) {
  const view = buildWorkflowDiffView(diff);

  if (!view.hasChanges) {
    return <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="两个版本没有差异" />;
  }

  const nodeColumns: TableColumnsType<NodeDiffRow> = [
    { title: '节点', dataIndex: 'id' },
    {
      title: '变更',
      dataIndex: 'change',
      width: 90,
      render: (change: string) => <Tag color={changeColor[change] ?? 'default'}>{changeLabel[change] ?? change}</Tag>,
    },
    {
      title: '类型',
      dataIndex: 'typeChanged',
      width: 80,
      render: (changed: boolean) => (changed ? <Tag color="orange">类型变更</Tag> : <span />),
    },
    {
      title: '参数变更',
      dataIndex: 'parameterKeys',
      render: (keys: string[]) => (keys.length === 0 ? '—' : keys.map((key) => <Tag key={key}>{key}</Tag>)),
    },
    {
      title: '属性变更',
      dataIndex: 'attributeKeys',
      render: (keys: string[]) => (keys.length === 0 ? '—' : keys.map((key) => <Tag key={key} color="blue">{key}</Tag>)),
    },
  ];

  const edgeColumns: TableColumnsType<EdgeDiffRow> = [
    { title: '连线', dataIndex: 'key' },
    {
      title: '变更',
      dataIndex: 'change',
      width: 90,
      render: (change: string) => <Tag color={changeColor[change] ?? 'default'}>{changeLabel[change] ?? change}</Tag>,
    },
    {
      title: '变化字段',
      dataIndex: 'fields',
      render: (fields: string[]) => (fields.length === 0 ? '—' : fields.map((field) => <Tag key={field}>{field}</Tag>)),
    },
  ];

  return (
    <div>
      <Typography.Paragraph strong>{view.summary}</Typography.Paragraph>
      <Typography.Title level={5}>节点变更</Typography.Title>
      <Table size="small" rowKey="id" pagination={false} columns={nodeColumns} dataSource={view.nodes} />
      <Typography.Title level={5} style={{ marginTop: 16 }}>
        连线变更
      </Typography.Title>
      {view.edges.length === 0 ? (
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="连线无变化" />
      ) : (
        <Table size="small" rowKey="key" pagination={false} columns={edgeColumns} dataSource={view.edges} />
      )}
    </div>
  );
}