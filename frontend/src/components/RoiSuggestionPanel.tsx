import { Alert, Button, Space, Tag } from 'antd';
import { useI18n } from '../i18n/provider';

export interface RoiCandidateView {
  candidateId: string;
  rect: { x: number; y: number; width: number; height: number };
  overallScore: number;
  targetCoverage: number;
  failedSampleIds: string[];
  referenceVersion: string;
}

export interface RoiSuggestionPanelProps {
  candidates: RoiCandidateView[];
  manualModified?: boolean;
  referenceChanged?: boolean;
  onApply: (candidate: RoiCandidateView) => void;
  onCancel: () => void;
}

export function RoiSuggestionPanel({
  candidates,
  manualModified,
  referenceChanged,
  onApply,
  onCancel,
}: RoiSuggestionPanelProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const top3 = candidates.slice(0, 3);

  return (
    <div data-testid="roi-suggestion-panel" style={{ padding: 10, border: '1px solid var(--vs-border, #d9d9d9)', borderRadius: 6 }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', marginBottom: 8 }}>
        <strong>{text('自动 ROI 推荐', 'Auto ROI Suggestion')}</strong>
        <Button size="small" onClick={onCancel}>{text('取消', 'Cancel')}</Button>
      </div>

      {referenceChanged && (
        <Alert type="warning" showIcon style={{ marginBottom: 8 }}
          title={text('定位基准已变更，当前候选已作废', 'Reference changed; suggestions invalidated')} />
      )}
      {manualModified && (
        <Alert type="info" showIcon style={{ marginBottom: 8 }}
          title={text('已人工修改 ROI，拒绝自动覆盖', 'Manual ROI edit detected; auto-overwrite blocked')} />
      )}

      {top3.length === 0 ? (
        <Alert type="info" title={text('无可用候选 ROI', 'No usable ROI candidates')} />
      ) : (
        <Space direction="vertical" style={{ width: '100%' }}>
          {top3.map((c) => (
            <div key={c.candidateId} style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', padding: 6, background: 'var(--vs-surface-2, #fafafa)', borderRadius: 4 }}>
              <div>
                <Tag color="blue">{c.candidateId}</Tag>
                <span style={{ fontSize: 12 }}>
                  ({c.rect.x.toFixed(1)}, {c.rect.y.toFixed(1)}, {c.rect.width.toFixed(1)}×{c.rect.height.toFixed(1)})
                </span>
                <span style={{ fontSize: 12, marginLeft: 8 }}>
                  {text('覆盖率', 'Cov')}: {(c.targetCoverage * 100).toFixed(1)}% · {text('评分', 'Score')}: {c.overallScore.toFixed(2)}
                </span>
                {c.failedSampleIds.length > 0 && (
                  <Tag color="orange" style={{ marginLeft: 6 }}>
                    {text('失败样本', 'Failed')}: {c.failedSampleIds.length}
                  </Tag>
                )}
              </div>
              <Button
                size="small"
                type="primary"
                disabled={Boolean(manualModified || referenceChanged)}
                onClick={() => onApply(c)}
              >
                {text('应用', 'Apply')}
              </Button>
            </div>
          ))}
        </Space>
      )}
    </div>
  );
}
