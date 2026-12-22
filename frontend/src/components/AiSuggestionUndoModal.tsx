import { Alert, Checkbox, Descriptions, Modal, Spin, Table, Tag, Typography } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import type { AiSuggestionParameterDifference, AiSuggestionSummary, AiSuggestionUndoResult } from '../domain/aiAssistant';

type Props = {
  text: (zh: string, en: string) => string;
  undoTarget?: AiSuggestionSummary;
  undoPlan?: AiSuggestionUndoResult;
  undoPreviewing: boolean;
  undoBusy: boolean;
  undoError?: string;
  undoConfirmManual: boolean;
  setUndoConfirmManual: (checked: boolean) => void;
  onClose: () => void;
  onConfirm: () => void;
};

export default function AiSuggestionUndoModal({
  text, undoTarget, undoPlan, undoPreviewing, undoBusy, undoError, undoConfirmManual,
  setUndoConfirmManual, onClose, onConfirm
}: Props) {
  const formatDiffValue = (value: unknown) => {
    if (value === undefined || value === null) return '—';
    if (typeof value === 'string') return value;
    return JSON.stringify(value);
  };

  const undoDiffColumns: ColumnsType<AiSuggestionParameterDifference> = [
    { title: text('参数', 'Parameter'), dataIndex: 'parameter', width: 180 },
    { title: text('当前值', 'Current'), dataIndex: 'currentValue', render: (value: unknown) => <span className="ai-mono">{formatDiffValue(value)}</span> },
    { title: text('恢复为', 'Restore to'), dataIndex: 'restoreValue', render: (value: unknown) => <span className="ai-mono">{formatDiffValue(value)}</span> },
    {
      title: text('变更', 'Change'), dataIndex: 'change', width: 90,
      render: (value: string) => <Tag>{value === 'Remove' ? text('移除', 'Remove') : value === 'Add' ? text('补回', 'Add') : text('恢复', 'Restore')}</Tag>
    },
    {
      title: text('应用后人工修改', 'Manual edit'), dataIndex: 'manuallyModified', width: 130,
      render: (value: boolean) => value ? <Tag color="orange">{text('是', 'Yes')}</Tag> : <Tag>{text('否', 'No')}</Tag>
    }
  ];

  return <Modal open={Boolean(undoTarget)} width={880} maskClosable={false}
    title={text('撤销 AI 参数建议', 'Undo AI parameter advice')}
    onCancel={onClose} onOk={onConfirm}
    okText={undoPlan?.hasManualEdits
      ? text('确认覆盖人工修改并恢复参数', 'Overwrite manual edits & restore')
      : text('确认恢复原始参数', 'Restore original parameters')}
    cancelText={text('取消', 'Cancel')}
    okButtonProps={{ danger: Boolean(undoPlan?.hasManualEdits), disabled: undoPlan?.status !== 'Preview' || (undoPlan?.hasManualEdits === true && !undoConfirmManual) }}
    confirmLoading={undoBusy}>
    {undoPreviewing && <div className="ai-loading" role="status">
      <Spin size="small" />
      <span>{text('正在获取当前工作流、检查节点与人工修改并重新编译…', 'Checking current workflow, node, manual edits and recompiling…')}</span>
    </div>}
    {undoError && <Alert type="error" showIcon style={{ marginBottom: 8 }}
      title={text('无法撤销', 'Undo blocked')} description={undoError} />}
    {undoTarget && <Descriptions size="small" column={2} bordered style={{ marginBottom: 8 }}>
      <Descriptions.Item label={text('建议编号', 'Suggestion')}>{undoTarget.suggestionId}</Descriptions.Item>
      <Descriptions.Item label={text('工作流 / 节点', 'Workflow / node')}>{`${undoTarget.workflowId ?? '—'} / ${undoTarget.nodeId ?? '—'}`}</Descriptions.Item>
      <Descriptions.Item label={text('应用前版本', 'Before version')}><span className="ai-mono">{undoTarget.beforeVersion ?? '—'}</span></Descriptions.Item>
      <Descriptions.Item label={text('应用后版本', 'After version')}><span className="ai-mono">{undoTarget.afterVersion ?? '—'}</span></Descriptions.Item>
      <Descriptions.Item label={text('应用时间 / 操作人', 'Applied at / by')}>
        {`${undoTarget.appliedAt ? new Date(undoTarget.appliedAt).toLocaleString() : '—'} / ${undoTarget.appliedBy ?? '—'}`}
      </Descriptions.Item>
      {undoPlan?.restoredVersion && <Descriptions.Item label={text('恢复后版本', 'Restored version')}>
        <span className="ai-mono">{undoPlan.restoredVersion}</span>
      </Descriptions.Item>}
    </Descriptions>}
    {undoPlan?.status === 'Preview' && <>
      <Alert type={undoPlan.hasManualEdits ? 'warning' : 'info'} showIcon style={{ marginBottom: 8 }} title={undoPlan.message} />
      {undoPlan.hasManualEdits && <div style={{ marginBottom: 8 }}>
        <Checkbox checked={undoConfirmManual} onChange={(event) => setUndoConfirmManual(event.target.checked)}>
          {text('我确认覆盖应用后对节点参数的人工修改，并恢复为应用前的原始参数',
            'I confirm overwriting manual edits made after applying this suggestion and restoring the original parameters')}
        </Checkbox>
      </div>}
      {undoPlan.differences.length === 0
        ? <Alert type="info" showIcon style={{ marginBottom: 8 }}
            title={text('当前节点参数已与原始参数一致，无需改写参数。', 'Current node parameters already match the original parameters; no parameter rewrite is needed.')} />
        : <Table size="small" rowKey="parameter" pagination={false} dataSource={undoPlan.differences} columns={undoDiffColumns} />}
      {undoPlan.compileWarnings.length > 0 && <Alert type="warning" showIcon style={{ marginTop: 8 }}
        title={text('重新编译警告', 'Recompile warnings')}
        description={<ul>{undoPlan.compileWarnings.map((item) => <li key={item}>{item}</li>)}</ul>} />}
      <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
        {text(`确认后将只把节点 ${undoTarget?.nodeId ?? ''} 的参数替换为应用前的原始参数，其余节点、连线与文档内容保持不变；随后重新编译工作流并更新审计记录。`,
          `Confirmation replaces only the parameters of node ${undoTarget?.nodeId ?? ''} with the original values; other nodes, edges and document content stay unchanged. The workflow is recompiled and the audit record updated.`)}
      </Typography.Paragraph>
    </>}
    {undoPlan?.status === 'Blocked' && undoPlan.compileErrors.length > 0 && <Alert type="error" showIcon style={{ marginTop: 8 }}
      title={text('重新编译错误', 'Recompile errors')}
      description={<ul>{undoPlan.compileErrors.map((item) => <li key={item}>{item}</li>)}</ul>} />}
  </Modal>;
}
