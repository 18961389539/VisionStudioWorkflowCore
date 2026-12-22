import { useState } from 'react';
import { Empty, Segmented, Spin, Tag } from 'antd';
import type { VisionOverlay } from '../../domain/types';
import { traces } from '../../services/endpoints';
import { useI18n } from '../../i18n/provider';
import type { OperatorCycleSnapshot, OperatorTrace } from './productionConsole';

type View = 'original' | 'result' | 'defects';

function OverlayShape({ overlay }: { overlay: VisionOverlay }) {
  const stroke = overlay.stroke || '#52c41a';
  const strokeWidth = overlay.strokeWidth || 2;
  const common = {
    stroke,
    strokeWidth,
    fill: overlay.fill ?? 'none',
    vectorEffect: 'non-scaling-stroke' as const,
  };
  switch (overlay.type) {
    case 'Rectangle': {
      const x = overlay.x ?? 0;
      const y = overlay.y ?? 0;
      const width = overlay.width ?? (overlay.x2 ?? x) - x;
      const height = overlay.height ?? (overlay.y2 ?? y) - y;
      return <rect x={x} y={y} width={width} height={height} {...common} />;
    }
    case 'Circle':
      return <circle cx={overlay.x ?? 0} cy={overlay.y ?? 0} r={overlay.radius ?? 0} {...common} />;
    case 'Line':
      return <line x1={overlay.x ?? 0} y1={overlay.y ?? 0} x2={overlay.x2 ?? 0} y2={overlay.y2 ?? 0} {...common} />;
    case 'Point':
      return <circle cx={overlay.x ?? 0} cy={overlay.y ?? 0} r={4} {...common} fill={stroke} />;
    case 'Polygon':
    case 'Polyline':
    case 'Contour': {
      const points = (overlay.points ?? []).map((point) => `${point.x},${point.y}`).join(' ');
      if (!points) return null;
      return overlay.type === 'Polygon'
        ? <polygon points={points} {...common} />
        : <polyline points={points} {...common} />;
    }
    case 'Text':
      return (
        <text x={overlay.x ?? 0} y={overlay.y ?? 0} fill={stroke}
          fontSize={Math.max(12, (overlay.strokeWidth ?? 2) * 6)}>
          {overlay.label ?? ''}
        </text>
      );
    case 'Region':
      return <g fill={stroke} opacity={0.55}>
        {(overlay.runs ?? []).map((run, index) => (
          <rect key={`${overlay.id}-${index}`} x={run.startColumn} y={run.row}
            width={Math.max(1, run.endColumn - run.startColumn + 1)} height={1} />
        ))}
      </g>;
    default:
      return null;
  }
}

export function InspectionImagePanel({ trace, cycle }: { trace?: OperatorTrace | null; cycle?: OperatorCycleSnapshot | null }) {
  const { lang, dateLocale, localizeStatus } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [view, setView] = useState<View>('result');

  // 新周期判定已更新但对应图像/追溯尚未就绪：明确显示加载中，绝不显示上一件工件的图。
  const waitingForCycle = cycle?.imagePending === true
    || (cycle != null && (!trace || trace.runId !== cycle.runId));
  if (waitingForCycle) {
    return <section className="production-card production-image-card" data-image-state="pending">
      <header className="production-card-head"><h3>{text('实时图像', 'Live image')}</h3></header>
      <div className="production-loading" role="status">
        <Spin />
        <span>{text('当前图片加载中…', 'Loading current image…')}</span>
      </div>
    </section>;
  }

  if (!trace) {
    return <section className="production-card production-image-card">
      <header className="production-card-head"><h3>{text('实时图像', 'Live image')}</h3></header>
      <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
        description={text('生产启动后显示本次检验留图。',
          'Inspection images appear after production starts.')} />
    </section>;
  }

  const defectNodeIds = new Set(trace.nodeReports
    .filter((report) => report.nodeType.toLowerCase().startsWith('defect.'))
    .map((report) => report.nodeId));
  const visibleOverlays = view === 'original' ? []
    : view === 'defects' ? trace.overlays.filter((overlay) => overlay.nodeId && defectNodeIds.has(overlay.nodeId))
      : trace.overlays;
  const width = trace.previewWidth > 0 ? trace.previewWidth : 1920;
  const height = trace.previewHeight > 0 ? trace.previewHeight : 1080;
  const url = traces.preview(trace.runId);
  const outcome = localizeStatus(trace.disposition) ?? trace.disposition;

  return <section className="production-card production-image-card">
    <header className="production-card-head">
      <div>
        <h3>{text('实时图像', 'Live image')}</h3>
        <span className="production-muted">
          {new Date(trace.startedAt).toLocaleTimeString(dateLocale)}
          {' · '}{trace.runId.slice(0, 12)}
          {' · '}{trace.totalDurationMs.toFixed(1)} ms
        </span>
      </div>
      <div className="production-card-head-tools">
        <Tag color={trace.disposition.toUpperCase() === 'NG' ? 'red'
          : trace.disposition.toUpperCase() === 'OK' ? 'green' : 'orange'}>{outcome}</Tag>
        <Segmented<View> size="small" value={view} onChange={setView} options={[
          { label: text('原图', 'Original'), value: 'original' },
          { label: text('检测结果', 'Result'), value: 'result' },
          { label: text('缺陷标记', 'Defects'), value: 'defects' },
        ]} />
      </div>
    </header>
    <div className="production-image-stage">
      {!trace.hasPreview
        ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={text('该次运行未保存预览图。', 'No preview image was saved for this run.')} />
        : <div className="production-image-frame">
          <img className="production-image" src={url} alt={text('最近检验图像', 'Latest inspection image')} />
          <svg className="production-overlay" viewBox={`0 0 ${width} ${height}`} preserveAspectRatio="none"
            aria-label={text('检测叠加层', 'Inspection overlays')}>
            {visibleOverlays.map((overlay) => <OverlayShape key={overlay.id} overlay={overlay} />)}
          </svg>
        </div>}
    </div>
    <footer className="production-image-foot">
      <span>{text('叠加层', 'Overlays')} {visibleOverlays.length}
        {view === 'defects' && defectNodeIds.size === 0
          ? text(' · 本次未运行缺陷节点', ' · no defect node in this run') : ''}</span>
      <span>{text('图像尺寸', 'Image size')} {width} × {height}</span>
    </footer>
  </section>;
}
