import { Tag } from 'antd';
import type { Lang } from '../i18n';
import { useI18n } from '../i18n/provider';
import { outcomeFromDisposition, type InspectionOutcome } from '../pages/production/productionConsole';

export type DispositionMeta = {
  outcome: InspectionOutcome;
  icon: string;
  code: string;
  tagColor: string;
};

const DISPOSITION_META: Record<InspectionOutcome, DispositionMeta> = {
  Pass: { outcome: 'Pass', icon: '✓', code: 'OK-00', tagColor: 'green' },
  Fail: { outcome: 'Fail', icon: '✕', code: 'NG-01', tagColor: 'red' },
  Uncertain: { outcome: 'Uncertain', icon: '!', code: 'REV-02', tagColor: 'orange' },
  Error: { outcome: 'Error', icon: '⚠', code: 'ERR-03', tagColor: 'volcano' },
  Unknown: { outcome: 'Unknown', icon: '—', code: 'UNK-99', tagColor: 'default' },
};

export function getDispositionMeta(disposition: string | null | undefined): DispositionMeta {
  return DISPOSITION_META[outcomeFromDisposition(disposition)];
}

function getDispositionText(outcome: InspectionOutcome, lang: Lang): string {
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  switch (outcome) {
    case 'Pass':
      return text('合格 (OK)', 'Pass (OK)');
    case 'Fail':
      return text('不合格 (NG)', 'Fail (NG)');
    case 'Uncertain':
      return text('待复检', 'Review');
    case 'Error':
      return text('异常', 'Error');
    case 'Unknown':
    default:
      return text('未知', 'Unknown');
  }
}

export function formatDispositionLabel(disposition: string | null | undefined, lang: Lang): string {
  const meta = getDispositionMeta(disposition);
  const label = getDispositionText(meta.outcome, lang);
  return `${meta.icon} ${label} [${meta.code}]`;
}

/**
 * 工业现场判定徽章：同时显示图标、文字与状态码，避免仅依赖颜色区分 OK / NG。
 */
export function DispositionBadge({
  disposition,
  showCode = true,
  compact = false,
}: {
  disposition: string | null | undefined;
  showCode?: boolean;
  compact?: boolean;
}) {
  const { lang } = useI18n();
  const meta = getDispositionMeta(disposition);
  const label = getDispositionText(meta.outcome, lang);

  return (
    <Tag
      color={meta.tagColor}
      data-outcome={meta.outcome}
      data-status-code={meta.code}
      style={{
        display: 'inline-flex',
        alignItems: 'center',
        gap: 4,
        fontWeight: 600,
        marginInlineEnd: 0,
        fontVariantNumeric: 'tabular-nums',
      }}
    >
      <span aria-hidden="true">{meta.icon}</span>
      <span>{label}</span>
      {showCode && (
        <span style={{ opacity: 0.85, fontSize: compact ? '0.85em' : '0.9em', fontFamily: 'ui-monospace, monospace' }}>
          [{meta.code}]
        </span>
      )}
    </Tag>
  );
}
