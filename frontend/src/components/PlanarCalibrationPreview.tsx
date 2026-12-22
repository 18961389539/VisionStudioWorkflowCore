import { useMemo } from 'react';
import { Typography } from 'antd';
import type { CalibrationResidual } from '../domain/types';
import { convexHull, errorArrows, pointInConvex, worstResidualIndex, type PlanePoint } from '../domain/planarCalibrationInsights';
import { useI18n } from '../i18n/provider';

type Props = {
  residuals: CalibrationResidual[];
  verification: CalibrationResidual[];
  unit: string;
};

export default function PlanarCalibrationPreview({ residuals, verification, unit }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const worstIndex = worstResidualIndex(residuals.map((point) => ({ index: point.index, error: point.error })));
  const model = useMemo(() => buildModel(residuals, verification, worstIndex), [residuals, verification, worstIndex]);
  if (!model) {
    return <Typography.Text type="secondary">{text('计算后在此显示各点误差方向和有效点包围范围。', 'Solve to show each point\'s error direction and the valid-point coverage.')}</Typography.Text>;
  }

  return (
    <div className="calibration-preview" data-testid="planar-calibration-preview">
      <div className="calibration-preview-heading">
        <b>{text('误差方向与覆盖范围', 'Error direction and coverage')}</b>
        <span data-testid="planar-worst-index">{text(`最差点 #${model.worstIndex}`, `Worst point #${model.worstIndex}`)}</span>
      </div>
      <svg viewBox={`0 0 ${model.width} ${model.height}`} role="img" aria-label={text('标定点误差箭头与覆盖范围', 'Calibration error arrows and coverage')}>
        <polygon data-testid="planar-coverage-hull" points={model.hullPath} fill="var(--vs-warn-soft-strong)" stroke="var(--vs-warn)" strokeDasharray="5 4" strokeWidth="1.5" />
        {model.arrows.map((arrow) => (
          <line
            key={arrow.index}
            data-testid="planar-error-arrow"
            data-worst={arrow.worst ? 'true' : 'false'}
            x1={arrow.x1} y1={arrow.y1} x2={arrow.x2} y2={arrow.y2}
            stroke={arrow.worst ? 'var(--vs-danger)' : 'var(--vs-accent)'}
            strokeWidth={arrow.worst ? 2.4 : 1.4}
            markerEnd={arrow.worst ? 'url(#planar-arrow-worst)' : 'url(#planar-arrow)'}
          />
        ))}
        <defs>
          <marker id="planar-arrow" markerWidth="8" markerHeight="8" refX="7" refY="3" orient="auto">
            <path d="M0,0 L7,3 L0,6 Z" fill="var(--vs-accent)" />
          </marker>
          <marker id="planar-arrow-worst" markerWidth="8" markerHeight="8" refX="7" refY="3" orient="auto">
            <path d="M0,0 L7,3 L0,6 Z" fill="var(--vs-danger)" />
          </marker>
        </defs>
        {model.points.map((point) => (
          <g key={point.index}>
            <circle cx={point.x} cy={point.y} r={point.worst ? 4.5 : 3} fill={point.worst ? 'var(--vs-danger)' : 'var(--vs-accent)'} />
            <text x={point.x + 6} y={point.y - 6} fontSize="11" fill={point.worst ? 'var(--vs-danger)' : 'var(--vs-text-5)'}>#{point.index}</text>
          </g>
        ))}
        {model.outside.map((point) => (
          <g key={`out-${point.index}`}>
            <circle data-testid="planar-extrapolation-point" cx={point.x} cy={point.y} r="4" fill="none" stroke="var(--vs-canvas-group-orange)" strokeWidth="1.6" />
            <text x={point.x + 6} y={point.y + 12} fontSize="11" fill="var(--vs-canvas-group-orange)">#{point.index}</text>
          </g>
        ))}
      </svg>
      <div className="calibration-preview-note" data-testid="planar-extrapolation-note">
        {text('虚线是有效标定点的包围范围。在覆盖区外量测属于外推，不在本次标定的保证范围内。', 'The dashed outline is the valid calibration-point coverage. Measuring outside it is extrapolation and is not guaranteed by this calibration.')}
        {model.gain > 1 ? text(` 箭头方向为残差方向，长度放大 ${model.gain.toFixed(1)} 倍以便观察。`, ` Arrow direction is the residual; length is magnified ${model.gain.toFixed(1)}× so it stays visible.`) : text(' 箭头从实测点指向预测点。', ' Arrows run from the measured point to the prediction.')}
        {model.outside.length > 0 ? text(` 验证点 ${model.outside.map((point) => `#${point.index}`).join('、')} 落在覆盖区外。`, ` Verification ${model.outside.map((point) => `#${point.index}`).join(', ')} is outside the coverage.`) : ''}
        {` (${unit})`}
      </div>
    </div>
  );
}

function buildModel(residuals: CalibrationResidual[], verification: CalibrationResidual[], worstIndex: number | undefined) {
  if (residuals.length === 0 || worstIndex === undefined) return undefined;
  const worldHull = convexHull(residuals.map((point) => ({ x: point.worldX, y: point.worldY })));
  const imageHull = convexHull(residuals.map((point) => ({ x: point.imageX, y: point.imageY })));
  const outside = verification.filter((point) => !pointInConvex({ x: point.worldX, y: point.worldY }, worldHull) || !pointInConvex({ x: point.imageX, y: point.imageY }, imageHull));
  const { arrows, gain } = errorArrows(residuals.map((point) => ({
    index: point.index, worldX: point.worldX, worldY: point.worldY, dx: point.dx, dy: point.dy, error: point.error
  })), worstIndex);
  const cloud = [
    ...arrows.flatMap((arrow) => [{ x: arrow.x1, y: arrow.y1 }, { x: arrow.x2, y: arrow.y2 }]),
    ...worldHull,
    ...outside.map((point) => ({ x: point.worldX, y: point.worldY }))
  ];
  const width = 640;
  const height = 280;
  const project = projector(cloud, width, height);
  return {
    width,
    height,
    worstIndex,
    gain,
    hullPath: worldHull.map((point) => project(point).join(',')).join(' '),
    arrows: arrows.map((arrow) => {
      const start = project({ x: arrow.x1, y: arrow.y1 });
      const end = project({ x: arrow.x2, y: arrow.y2 });
      return { index: arrow.index, worst: arrow.worst, x1: start[0], y1: start[1], x2: end[0], y2: end[1] };
    }),
    points: residuals.map((point) => {
      const [x, y] = project({ x: point.worldX, y: point.worldY });
      return { index: point.index, x, y, worst: point.index === worstIndex };
    }),
    outside: outside.map((point) => {
      const [x, y] = project({ x: point.worldX, y: point.worldY });
      return { index: point.index, x, y };
    })
  };
}

function projector(points: PlanePoint[], width: number, height: number) {
  const pad = 28;
  const xs = points.map((point) => point.x);
  const ys = points.map((point) => point.y);
  const minX = Math.min(...xs);
  const maxX = Math.max(...xs);
  const minY = Math.min(...ys);
  const maxY = Math.max(...ys);
  const spanX = Math.max(maxX - minX, 1e-6);
  const spanY = Math.max(maxY - minY, 1e-6);
  const scale = Math.min((width - pad * 2) / spanX, (height - pad * 2) / spanY);
  return (point: PlanePoint): [number, number] => [
    pad + (point.x - minX) * scale,
    height - pad - (point.y - minY) * scale
  ];
}
