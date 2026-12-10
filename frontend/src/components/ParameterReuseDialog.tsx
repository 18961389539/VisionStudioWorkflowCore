/**
 * 参数复用弹窗（2026-12-01）。
 *
 * 视觉流程里同类节点常成批出现（多工位、多 ROI、多卡尺）。此前只能逐个打开节点
 * 手工抄参数；这里把当前暂存参数一次应用到其它同类型节点，并在应用前列出每个
 * 目标节点会变化多少项参数。只改参数，不动连线。
 */
import { useMemo, useState } from 'react';
import { Alert, Button, Checkbox, Empty, Modal, Tag } from 'antd';
import type { Node } from '@xyflow/react';
import type { NodeCatalogItem } from '../domain/types';
import type { NodeParameters } from '../editor/nodeConfigurationState';
import { useI18n } from '../i18n/provider';

type Props = {
  open: boolean;
  sourceNode: Node;
  catalogItem: NodeCatalogItem;
  nodes: Node[];
  parameters: NodeParameters;
  disabled?: boolean;
  onClose: () => void;
  onApply: (nodeIds: string[], parameters: NodeParameters) => boolean | void;
};

const sameValue = (a: unknown, b: unknown) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);

export default function ParameterReuseDialog({ open, sourceNode, catalogItem, nodes, parameters, disabled = false, onClose, onApply }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const candidates = useMemo(() => nodes
    .filter((node) => node.id !== sourceNode.id && node.type !== 'canvasGroup'
      && String(node.data.typeKey ?? '').toLowerCase() === catalogItem.type.toLowerCase())
    .filter(() => !['flow.switch', 'module.call'].includes(catalogItem.type.toLowerCase()))
    .map((node) => {
      const current = (node.data.parameters ?? {}) as NodeParameters;
      const changed = catalogItem.parameters.filter((parameter) => !sameValue(current[parameter.name], parameters[parameter.name]));
      return { node, changed, label: String(node.data.label ?? node.id) };
    }), [catalogItem, nodes, parameters, sourceNode.id]);
  const [selected, setSelected] = useState<string[]>(() => candidates
    .filter((candidate) => candidate.changed.length > 0)
    .map((candidate) => candidate.node.id));
  const selectedSet = new Set(selected);
  const toggle = (id: string) => setSelected((previous) =>
    previous.includes(id) ? previous.filter((value) => value !== id) : [...previous, id]);
  const changedCount = candidates.filter((candidate) => candidate.changed.length > 0).length;

  return <Modal
    open={open}
    title={text('复制参数到同类节点', 'Copy parameters to similar nodes')}
    width={760}
    onCancel={onClose}
    footer={[
      <Button key="cancel" onClick={onClose}>{text('取消', 'Cancel')}</Button>,
      <Button key="apply" type="primary" disabled={disabled || selected.length === 0} onClick={() => {
        if (onApply(selected, parameters) !== false) onClose();
      }}>{text(`应用到 ${selected.length} 个节点`, `Apply to ${selected.length} nodes`)}</Button>
    ]}
  >
    <Alert type="info" showIcon title={text('会覆盖目标节点当前参数', 'Target parameters will be overwritten')}
      description={text('只修改参数，不改连线；应用后目标节点会标记为待运行。', 'Only parameters change; wiring is untouched. Targets are marked stale after applying.')} />
    {candidates.length === 0
      ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('流程中没有其它同类型节点', 'No other nodes of this type in the workflow')} />
      : <>
        <div style={{ display: 'flex', gap: 8, alignItems: 'center', margin: '12px 0 8px' }}>
          <Button size="small" disabled={changedCount === 0} onClick={() => setSelected(candidates.filter((candidate) => candidate.changed.length > 0).map((candidate) => candidate.node.id))}>
            {text('全选有差异的节点', 'Select changed nodes')}
          </Button>
          <Button size="small" disabled={selected.length === 0} onClick={() => setSelected([])}>{text('清空选择', 'Clear selection')}</Button>
          <span style={{ marginLeft: 'auto', fontSize: 12, color: 'var(--vs-text-4)' }}>
            {text(`${changedCount} / ${candidates.length} 个节点有参数差异`, `${changedCount} / ${candidates.length} nodes have differences`)}
          </span>
        </div>
        <div style={{ maxHeight: 340, overflow: 'auto', display: 'grid', gap: 6 }}>
          {candidates.map(({ node, changed, label }) => <label key={node.id}
            style={{ display: 'flex', gap: 8, alignItems: 'flex-start', padding: '8px 10px', border: '1px solid var(--vs-border-subtle)', borderRadius: 6, cursor: changed.length ? 'pointer' : 'default' }}>
            <Checkbox checked={selectedSet.has(node.id)} disabled={disabled || changed.length === 0}
              onChange={() => toggle(node.id)} />
            <span style={{ display: 'grid', gap: 2, minWidth: 0 }}>
              <span style={{ display: 'flex', gap: 6, alignItems: 'baseline', flexWrap: 'wrap' }}>
                <strong>{label}</strong>
                <code style={{ fontSize: 11, color: 'var(--vs-text-4)' }}>{node.id}</code>
              </span>
              {changed.length === 0
                ? <Tag>{text('无差异', 'No changes')}</Tag>
                : <span style={{ fontSize: 12, color: 'var(--vs-text-3)' }}>
                  {text('将修改', 'Changes')} {changed.length}: {changed.slice(0, 4).map((parameter) => parameter.label).join(', ')}
                  {changed.length > 4 ? ` +${changed.length - 4}` : ''}
                </span>}
            </span>
          </label>)}
        </div>
      </>}
  </Modal>;
}
