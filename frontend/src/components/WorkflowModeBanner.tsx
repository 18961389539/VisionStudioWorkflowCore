import { Alert, Card, Select, Space, Table, Tag, Typography } from 'antd';
import type { TableColumnsType } from 'antd';
import { useI18n } from '../i18n/provider';
import {
  ALL_MODES,
  MODE_PROFILES,
  OPERATIONS,
  decisionColor,
  decisionLabel,
  modeLabel,
  operationDecision,
  operationLabel,
  type OperatingMode,
  type WorkflowOperation,
} from '../domain/workflowMode';

export interface WorkflowModeBannerProps {
  mode: OperatingMode;
  onChange?: (mode: OperatingMode) => void;
}

interface MatrixRow {
  operation: WorkflowOperation;
}

/**
 * 运行模式横幅 + 能力矩阵（2026-12）：明确展示编辑/调试/生产/离线回放各自对
 * 修改参数、修改连线、单节点执行、PLC 真实写入、机器人动作的允许/受控/禁止，
 * 并提示当前模式的中间图像缓存、配方版本锁定与异常恢复策略。纯展示组件。
 */
export function WorkflowModeBanner({ mode, onChange }: WorkflowModeBannerProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const profile = MODE_PROFILES[mode];

  const columns: TableColumnsType<MatrixRow> = [
    { title: text('功能', 'Function'), dataIndex: 'operation', render: (operation: WorkflowOperation) => operationLabel[operation] },
    ...ALL_MODES.map((candidate) => ({
      title: modeLabel[candidate],
      key: candidate,
      render: (_: unknown, row: MatrixRow) => {
        const decision = operationDecision(candidate, row.operation);
        return <Tag color={decisionColor[decision]}>{decisionLabel[decision]}</Tag>;
      },
    })),
  ];

  const dataSource: MatrixRow[] = OPERATIONS.map((operation) => ({ operation }));

  return (
    <Card size="small" title={`${text('运行模式：', 'Mode: ')}${modeLabel[mode]}`}>
      <Space orientation="vertical" size="small" style={{ width: '100%' }}>
        <Space size={8}>
          <Typography.Text strong>{text('当前模式', 'Current mode')}</Typography.Text>
          <Select
            value={mode}
            style={{ width: 160 }}
            onChange={(value: OperatingMode) => onChange?.(value)}
            options={ALL_MODES.map((candidate) => ({ value: candidate, label: modeLabel[candidate] }))}
          />
        </Space>

        {mode === 'OfflineReplay' && (
          <Alert
            type="info"
            showIcon
            title={text('离线回放', 'Offline replay')}
            description={text('使用现场异常图片复现问题，绝不触碰真实 PLC 与机器人；配方版本锁定以保证可复现。', 'Reproduce issues with field images without touching real PLCs or robots; recipe versions are locked for reproducibility.')}
          />
        )}

        <Table
          size="small"
          rowKey="operation"
          pagination={false}
          columns={columns}
          dataSource={dataSource}
        />

        <Typography.Text type="secondary">
          {text('中间图像缓存：', 'Image cache: ')}{profile.imageCache} · {text('配方版本锁定：', 'Recipe lock: ')}{profile.recipeVersionLock} · {text('异常自动恢复：', 'Auto recovery: ')}{profile.autoRecovery}
        </Typography.Text>
      </Space>
    </Card>
  );
}