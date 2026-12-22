import { Alert, Button, Space, Tag } from 'antd';
import { useI18n } from '../i18n/provider';

export interface FocusSearchPanelProps {
  bestPosition: number;
  peakSharpness: number;
  peakWidth: number;
  secondaryPeakMargin: number;
  confidence: number;
  decision: 'OK' | 'REVIEW';
  reason: string;
  offlineMode: boolean;
  onRunSearch?: () => void;
  onCancel?: () => void;
}

export function FocusSearchPanel({
  bestPosition,
  peakSharpness,
  peakWidth,
  secondaryPeakMargin,
  confidence,
  decision,
  reason,
  offlineMode,
  onRunSearch,
  onCancel,
}: FocusSearchPanelProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);

  return (
    <div data-testid="focus-search-panel" style={{ padding: 10, border: '1px solid var(--vs-border, #d9d9d9)', borderRadius: 6 }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 8 }}>
        <strong>{text('最佳焦点搜索', 'Best Focus Search')}</strong>
        <Space size={4}>
          <Tag color={offlineMode ? 'green' : 'blue'}>{offlineMode ? text('离线序列', 'Offline') : text('设备/模拟器', 'Device/Sim')}</Tag>
          <Tag color={decision === 'OK' ? 'success' : 'warning'}>{decision}</Tag>
        </Space>
      </div>

      {decision === 'REVIEW' && (
        <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={`${text('需复核', 'Review required')}: ${reason}`} />
      )}

      <div style={{ fontSize: 12, display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 6, marginBottom: 8 }}>
        <div>{text('最佳焦距位置', 'Best Position')}: <strong>{bestPosition.toFixed(3)}</strong></div>
        <div>{text('峰值清晰度', 'Peak Sharpness')}: <strong>{peakSharpness.toFixed(2)}</strong></div>
        <div>{text('峰宽 (FWHM)', 'Peak Width')}: <strong>{peakWidth.toFixed(3)}</strong></div>
        <div>{text('次峰差', 'Secondary Margin')}: <strong>{(secondaryPeakMargin * 100).toFixed(1)}%</strong></div>
        <div>{text('可信度', 'Confidence')}: <strong>{(confidence * 100).toFixed(1)}%</strong></div>
      </div>

      <Space>
        {onRunSearch && <Button size="small" type="primary" onClick={onRunSearch}>{text('开始分析', 'Analyze')}</Button>}
        {onCancel && <Button size="small" onClick={onCancel}>{text('取消', 'Cancel')}</Button>}
      </Space>
    </div>
  );
}
