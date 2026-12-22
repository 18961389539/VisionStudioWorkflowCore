import { useI18n } from '../../i18n/provider';
import { chartTitleKey, type MetrologyChart, type MetrologyChartPoint } from './metrologyConsole';

const WIDTH = 640;
const HEIGHT = 280;
const LEFT = 60;
const RIGHT = 16;
const TOP = 28;
const BOTTOM = 48;
const PLOT_W = WIDTH - LEFT - RIGHT;
const PLOT_H = HEIGHT - TOP - BOTTOM;
const PALETTE = ['#2563eb', '#dc2626', '#059669', '#d97706', '#7c3aed', '#0891b2'];

function formatValue(value: number, digits = 4): string {
  if (!Number.isFinite(value)) return '—';
  const abs = Math.abs(value);
  if (abs !== 0 && (abs >= 100000 || abs < 0.0001)) return value.toExponential(2);
  return Number(value.toFixed(digits)).toString();
}

function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, value));
}

function truncate(text: string, length = 16): string {
  return text.length > length ? `${text.slice(0, length - 1)}…` : text;
}

export interface ChartGeometry {
  yMin: number;
  yMax: number;
  xMin: number;
  xMax: number;
}

export function chartGeometry(chart: MetrologyChart): ChartGeometry | null {
  const series = (chart.series ?? []).filter((item) => item.points.length > 0);
  if (series.length === 0) return null;
  const isBar = chart.kind === 'histogram' || chart.kind === 'bar';
  const points = series.flatMap((item) => item.points);
  const yValues: number[] = [];
  for (const point of points) {
    yValues.push(point.y);
    if (typeof point.lower === 'number') yValues.push(point.lower);
    if (typeof point.upper === 'number') yValues.push(point.upper);
  }
  for (const line of chart.referenceLines ?? []) {
    if (line.axis !== 'x' && Number.isFinite(line.value)) yValues.push(line.value);
  }
  let yMin = yValues.length > 0 ? Math.min(...yValues) : 0;
  let yMax = yValues.length > 0 ? Math.max(...yValues) : 1;
  if (yMax - yMin < 1e-12) { yMin -= 1; yMax += 1; }
  const pad = (yMax - yMin) * 0.08;
  yMin -= pad;
  yMax += pad;
  let xMin: number;
  let xMax: number;
  if (isBar) {
    xMin = 0;
    xMax = Math.max(1, series[0].points.length);
  } else {
    xMin = Math.min(...points.map((point) => point.x));
    xMax = Math.max(...points.map((point) => point.x));
    if (xMax - xMin < 1e-12) { xMin -= 1; xMax += 1; }
  }
  return { yMin, yMax, xMin, xMax };
}

function axisLabels(points: MetrologyChartPoint[]): MetrologyChartPoint[] {
  const seen = new Set<number>();
  const unique = points
    .filter((point) => {
      if (seen.has(point.x)) return false;
      seen.add(point.x);
      return true;
    })
    .sort((a, b) => a.x - b.x);
  if (unique.length <= 8) return unique;
  const step = Math.ceil(unique.length / 8);
  return unique.filter((_, index) => index % step === 0 || index === unique.length - 1);
}

export function MetrologyChartFigure({ chart }: { chart: MetrologyChart }) {
  const { lang, t } = useI18n();
  const titleKey = chartTitleKey(chart.key);
  const title = titleKey ? t(titleKey) : chart.title;
  const series = (chart.series ?? []).filter((item) => item.points.length > 0);
  const geometry = chartGeometry(chart);
  if (series.length === 0 || geometry === null) return null;
  const { yMin, yMax, xMin, xMax } = geometry;
  const isBar = chart.kind === 'histogram' || chart.kind === 'bar';
  const barPoints: MetrologyChartPoint[] = isBar ? series[0].points : [];
  const references = (chart.referenceLines ?? []).filter((line) => line.axis !== 'x' && Number.isFinite(line.value));
  const allPoints = series.flatMap((item) => item.points);
  const scaleX = (x: number) => LEFT + ((x - xMin) / (xMax - xMin)) * PLOT_W;
  const scaleY = (y: number) => TOP + PLOT_H - ((y - yMin) / (yMax - yMin)) * PLOT_H;
  const yTicks = [0, 1, 2, 3, 4].map((step) => yMin + ((yMax - yMin) * step) / 4);
  const baselineValue = clamp(0, yMin, yMax);
  const baselineY = scaleY(baselineValue);
  const slot = PLOT_W / Math.max(1, barPoints.length);

  return <figure className="metrology-chart-card">
    <figcaption>{title}</figcaption>
    <svg viewBox={`0 0 ${WIDTH} ${HEIGHT}`} role="img" aria-label={title} className="metrology-chart-svg">
      <rect x={LEFT} y={TOP} width={PLOT_W} height={PLOT_H} fill="none" stroke="#d1d5db" />
      {yTicks.map((tick, index) => {
        const y = scaleY(tick);
        return <g key={`y-${index}`}>
          <line x1={LEFT} y1={y} x2={LEFT + PLOT_W} y2={y} stroke="#f1f5f9" />
          <text x={LEFT - 6} y={y + 3} fontSize={10} textAnchor="end" fill="#4b5563">{formatValue(tick)}</text>
        </g>;
      })}
      {isBar && barPoints.map((point, index) => {
        const center = LEFT + (index + 0.5) * slot;
        const barWidth = slot * 0.58;
        const valueY = scaleY(point.y);
        const top = Math.min(valueY, baselineY);
        const height = Math.max(1, Math.abs(valueY - baselineY));
        const label = point.label ?? formatValue(point.x);
        return <g key={`bar-${index}`}>
          <rect x={center - barWidth / 2} y={top} width={barWidth} height={height} fill={PALETTE[0]} fillOpacity={0.78}>
            <title>{`${label}: ${formatValue(point.y)}`}</title>
          </rect>
          {typeof point.lower === 'number' && typeof point.upper === 'number' && <>
            <line x1={center} y1={scaleY(point.lower)} x2={center} y2={scaleY(point.upper)} stroke="#111827" />
            <line x1={center - 4} y1={scaleY(point.lower)} x2={center + 4} y2={scaleY(point.lower)} stroke="#111827" />
            <line x1={center - 4} y1={scaleY(point.upper)} x2={center + 4} y2={scaleY(point.upper)} stroke="#111827" />
          </>}
          {barPoints.length <= 12 && <text x={center} y={TOP + PLOT_H + 15} fontSize={9} textAnchor="middle" fill="#4b5563">
            {truncate(label)}
          </text>}
        </g>;
      })}
      {!isBar && series.map((item, seriesIndex) => {
        const color = PALETTE[seriesIndex % PALETTE.length];
        const drawLine = chart.kind === 'line' ? item.style !== 'points' : item.style === 'line';
        const drawPoints = item.style !== 'line';
        const ordered = [...item.points].sort((a, b) => a.x - b.x);
        const polyline = ordered
          .map((point) => `${scaleX(point.x).toFixed(2)},${scaleY(point.y).toFixed(2)}`)
          .join(' ');
        return <g key={`series-${seriesIndex}`}>
          {drawLine && ordered.length >= 2 && <polyline fill="none" stroke={color} strokeWidth={2} points={polyline} />}
          {drawPoints && ordered.map((point, pointIndex) => <circle key={`pt-${pointIndex}`} cx={scaleX(point.x)} cy={scaleY(point.y)} r={3.5} fill={color}>
            <title>{`${point.label ?? formatValue(point.x)}: ${formatValue(point.y)}`}</title>
          </circle>)}
        </g>;
      })}
      {!isBar && axisLabels(allPoints).map((point, index) => {
        const label = point.label ?? formatValue(point.x);
        return <text key={`x-${index}`} x={scaleX(point.x)} y={TOP + PLOT_H + 15} fontSize={9} textAnchor="middle" fill="#4b5563">
          {truncate(label, 14)}
        </text>;
      })}
      {references.map((line, index) => {
        const y = scaleY(line.value);
        if (y < TOP || y > TOP + PLOT_H) return null;
        return <g key={`ref-${index}`}>
          <line x1={LEFT} y1={y} x2={LEFT + PLOT_W} y2={y} stroke="#9ca3af" strokeDasharray="5 4" />
          <text x={LEFT + PLOT_W - 4} y={y - 4} fontSize={9} textAnchor="end" fill="#6b7280">
            {`${line.name}=${formatValue(line.value)}`}
          </text>
        </g>;
      })}
      {chart.yLabel && <text x={14} y={TOP + PLOT_H / 2} fontSize={10} fill="#4b5563" textAnchor="middle"
        transform={`rotate(-90 14 ${TOP + PLOT_H / 2})`}>{chart.yLabel}</text>}
      {chart.xLabel && <text x={LEFT + PLOT_W / 2} y={HEIGHT - 8} fontSize={10} fill="#4b5563" textAnchor="middle">
        {chart.xLabel}
      </text>}
    </svg>
    {lang !== 'en' && chart.summary && <small className="metrology-muted">{chart.summary}</small>}
  </figure>;
}

export default function MetrologyCharts({ charts }: { charts: MetrologyChart[] }) {
  if (charts.length === 0) return null;
  return <div className="metrology-chart-grid">
    {charts.map((chart) => <MetrologyChartFigure key={chart.key} chart={chart} />)}
  </div>;
}
