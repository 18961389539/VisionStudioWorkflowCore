import { Typography } from 'antd';
import { computeClosureScatterStats, type ClosurePoint } from './handEyeGeometry';

type Props = {
  text: (zh: string, en: string) => string;
  closures: ClosurePoint[];
  worstSampleIndex?: number;
  unit: string;
};

export function HandEyeClosureChart({ text, closures, worstSampleIndex, unit }: Props) {
  const stats = computeClosureScatterStats(closures);
  if (!stats) return null;

  const { minX, maxX, minY, maxY, pad, meanX, meanY, spread } = stats;
  const width = 320;
  const height = 220;
  const sx = (x: number) => ((x - (minX - pad)) / (maxX - minX + 2 * pad)) * width;
  const sy = (y: number) => height - ((y - (minY - pad)) / (maxY - minY + 2 * pad)) * height;

  return (
    <div>
      <Typography.Text type="secondary">{text('闭合散点（求解后各样本的 Robot∘X∘Vision 应聚于一点；散布即残差）', 'Closure scatter (after solving, Robot∘X∘Vision per sample should converge to one point; the spread is the residual)')}</Typography.Text>
      <svg width={width} height={height} style={{ display: 'block', background: 'var(--vs-bg-deep)', border: '1px solid var(--vs-border-panel)', borderRadius: 4 }} role="img" aria-label={text('闭合散点图', 'Closure scatter plot')}>
        {closures.map((p, i) => (
          <circle key={i} cx={sx(p.x)} cy={sy(p.y)} r={3} fill={worstSampleIndex === i ? 'var(--vs-text-danger)' : 'var(--vs-text-brand)'} />
        ))}
        <line x1={sx(meanX) - 6} y1={sy(meanY)} x2={sx(meanX) + 6} y2={sy(meanY)} stroke="var(--vs-status-success)" strokeWidth={1.5} />
        <line x1={sx(meanX)} y1={sy(meanY) - 6} x2={sx(meanX)} y2={sy(meanY) + 6} stroke="var(--vs-status-success)" strokeWidth={1.5} />
      </svg>
      <Typography.Text type="secondary">{text(`最大散布 ${spread.toFixed(4)} ${unit} · 均值 (${meanX.toFixed(3)}, ${meanY.toFixed(3)})`, `Max spread ${spread.toFixed(4)} ${unit} · mean (${meanX.toFixed(3)}, ${meanY.toFixed(3)})`)}</Typography.Text>
    </div>
  );
}
