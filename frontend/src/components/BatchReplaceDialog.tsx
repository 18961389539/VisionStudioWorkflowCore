import { useMemo, useState } from 'react';
import { Modal, Select } from 'antd';
import type { Edge, Node } from '@xyflow/react';
import type { NodeCatalogItem } from '../domain/types';
import { planNodeReplacement } from '../editor/nodeScale';
import { useI18n } from '../i18n/provider';

type Props = {
  open: boolean;
  nodes: Node[];
  edges: Edge[];
  nodeIds: string[];
  catalog: NodeCatalogItem[];
  locked: boolean;
  onClose: () => void;
  onApply: (nodeIds: string[], targetType: string) => void;
};

export default function BatchReplaceDialog({ open, nodes, edges, nodeIds, catalog, locked, onClose, onApply }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [targetType, setTargetType] = useState<string>();
  const selected = nodes.filter((node) => nodeIds.includes(node.id) && node.type !== 'annotation' && node.type !== 'group');
  const target = catalog.find((item) => item.type === targetType);
  const preview = useMemo(() => target && selected.length > 0 ? planNodeReplacement(nodes, edges, selected.map((node) => node.id), target) : undefined, [edges, nodes, selected, target]);
  const options = catalog.map((item) => ({ value: item.type, label: `${item.displayName} · ${item.type}` }));
  return <Modal
    open={open}
    title={text('批量替换节点', 'Replace nodes')}
    okText={text('替换', 'Replace')}
    cancelText={text('取消', 'Cancel')}
    okButtonProps={{ disabled: locked || !target || selected.length === 0 }}
    onOk={() => { if (target) onApply(selected.map((node) => node.id), target.type); }}
    onCancel={onClose}
    destroyOnHidden
  >
    <p>{text(`将选中的 ${selected.length} 个节点换成同一类型。同名且类型兼容的参数会保留，接不上的连线会断开并写在预览里。`, `Replace ${selected.length} selected nodes with one type. Same-name compatible parameters are kept; edges that cannot be reattached are dropped and listed below.`)}</p>
    <Select
      showSearch
      style={{ width: '100%' }}
      placeholder={text('选择目标节点类型', 'Choose the target node type')}
      aria-label={text('目标节点类型', 'Target node type')}
      optionFilterProp="label"
      value={targetType}
      options={options}
      onChange={setTargetType}
    />
    {preview && <ul className="batch-replace-preview">
      {preview.plans.map((plan) => <li key={plan.nodeId}>
        <strong>{plan.label}</strong>
        <span>{plan.fromType} → {plan.toType}</span>
        <span>{text(`保留参数 ${plan.keptParameters.length} 个，丢弃 ${plan.droppedParameters.length} 个`, `Kept ${plan.keptParameters.length} parameters, dropped ${plan.droppedParameters.length}`)}</span>
        {plan.droppedEdges.length > 0 && <span>{text('断开连线：', 'Dropped edges: ')}{plan.droppedEdges.join('；')}</span>}
      </li>)}
    </ul>}
    {locked && <p>{text('当前是只读运行，只能预览，不能替换。', 'Read-only run can preview the replacement, but cannot apply it.')}</p>}
  </Modal>;
}
