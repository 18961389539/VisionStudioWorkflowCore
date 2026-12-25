import { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Card, Space, Tag, Typography } from 'antd';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

export type CalibrationAiKind = 'Intrinsics' | 'HandEye' | 'HandEye3D';

export type CalibrationAiFinding = {
  severity: string;
  category: string;
  title: string;
  detail: string;
};

export type CalibrationAiDiagnoseResponse = {
  sessionId: string;
  kind: string;
  sampleCount: number;
  enabledSampleCount: number;
  findings: CalibrationAiFinding[];
  captureGuidance: string[];
  summary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

type Props = {
  sessionId?: string;
  kind: CalibrationAiKind;
};

function severityTagColor(severity: string): string {
  const normalized = severity.trim().toLowerCase();
  if (normalized === 'critical' || normalized === 'error') return 'red';
  if (normalized === 'warning' || normalized === 'warn') return 'orange';
  return 'blue';
}

export default function CalibrationAiDiagnosisCard({ sessionId, kind }: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const [result, setResult] = useState<CalibrationAiDiagnoseResponse>();

  useEffect(() => {
    setError(undefined);
    setResult(undefined);
  }, [sessionId, kind]);

  const runDiagnosis = async () => {
    if (!sessionId || busy) return;
    setBusy(true);
    setError(undefined);
    try {
      const data = await apiJson<CalibrationAiDiagnoseResponse>(ai.calibrationDiagnose, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ sessionId, kind, useAiNarrative: true }),
        errorLabel: text('AI 误差诊断失败', 'AI error diagnosis failed')
      });
      setResult(data);
    } catch (err) {
      setError(err instanceof Error ? err.message : text('AI 误差诊断失败', 'AI error diagnosis failed'));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Card
      size="small"
      style={{ marginBottom: 12 }}
      title={text('AI 误差诊断与补采引导（只读）', 'AI Error Diagnosis & Capture Guidance (Read-only)')}
      extra={
        <Button
          type="primary"
          size="small"
          loading={busy}
          disabled={!sessionId}
          onClick={() => void runDiagnosis()}
        >
          {text('AI 误差诊断与补采引导', 'AI error diagnosis & capture guidance')}
        </Button>
      }
    >
      {!sessionId && (
        <Typography.Text type="secondary">
          {text(
            '请先创建或保存标定向导会话以启用 AI 误差诊断（只读分析，不会自动采图或修改标定资产）。',
            'Create or save a calibration wizard session first to enable AI error diagnosis (read-only analysis; never triggers capture or modifies assets).'
          )}
        </Typography.Text>
      )}

      {error && (
        <Alert
          type="error"
          showIcon
          style={{ marginTop: sessionId ? 0 : 8 }}
          title={text('AI 误差诊断失败', 'AI error diagnosis failed')}
          description={error}
        />
      )}

      {result && (
        <Space orientation="vertical" style={{ width: '100%', marginTop: error ? 8 : 0 }} size="small">
          <Space wrap size={[6, 6]}>
            <Tag>{text(`样本 ${result.enabledSampleCount}/${result.sampleCount}`, `Samples ${result.enabledSampleCount}/${result.sampleCount}`)}</Tag>
            <Tag color={result.aiUsed ? 'purple' : 'default'}>
              {result.aiUsed ? text('AI 润色', 'AI narrative') : text('规则回退', 'Rule fallback')}
            </Tag>
            {result.providerId && <Typography.Text type="secondary">{result.providerId}{result.modelVersion ? ` · ${result.modelVersion}` : ''}</Typography.Text>}
            {result.auditTraceId && <Typography.Text type="secondary" code>{result.auditTraceId}</Typography.Text>}
          </Space>

          {(result.narrative || result.summary) && (
            <Alert
              type="info"
              showIcon
              title={text('诊断总结', 'Diagnosis summary')}
              description={result.narrative || result.summary}
            />
          )}

          {result.findings.length > 0 && (
            <div>
              <Typography.Text strong>{text('诊断发现', 'Diagnostic findings')}</Typography.Text>
              <Space orientation="vertical" style={{ width: '100%', marginTop: 6 }} size={6}>
                {result.findings.map((finding, idx) => (
                  <div
                    key={`${finding.category}-${idx}`}
                    style={{
                      padding: '6px 10px',
                      border: '1px solid var(--vs-border-panel, #e5e7eb)',
                      borderRadius: 6
                    }}
                  >
                    <Space wrap size={6} style={{ marginBottom: 2 }}>
                      <Tag color={severityTagColor(finding.severity)}>{finding.severity}</Tag>
                      <Tag>{finding.category}</Tag>
                      <Typography.Text strong>{finding.title}</Typography.Text>
                    </Space>
                    <div>
                      <Typography.Text type="secondary">{finding.detail}</Typography.Text>
                    </div>
                  </div>
                ))}
              </Space>
            </div>
          )}

          {result.captureGuidance.length > 0 && (
            <div>
              <Typography.Text strong>
                {text('补采姿态引导（只读建议，请手动调整姿态后采图）', 'Capture pose guidance (read-only; adjust pose manually before capturing)')}
              </Typography.Text>
              <ol style={{ margin: '6px 0 0', paddingLeft: 20 }}>
                {result.captureGuidance.map((item, idx) => (
                  <li key={idx}>
                    <Typography.Text>{item}</Typography.Text>
                  </li>
                ))}
              </ol>
            </div>
          )}
        </Space>
      )}
    </Card>
  );
}
