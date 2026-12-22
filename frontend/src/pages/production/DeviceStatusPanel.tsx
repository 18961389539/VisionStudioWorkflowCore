import { Tag } from 'antd';
import { useI18n } from '../../i18n/provider';
import {
  buildEquipmentRows,
  overallEquipmentLevel,
  type AssetHealthLevel,
  type EquipmentCategory,
  type EquipmentRow,
  type OperatorConsoleSnapshot,
} from './productionConsole';

const text = (zh: string, en: string) => ({ zh, en });

const categoryLabel: Record<EquipmentCategory, { zh: string; en: string }> = {
  Camera: text('相机', 'Camera'),
  Plc: text('PLC', 'PLC'),
  Light: text('光源', 'Light'),
  Inference: text('推理设备', 'Inference'),
};

const levelColor: Record<AssetHealthLevel | 'NotConfigured', string> = {
  Healthy: 'green',
  Degraded: 'orange',
  Faulted: 'red',
  Offline: 'red',
  Unknown: 'default',
  NotConfigured: 'default',
};

const levelLabel: Record<AssetHealthLevel | 'NotConfigured', { zh: string; en: string }> = {
  Healthy: text('正常', 'Healthy'),
  Degraded: text('降级', 'Degraded'),
  Faulted: text('故障', 'Faulted'),
  Offline: text('离线', 'Offline'),
  Unknown: text('未知', 'Unknown'),
  NotConfigured: text('未配置', 'Not configured'),
};

export function DeviceStatusPanel({ snapshot }: { snapshot: OperatorConsoleSnapshot }) {
  const { lang, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const rows = buildEquipmentRows(snapshot.assets, snapshot.inference);
  const overall = overallEquipmentLevel(rows);
  const rowDetail = (row: EquipmentRow): string => row.level === 'NotConfigured'
    ? text('该类别尚未接入可监控资产。', 'No monitored asset in this category.')
    : row.detail || row.state;

  return <section className="production-card production-device-card">
    <header className="production-card-head">
      <h3>{text('设备状态', 'Equipment status')}</h3>
      <Tag color={levelColor[overall]}>{levelLabel[overall][lang]}</Tag>
    </header>
    <ul className="production-device-list">
      {rows.map((row) => <li key={`${row.category}-${row.id}`}>
        <div className="production-device-main">
          <span className="production-device-category">{categoryLabel[row.category][lang]}</span>
          <strong>{row.name || categoryLabel[row.category][lang]}</strong>
          <Tag color={levelColor[row.level]}>{levelLabel[row.level][lang]}</Tag>
        </div>
        <div className="production-device-detail">
          <span>{rowDetail(row)}</span>
          {row.updatedAt && <span className="production-muted">
            {new Date(row.updatedAt).toLocaleTimeString(dateLocale)}
          </span>}
        </div>
      </li>)}
    </ul>
  </section>;
}