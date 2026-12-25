import { useState } from 'react';
import { Alert, Button, Input, List, Modal, Select, Space, Tag } from 'antd';
import type { BreakpointCondition } from '../hooks/useRunController';
import {
  CONDITIONAL_BREAKPOINT_PRESETS,
  formatConditionalBreakpoint,
  parseConditionalBreakpointExpression,
} from '../domain/conditionalBreakpoints';
import { useI18n } from '../i18n/provider';

type Props = {
  open: boolean;
  onClose: () => void;
  conditions: BreakpointCondition[];
  onChange: (next: BreakpointCondition[]) => void;
  nodes: Array<{ id: string; label: string }>;
  disabled?: boolean;
};

export default function ConditionalBreakpointsModal({
  open,
  onClose,
  conditions,
  onChange,
  nodes,
  disabled = false,
}: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [nodeId, setNodeId] = useState<string>('*');
  const [expression, setExpression] = useState('');
  const [error, setError] = useState<string | null>(null);

  const handleAdd = (expr = expression) => {
    const parsed = parseConditionalBreakpointExpression(expr, nodeId);
    if (!parsed) {
      setError(text('表达式格式无效，例如: result.confidence < 0.8', 'Invalid expression, e.g. result.confidence < 0.8'));
      return;
    }
    setError(null);
    onChange([...conditions, parsed]);
    if (expr === expression) setExpression('');
  };

  return (
    <Modal
      open={open}
      onCancel={onClose}
      footer={<Button onClick={onClose}>{text('关闭', 'Close')}</Button>}
      title={text('条件断点配置', 'Conditional Breakpoints')}
      width={620}
    >
      <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
        <Space wrap>
          {CONDITIONAL_BREAKPOINT_PRESETS.map((preset) => (
            <Button
              key={preset.expression}
              size="small"
              disabled={disabled}
              data-testid={`conditional-bp-preset-${preset.expression}`}
              onClick={() => handleAdd(preset.expression)}
            >
              + {text(preset.labelZh, preset.labelEn)}
            </Button>
          ))}
        </Space>

        <Space.Compact style={{ width: '100%' }}>
          <Select
            style={{ width: 180 }}
            value={nodeId}
            disabled={disabled}
            onChange={setNodeId}
            options={[
              { value: '*', label: text('全部节点 (*)', 'All nodes (*)') },
              ...nodes.map((n) => ({ value: n.id, label: `${n.label} (${n.id})` })),
            ]}
          />
          <Input
            data-testid="conditional-bp-input"
            value={expression}
            disabled={disabled}
            placeholder={text('如 result.confidence < 0.8 / edgeCount < 2 / nodeId == n1 / output == NG', 'e.g. result.confidence < 0.8')}
            onChange={(e) => { setExpression(e.target.value); setError(null); }}
            onPressEnter={() => handleAdd()}
          />
          <Button
            data-testid="conditional-bp-add-btn"
            type="primary"
            disabled={disabled}
            onClick={() => handleAdd()}
          >
            {text('添加', 'Add')}
          </Button>
        </Space.Compact>

        {error && <Alert type="error" showIcon title={error} />}

        <List
          size="small"
          bordered
          dataSource={conditions}
          locale={{ emptyText: text('暂无条件断点', 'No conditional breakpoints configured') }}
          renderItem={(item, index) => (
            <List.Item
              actions={[
                <Button
                  key="remove"
                  size="small"
                  danger
                  type="link"
                  disabled={disabled}
                  onClick={() => onChange(conditions.filter((_, i) => i !== index))}
                >
                  {text('删除', 'Remove')}
                </Button>,
              ]}
            >
              <Space>
                <Tag color="orange">{item.nodeId === '*' ? '*' : item.nodeId}</Tag>
                <code>{formatConditionalBreakpoint(item)}</code>
              </Space>
            </List.Item>
          )}
        />
      </Space>
    </Modal>
  );
}
