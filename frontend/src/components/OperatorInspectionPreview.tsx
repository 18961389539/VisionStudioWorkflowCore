import { useCallback, useState } from 'react';
import { Radio } from 'antd';
import type { ContractDto, ProductionRuntimeStatus } from '../domain/types';
import { apiFetch, readJsonResponse } from '../services/apiClient';
import { production, traces } from '../services/endpoints';
import { useI18n } from '../i18n/provider';
import { useProductionPoll } from '../hooks/useProductionPoll';
import { demoInspectionPreviews } from '../domain/productionDemoData';

type Preview = ContractDto<'ProductionOperatorPreview'>;
type View = 'latest' | 'ng';

export default function OperatorInspectionPreview({ status, simulation = false, stationId }: {
  status?: ProductionRuntimeStatus;
  simulation?: boolean;
  stationId?: string;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [view, setView] = useState<View>('latest');
  const [selectedDemo, setSelectedDemo] = useState(0);
  if (simulation) {
    const previews = demoInspectionPreviews();
    const current = previews[selectedDemo]!;
    return <div className="operator-demo-inspection">
      <div className="operator-demo-toolbar">
        <span>{text('开发仿真 · 3 帧', 'Demo · 3 frames')}</span>
        <strong data-result={current.disposition}>{current.disposition}</strong>
      </div>
      <div className="operator-demo-preview-stage">
        <div className="operator-demo-main-frame">
          <img className="operator-inspection-image" src={current.imageUrl} alt={current.label} />
          <div className="operator-demo-frame-meta">
            <strong>{current.label}</strong>
            <span>{current.disposition} · {current.durationMs.toFixed(1)} ms</span>
          </div>
        </div>
        <div className="operator-demo-thumbnails" role="group" aria-label={text('仿真检验帧', 'Demo inspection frames')}>
          {previews.map((preview, index) => <button key={preview.id} type="button"
            className={index === selectedDemo ? 'selected' : ''} aria-pressed={index === selectedDemo}
            aria-label={`${preview.label} ${preview.disposition}`} onClick={() => setSelectedDemo(index)}>
            <img src={preview.imageUrl} alt="" />
            <span>{index + 1} · {preview.disposition}</span>
          </button>)}
        </div>
      </div>
    </div>;
  }
  const version = status?.productionLocked ? status.lockedJobVersion : undefined;
  if (version == null || !status?.startedAt) return <span data-testid="operator-preview-empty">{text('生产会话启动后显示本次检验留图。', 'Inspection images appear after the production session starts.')}</span>;
  const key = [status.startedAt, status.jobId, version, view].join('/');
  return <>
    <Radio.Group data-testid="operator-preview-filter" aria-label={text('检验留图筛选', 'Inspection image filter')} value={view} onChange={(event) => setView(event.target.value)} size="small">
      <Radio.Button data-testid="operator-preview-filter-latest" value="latest"><span data-testid="operator-preview-filter-latest-btn">{text('最近留图', 'Latest')}</span></Radio.Button>
      <Radio.Button data-testid="operator-preview-filter-ng" value="ng"><span data-testid="operator-preview-filter-ng-btn">{text('最近不合格', 'Latest NG')}</span></Radio.Button>
    </Radio.Group>
    <InspectionImage key={key} version={version} sessionStart={status.startedAt} ngOnly={view === 'ng'} stationId={stationId} />
  </>;
}

function InspectionImage({ version, sessionStart, ngOnly, stationId }: { version: number; sessionStart: string; ngOnly: boolean; stationId?: string }) {
  const { lang, dateLocale, localizeStatus } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [unavailableImage, setUnavailableImage] = useState<string>();
  const read = useCallback(async (signal: AbortSignal) => {
    const response = await apiFetch(production.operatorPreview(ngOnly, stationId), { signal });
    if (response.status === 204) return null;
    const latest: Preview | null = await readJsonResponse(response, { errorLabel: text('读取检验留图失败', 'Failed to read inspection image') });
    if (!latest || typeof latest.runId !== 'string' || latest.jobVersion !== version ||
      !(Date.parse(latest.startedAt) >= Date.parse(sessionStart)) || (ngOnly && latest.disposition !== 'NG')) {
      throw new Error(text('检验留图与当前会话或筛选条件不符', 'Inspection image does not match the current session or filter'));
    }
    return latest;
  }, [ngOnly, sessionStart, stationId, text, version]);
  const { data: preview, error, refreshing } = useProductionPoll(read, true, 4_000);

  if (!preview) return <span data-testid="operator-preview-status" role="status">{error ? text('检验留图暂不可用', 'Inspection image is unavailable')
    : refreshing ? text('正在读取检验留图…', 'Loading inspection image…')
      : ngOnly ? text('本次会话暂无不合格留图', 'No NG image in this session') : text('本次会话暂无留图', 'No image in this session')}</span>;
  const url = traces.preview(preview.runId);
  const description = ngOnly ? text('最近不合格留图', 'Latest NG image') : text('最近检验留图', 'Latest inspection image');
  return <>
    {error && <span role="status">{text('正在显示上次读取的留图', 'Showing the last image read successfully')}</span>}
    {unavailableImage === preview.runId ? <span>{text('该留图已不可用', 'This image is no longer available')}</span> :
      <a data-testid="operator-preview-link" href={url} target="_blank" rel="noopener noreferrer" aria-label={lang === 'en' ? `${text('打开', 'Open')} ${description}` : `${text('打开', 'Open')}${description}`}>
        <img data-testid="operator-preview-img" className="operator-inspection-image" src={url} alt={description} onError={() => setUnavailableImage(preview.runId)} />
      </a>}
    <span>{new Date(preview.startedAt).toLocaleTimeString(dateLocale)} · {localizeStatus(preview.disposition)} · V{version}</span>
  </>;
}
