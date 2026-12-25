import { useEffect, useRef, useState } from 'react';
import { Button, Empty, Segmented, Spin } from 'antd';
import { DispositionBadge } from '../../components/DispositionBadge';
import type { VisionOverlay } from '../../domain/types';
import { traces } from '../../services/endpoints';
import { useI18n } from '../../i18n/provider';
import type { OperatorCycleSnapshot, OperatorTrace } from './productionConsole';

type View = 'original' | 'result' | 'defects';

function OverlayShape({ overlay, highlighted, dimmed }: {
  overlay: VisionOverlay;
  highlighted?: boolean;
  dimmed?: boolean;
}) {
  const stroke = overlay.stroke || '#52c41a';
  const baseWidth = overlay.strokeWidth || 2;
  const strokeWidth = highlighted ? Math.max(baseWidth + 2, 4) : baseWidth;
  const common = {
    stroke,
    strokeWidth,
    fill: overlay.fill ?? 'none',
    opacity: dimmed ? 0.25 : 1,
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
          opacity={dimmed ? 0.25 : 1}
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

export function InspectionImagePanel({
  trace,
  cycle,
  highlightedNodeId,
  frozen,
  onToggleFrozen,
  liveCycleCount,
}: {
  trace?: OperatorTrace | null;
  cycle?: OperatorCycleSnapshot | null;
  highlightedNodeId?: string | null;
  frozen?: boolean;
  onToggleFrozen?: (next: boolean) => void;
  liveCycleCount?: number;
}) {
  const { lang, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [view, setView] = useState<View>('result');
  const [localFrozen, setLocalFrozen] = useState(false);
  const [scale, setScale] = useState(1);
  const [offset, setOffset] = useState({ x: 0, y: 0 });
  const dragRef = useRef<{ x: number; y: number; ox: number; oy: number } | null>(null);
  const lastTraceRef = useRef<OperatorTrace | null>(null);
  const frozenAtCountRef = useRef<number | null>(null);

  const isFrozen = frozen ?? localFrozen;
  const setFrozen = (next: boolean) => {
    if (next) {
      frozenAtCountRef.current = liveCycleCount ?? null;
    } else {
      frozenAtCountRef.current = null;
    }
    if (onToggleFrozen) onToggleFrozen(next);
    else setLocalFrozen(next);
  };

  useEffect(() => {
    if (!isFrozen) {
      frozenAtCountRef.current = null;
    } else if (frozenAtCountRef.current === null && liveCycleCount !== undefined) {
      frozenAtCountRef.current = liveCycleCount;
    }
  }, [isFrozen, liveCycleCount]);

  const frozenDelta = isFrozen && liveCycleCount !== undefined && frozenAtCountRef.current !== null
    ? Math.max(0, liveCycleCount - frozenAtCountRef.current)
    : 0;

  // 新周期判定已更新但对应图像/追溯尚未就绪：明确显示加载中，绝不把上一件工件误认为当前件。
  const waitingForCycle = !isFrozen && (cycle?.imagePending === true
    || (cycle != null && (!trace || trace.runId !== cycle.runId)));

  useEffect(() => {
    if (!waitingForCycle && trace) {
      lastTraceRef.current = trace;
    }
  }, [waitingForCycle, trace]);

  const activeTrace = waitingForCycle ? lastTraceRef.current : (trace ?? null);

  const resetZoom = () => {
    setScale(1);
    setOffset({ x: 0, y: 0 });
  };

  const stepZoom = (factor: number) => {
    setScale((prev) => {
      const next = Math.min(8, Math.max(1, Number((prev * factor).toFixed(2))));
      if (next === 1) setOffset({ x: 0, y: 0 });
      return next;
    });
  };

  const handleWheel = (e: React.WheelEvent<HTMLDivElement>) => {
    e.preventDefault();
    stepZoom(e.deltaY < 0 ? 1.15 : 1 / 1.15);
  };

  if (waitingForCycle && !activeTrace) {
    return <section className="production-card production-image-card" data-image-state="pending">
      <header className="production-card-head"><h3>{text('实时图像', 'Live image')}</h3></header>
      <div className="production-loading" role="status">
        <Spin />
        <span>{text('当前图片加载中…', 'Loading current image…')}</span>
      </div>
    </section>;
  }

  if (!activeTrace) {
    return <section className="production-card production-image-card">
      <header className="production-card-head"><h3>{text('实时图像', 'Live image')}</h3></header>
      <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
        description={text('生产启动后显示本次检验留图。',
          'Inspection images appear after production starts.')} />
    </section>;
  }

  const defectNodeIds = new Set(activeTrace.nodeReports
    .filter((report) => report.nodeType.toLowerCase().startsWith('defect.'))
    .map((report) => report.nodeId));
  const visibleOverlays = view === 'original' ? []
    : view === 'defects' ? activeTrace.overlays.filter((overlay) => overlay.nodeId && defectNodeIds.has(overlay.nodeId))
      : activeTrace.overlays;
  const width = activeTrace.previewWidth > 0 ? activeTrace.previewWidth : 1920;
  const height = activeTrace.previewHeight > 0 ? activeTrace.previewHeight : 1080;
  const url = traces.preview(activeTrace.runId);
  const matchedSn = cycle && cycle.runId === activeTrace.runId ? cycle.productSn : undefined;

  return <section className="production-card production-image-card" data-image-state={waitingForCycle ? 'pending' : undefined} data-frozen={isFrozen ? 'true' : undefined}>
    <header className="production-card-head">
      <div>
        <h3>{text('实时图像', 'Live image')}</h3>
        <span className="production-muted">
          {new Date(activeTrace.startedAt).toLocaleTimeString(dateLocale)}
          {matchedSn ? ` · SN: ${matchedSn}` : ''}
          {' · '}{activeTrace.runId.slice(0, 12)}
          {' · '}{activeTrace.totalDurationMs.toFixed(1)} ms
        </span>
      </div>
      <div className="production-card-head-tools">
        <DispositionBadge disposition={activeTrace.disposition} compact />
        <Button size="small" type={isFrozen ? 'primary' : 'default'}
          aria-pressed={isFrozen}
          onClick={() => setFrozen(!isFrozen)}>
          {isFrozen ? text('恢复实时 (F)', 'Resume (F)') : text('冻结画面 (F)', 'Freeze (F)')}
        </Button>
        <Button size="small" aria-label={text('缩小图像', 'Zoom out')} disabled={scale <= 1}
          onClick={() => stepZoom(1 / 1.25)}>−</Button>
        <Button size="small" aria-label={text('放大图像', 'Zoom in')} disabled={scale >= 8}
          onClick={() => stepZoom(1.25)}>+</Button>
        {scale > 1 && <Button size="small" onClick={resetZoom}>
          {text('适应窗口', 'Reset zoom')} ({Math.round(scale * 100)}%)
        </Button>}
        <Segmented<View> size="small" value={view} onChange={setView} options={[
          { label: text('原图', 'Original'), value: 'original' },
          { label: text('检测结果', 'Result'), value: 'result' },
          { label: text('缺陷标记', 'Defects'), value: 'defects' },
        ]} />
      </div>
    </header>
    <div className="production-image-stage"
      onWheel={handleWheel}
      onPointerDown={(e) => {
        if (scale <= 1) return;
        dragRef.current = { x: e.clientX, y: e.clientY, ox: offset.x, oy: offset.y };
      }}
      onPointerMove={(e) => {
        if (!dragRef.current) return;
        setOffset({
          x: dragRef.current.ox + (e.clientX - dragRef.current.x),
          y: dragRef.current.oy + (e.clientY - dragRef.current.y),
        });
      }}
      onPointerUp={() => { dragRef.current = null; }}
      onPointerLeave={() => { dragRef.current = null; }}
      style={{ cursor: scale > 1 ? 'grab' : 'default' }}>
      {waitingForCycle && <div className="production-image-pending-badge" role="status">
        <Spin size="small" />
        <span>{text('当前图片加载中…', 'Loading current image…')}</span>
      </div>}
      {isFrozen && <div className="production-image-frozen-badge" role="status" aria-live="polite">
        <span>
          {frozenDelta > 0
            ? text(`⏸ 画面已冻结 · 后台新增 ${frozenDelta} 件`, `⏸ Frame frozen · +${frozenDelta} new`)
            : text('⏸ 画面已冻结（不会自动切图）', '⏸ Frame frozen (auto-update paused)')}
        </span>
        <Button size="small" type="primary" onClick={() => setFrozen(false)}>
          {text('恢复实时', 'Resume live')}
        </Button>
      </div>}
      {!activeTrace.hasPreview
        ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={text('该次运行未保存预览图。', 'No preview image was saved for this run.')} />
        : <div className="production-image-frame"
          style={{
            transform: `translate(${offset.x}px, ${offset.y}px) scale(${scale})`,
            transformOrigin: 'center center',
            transition: dragRef.current ? 'none' : 'transform 0.1s ease-out',
          }}>
          <img className="production-image" src={url} alt={text('最近检验图像', 'Latest inspection image')} draggable={false} />
          <svg className="production-overlay" viewBox={`0 0 ${width} ${height}`} preserveAspectRatio="none"
            aria-label={text('检测叠加层', 'Inspection overlays')}>
            {visibleOverlays.map((overlay) => (
              <OverlayShape
                key={overlay.id}
                overlay={overlay}
                highlighted={Boolean(highlightedNodeId && overlay.nodeId === highlightedNodeId)}
                dimmed={Boolean(highlightedNodeId && overlay.nodeId !== highlightedNodeId)}
              />
            ))}
          </svg>
        </div>}
    </div>
    <footer className="production-image-foot">
      <span>{text('叠加层', 'Overlays')} {visibleOverlays.length}
        {view === 'defects' && defectNodeIds.size === 0
          ? text(' · 本次未运行缺陷节点', ' · no defect node in this run') : ''}</span>
      <span>{text('图像尺寸', 'Image size')} {width} × {height} · {Math.round(scale * 100)}%</span>
    </footer>
  </section>;
}
