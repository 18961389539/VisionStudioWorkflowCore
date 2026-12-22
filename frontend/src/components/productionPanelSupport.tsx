import { useState } from 'react';
import { Alert, Button, Radio, Space } from 'antd';
import type { MessageKey, MessageParams } from '../i18n';
import { useI18n } from '../i18n/provider';
import type { ProductionConfigMerge } from '../hooks/useProductionConfigDraft';

export type Translate = (key: MessageKey, params?: MessageParams) => string;

export const severityLabelKeys = {
  Critical: 'production.severity.critical',
  Error: 'production.severity.error',
  Warning: 'production.severity.warning',
  Info: 'production.severity.info'
} as const satisfies Record<string, MessageKey>;

export const maxStopTimeoutMs = 60_000;
const configFieldLabelKeys = {
  jobId: 'production.configField.jobId',
  autoStart: 'production.configField.autoStart',
  cycleDelayMs: 'production.configField.cycleDelayMs',
  maxCycleMs: 'production.configField.maxCycleMs',
  maxConsecutiveFailures: 'production.configField.maxConsecutiveFailures',
  autoRecover: 'production.configField.autoRecover',
  recoveryDelayMs: 'production.configField.recoveryDelayMs',
  maxRecoveryAttempts: 'production.configField.maxRecoveryAttempts',
  stopTimeoutMs: 'production.configField.stopTimeoutMs',
  ptpDriftGuardEnabled: 'production.configField.ptpDriftGuardEnabled',
  synchronizationHealthGuardEnabled: 'production.configField.synchronizationHealthGuardEnabled'
} as const satisfies Record<string, MessageKey>;

/** 配置字段可能来自服务端新增字段：未登记的一律回落到原始字段名，不隐藏信息。 */
export function configFieldLabel(field: string, t: Translate): string {
  const key = (configFieldLabelKeys as Record<string, MessageKey | undefined>)[field];
  return key ? t(key) : field;
}

export function displayConfigValue(value: unknown, t: Translate): string {
  if (value == null) return '—';
  if (typeof value === 'boolean') return value ? t('production.value.enabled') : t('production.value.disabled');
  return String(value);
}

export function ProductionConfigConflict({ merge, disabled, onStale }: {
  merge: ProductionConfigMerge;
  disabled: boolean;
  onStale: () => void;
}) {
  const { t } = useI18n();
  const [choices, setChoices] = useState<Parameters<ProductionConfigMerge['apply']>[0]>({});
  const overlapping = merge.fields.filter(({ source }) => source === 'choice');
  return <Alert type="warning" showIcon title={t('production.merge.title')} description={
    <Space orientation="vertical" align="start">
      <div>{overlapping.length > 0 ? t('production.merge.choiceRequired') : t('production.merge.disjoint')}{t('production.merge.onlyDraft')}</div>
      <details open={overlapping.length > 0}>
        <summary>{t('production.merge.compare')}</summary>
        <ul>{merge.fields.map(({ field, draft, latest, source }) => {
          const label = configFieldLabel(field, t);
          return <li key={field}>
            <span>{t('production.merge.fieldDelta', { label, draft: displayConfigValue(draft, t), latest: displayConfigValue(latest, t) })}</span>
            {source === 'choice' && <Radio.Group
              aria-label={t('production.merge.aria', { label })}
              value={choices[field]} disabled={disabled}
              onChange={(event) => setChoices((previous) => ({ ...previous, [field]: event.target.value }))}
            >
              <Radio value="draft">{t('production.merge.keepDraft')}</Radio>
              <Radio value="remote">{t('production.merge.useRemote')}</Radio>
            </Radio.Group>}
          </li>;
        })}</ul>
      </details>
      <Button disabled={disabled || overlapping.some(({ field }) => !choices[field])}
        onClick={() => { if (!merge.apply(choices)) onStale(); }}>
        {t('production.merge.apply')}
      </Button>
    </Space>
  } />;
}
