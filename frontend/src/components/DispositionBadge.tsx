import { Tag } from 'antd';
import type { Lang } from '../i18n';
import { useI18n } from '../i18n/provider';
import { outcomeFromDisposition, type InspectionOutcome } from '../pages/production/productionConsole';

export type DispositionMeta = {
  outcome: InspectionOutcome;
  icon: string;
  code: string;
  tagColor: string;
  zhLabel: string;
  enLabel: string;
};

const DISPOSITION_META: Record<InspectionOutcome, DispositionMeta> = {
  Pass: {
    outcome: 'Pass',
    icon: '✓',
    code: 'OK-00',
    tagColor: 'green',
    zhLabel: '合格 (OK)',
    enLabel: 'Pass (OK)',
  },
  Fail: {
    outcome: 'Fail',
    icon: '✕',
    code: 'NG-01',
    tagColor: 'red',
    zhLabel: '不合格 (NG)',
    enLabel: 'Fail (NG)',
  },
  Uncertain: {
    outcome: 'Uncertain',
    icon: '!',
    code: 'REV-02',
    tagColor: 'orange',
    zhLabel: '待复检',
    enLabel: 'Review',
  },
  Error: {
    outcome: 'Error',
    icon: '⚠',
    code: 'ERR-03',
    tagColor: 'volcano',
    zhLabel: '异常',
    enLabel: 'Error',
  },
  Unknown: {
    outcome: 'Unknown',
    icon: '—',
    code: 'UNK-99',
    tagColor: 'default',
    zhLabel: '未知',
    enLabel: 'Unknown',
  },
};

export function getDispositionMeta(disposition: string | null | undefined): DispositionMeta {
  return DISPOSITION_META[outcomeFromDisposition(disposition)];
}

export function formatDispositionLabel(disposition: string | null | undefined, lang: Lang): string {
  const meta = getDispositionMeta(disposition);
  const label = lang === 'en' ? meta.enLabel : meta.zhLabel;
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
  const label = lang === 'en' ? meta.enLabel : meta.zhLabel;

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
