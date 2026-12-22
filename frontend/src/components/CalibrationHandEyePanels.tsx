import { useCallback } from 'react';
import { Alert, Button, Checkbox, Space, Table, Tag, Typography } from 'antd';
import { useI18n } from '../i18n/provider';
import { angularCoverage, angularCoverageArc, type HandEyeResidualRow, type HandEyeSampleLike, type NearCoincidentPair } from './handEyeWizardShared';

function useText() {
  const { lang } = useI18n();
  return useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
}

export type HandEyeFrameSummary = {
  robotRangeX: string;
  robotRangeY: string;
  visionRawRangeX: string;
  visionRawRangeY: string;
  visionScaledRangeX: string;
  visionScaledRangeY: string;
  scaleLabel: string;
  unitMismatchUnscaled: boolean;
};

type FramesPanelProps = {
  sourceFrame: string;
  sourceUnit: string;
  targetFrame: string;
  unit: string;
  visionScale: number;
  frameSummary: HandEyeFrameSummary;
  robotCoverage: number;
};

export function HandEyeCoordinateFramesPanel({
  sourceFrame, sourceUnit, targetFrame, unit, visionScale, frameSummary, robotCoverage
}: FramesPanelProps) {
  const text = useText();
  return (
    <div aria-label={text('坐标系与换算比例', 'Coordinate frames and conversion')} style={{ display: 'flex', gap: 12, flexWrap: 'wrap' }}>
      <div style={{ flex: '1 1 190px', border: '1px solid var(--vs-border-panel)', borderRadius: 6, padding: 10 }}>
        <Typography.Text strong>{text('源坐标系（视觉）', 'Source frame (vision)')}</Typography.Text>
        <div>{text('坐标系', 'Frame')}：{sourceFrame || '-'}</div>
        <div>{text('源单位', 'Source unit')}：{sourceUnit}</div>
        <div>{text('样本范围 X', 'Sample X range')}：{frameSummary.visionRawRangeX} {sourceUnit}</div>
        <div>{text('样本范围 Y', 'Sample Y range')}：{frameSummary.visionRawRangeY} {sourceUnit}</div>
        <div>{text('换算后范围 X', 'Scaled X range')}：{frameSummary.visionScaledRangeX} {unit}</div>
        <div>{text('换算后范围 Y', 'Scaled Y range')}：{frameSummary.visionScaledRangeY} {unit}</div>
      </div>
      <div style={{ flex: '0 0 auto', minWidth: 170, border: '1px dashed var(--vs-border-panel)', borderRadius: 6, padding: 10, textAlign: 'center' }}>
        <Typography.Text strong>{text('换算比例', 'Conversion scale')}</Typography.Text>
        <div style={{ fontSize: 16, fontWeight: 600 }}>{frameSummary.scaleLabel}</div>
        <div>visionScale = {visionScale}</div>
        <div>{text('目标单位 / 源单位', 'Target unit / source unit')}</div>
        {frameSummary.unitMismatchUnscaled && (
          <div style={{ color: 'var(--vs-text-danger)' }}>{text('单位未换算：源单位 ≠ 目标单位且 visionScale=1', 'Unconverted: source unit ≠ target unit while visionScale=1')}</div>
        )}
      </div>
      <div style={{ flex: '1 1 190px', border: '1px solid var(--vs-border-panel)', borderRadius: 6, padding: 10 }}>
        <Typography.Text strong>{text('目标坐标系（机器人）', 'Target frame (robot)')}</Typography.Text>
        <div>{text('坐标系', 'Frame')}：{targetFrame}</div>
        <div>{text('目标单位', 'Target unit')}：{unit}</div>
        <div>{text('样本范围 X', 'Sample X range')}：{frameSummary.robotRangeX} {unit}</div>
        <div>{text('样本范围 Y', 'Sample Y range')}：{frameSummary.robotRangeY} {unit}</div>
        <div>{text('角度覆盖', 'Angular coverage')}：{robotCoverage.toFixed(1)}°</div>
      </div>
    </div>
  );
}

export function HandEyeNearCoincidentAlert({ pairs }: { pairs: NearCoincidentPair[] }) {
  const text = useText();
  if (pairs.length === 0) return null;
  const lines = pairs.map((pair) => {
    const kind = pair.robotNear && pair.visionNear
      ? text('机器人及视觉', 'robot and vision')
      : pair.robotNear ? text('机器人', 'robot') : text('视觉', 'vision');
    return text(`样本 #${pair.indexA} 与 #${pair.indexB} 的${kind}姿态近重合（机器人距离 ${pair.robotDistance.toFixed(3)}，角度差 ${pair.robotAngleDiffDeg.toFixed(2)}°；视觉距离 ${pair.visionDistance.toFixed(3)}，角度差 ${pair.visionAngleDiffDeg.toFixed(2)}°）`,
      `Samples #${pair.indexA} and #${pair.indexB} have near-coincident ${kind} poses (robot distance ${pair.robotDistance.toFixed(3)}, angle difference ${pair.robotAngleDiffDeg.toFixed(2)}°; vision distance ${pair.visionDistance.toFixed(3)}, angle difference ${pair.visionAngleDiffDeg.toFixed(2)}°)`);
  });
  return (
    <Alert type="warning" showIcon
      title={text(`发现 ${pairs.length} 组重复或近重合姿态`, `${pairs.length} duplicate or near-coincident pose pair(s) detected`)}
      description={<Space orientation="vertical" size={2}>{lines.map((line, index) => <span key={index}>{line}</span>)}</Space>} />
  );
}

type ResidualTableProps = {
  residuals: HandEyeResidualRow[];
  worstSampleIndex?: number;
  outlierIndices: number[];
  selectedForExclusion: number[];
  robustWeights: number[];
  onToggleExclusion: (index: number, checked: boolean) => void;
};

export function HandEyeResidualTable({
  residuals, worstSampleIndex, outlierIndices, selectedForExclusion, robustWeights, onToggleExclusion
}: ResidualTableProps) {
  const text = useText();
  const residualWeight = (row: HandEyeResidualRow) => {
    if (typeof row.robustWeight === 'number' && Number.isFinite(row.robustWeight)) return row.robustWeight;
    const weight = robustWeights[row.index];
    return typeof weight === 'number' && Number.isFinite(weight) ? weight : 1;
  };
  return (
    <Table size="small" pagination={false} rowKey="index" dataSource={residuals}
      rowClassName={(row) => (worstSampleIndex !== undefined && worstSampleIndex === row.index ? 'calibration-selected-row' : '')}
      columns={[
        {
          title: '', width: 36, render: (_: unknown, r: HandEyeResidualRow) => (
            <Checkbox checked={selectedForExclusion.includes(r.index)} onChange={(e) => onToggleExclusion(r.index, e.target.checked)}
              aria-label={text(`排除样本 ${r.index}`, `Exclude sample ${r.index}`)} />
          )
        },
        { title: '#', dataIndex: 'index', width: 48 },
        { title: text('平移残差', 'Translation residual'), render: (_: unknown, r: HandEyeResidualRow) => r.translationError.toFixed(4) },
        { title: text('角度残差°', 'Angle residual (°)'), render: (_: unknown, r: HandEyeResidualRow) => r.angleErrorDeg.toFixed(3) },
        {
          title: text('鲁棒权重', 'Robust weight'), width: 100, render: (_: unknown, r: HandEyeResidualRow) => {
            const weight = residualWeight(r);
            return <Tag color={weight <= 1e-12 ? 'red' : weight < 0.999 ? 'orange' : 'default'}>{weight.toFixed(3)}</Tag>;
          }
        },
        {
          title: text('留出平移误差', 'Held-out trans.'), render: (_: unknown, r: HandEyeResidualRow) => (
            typeof r.heldOutTranslationError === 'number' ? r.heldOutTranslationError.toFixed(4) : '-'
          )
        },
        {
          title: text('留出角度误差°', 'Held-out angle (°)'), render: (_: unknown, r: HandEyeResidualRow) => (
            typeof r.heldOutAngleErrorDeg === 'number' ? r.heldOutAngleErrorDeg.toFixed(3) : '-'
          )
        },
        { title: 'Robot', render: (_: unknown, r: HandEyeResidualRow) => `${r.robot.x}, ${r.robot.y}, ${r.robot.thetaDeg}` },
        { title: 'Vision', render: (_: unknown, r: HandEyeResidualRow) => `${r.vision.x}, ${r.vision.y}, ${r.vision.thetaDeg}` },
        {
          title: '', width: 150, render: (_: unknown, r: HandEyeResidualRow) => (
            <Space size={4}>
              {worstSampleIndex === r.index && <Tag color="red">{text('最差', 'Worst')}</Tag>}
              {outlierIndices.includes(r.index) && <Tag color="orange">{text('离群', 'Outlier')}</Tag>}
              {residualWeight(r) <= 1e-12 && <Tag color="red">{text('权重0', 'W=0')}</Tag>}
            </Space>
          )
        }
      ]} />
  );
}

type SamplePreviewProps = {
  samples: HandEyeSampleLike[];
  visionScale: number;
  unit: string;
  nearPairs: NearCoincidentPair[];
  duplicate: [number, number] | null;
  robotCoverage: number;
  visionCoverage: number;
};

export function HandEyeSamplePreview({
  samples, visionScale, unit, nearPairs, duplicate, robotCoverage, visionCoverage
}: SamplePreviewProps) {
  const text = useText();
  if (samples.length === 0) return null;

  const width = 560;
  const height = 230;
  const panelWidth = 260;
  const panelHeight = 190;
  const panelTop = 24;
  const flagged = new Set<number>();
  nearPairs.forEach((pair) => { flagged.add(pair.indexA); flagged.add(pair.indexB); });
  if (duplicate) { flagged.add(duplicate[0]); flagged.add(duplicate[1]); }

  const project = (points: Array<{ x: number; y: number; thetaDeg: number; index: number }>, offsetX: number) => {
    const xs = points.map((p) => p.x);
    const ys = points.map((p) => p.y);
    const minX = Math.min(...xs); const maxX = Math.max(...xs);
    const minY = Math.min(...ys); const maxY = Math.max(...ys);
    const spanX = Math.max(maxX - minX, 1e-6);
    const spanY = Math.max(maxY - minY, 1e-6);
    const scale = Math.min((panelWidth - 30) / spanX, (panelHeight - 30) / spanY);
    const centerX = (minX + maxX) / 2;
    const centerY = (minY + maxY) / 2;
    return points.map((p) => ({
      ...p,
      px: offsetX + panelWidth / 2 + (p.x - centerX) * scale,
      py: panelTop + panelHeight / 2 - (p.y - centerY) * scale
    }));
  };
  const robotPoints = project(samples.map((s, index) => ({ x: s.robotX, y: s.robotY, thetaDeg: s.robotThetaDeg, index })), 0);
  const visionPoints = project(samples.map((s, index) => ({ x: s.visionX * visionScale, y: s.visionY * visionScale, thetaDeg: s.visionThetaDeg, index })), panelWidth + 40);
  const renderPanel = (points: ReturnType<typeof project>, offsetX: number, title: string, color: string) => (
    <g>
      <rect x={offsetX} y={panelTop} width={panelWidth} height={panelHeight} rx={4} fill="var(--vs-bg-deep)" stroke="var(--vs-border-panel)" />
      <text x={offsetX + 8} y={16} fontSize={11} fill="var(--vs-text-secondary)">{title}</text>
      {points.map((p) => {
        const rad = p.thetaDeg * Math.PI / 180;
        const isFlagged = flagged.has(p.index);
        return (
          <g key={`${title}-${p.index}`}>
            {isFlagged && <circle cx={p.px} cy={p.py} r={7} fill="none" stroke="var(--vs-warn)" strokeWidth={1.5} strokeDasharray="3 2" />}
            <circle cx={p.px} cy={p.py} r={3} fill={isFlagged ? 'var(--vs-warn)' : color} />
            <line x1={p.px} y1={p.py} x2={p.px + Math.cos(rad) * 8} y2={p.py - Math.sin(rad) * 8} stroke={color} strokeWidth={1} />
            <text x={p.px + 5} y={p.py - 5} fontSize={9} fill="var(--vs-text-secondary)">{p.index}</text>
          </g>
        );
      })}
    </g>
  );

  const renderRing = (angles: number[], cx: number, cy: number, color: string, label: string) => {
    const coverage = angularCoverage(angles);
    const { startDeg, sweepDeg } = angularCoverageArc(angles);
    const radius = 38;
    const pt = (deg: number) => {
      const rad = deg * Math.PI / 180;
      return { x: cx + radius * Math.sin(rad), y: cy - radius * Math.cos(rad) };
    };
    const start = pt(startDeg);
    const end = pt(startDeg + sweepDeg);
    const largeArc = sweepDeg > 180 ? 1 : 0;
    const arcPath = sweepDeg >= 359.999 || sweepDeg <= 0.0001
      ? ''
      : `M ${start.x} ${start.y} A ${radius} ${radius} 0 ${largeArc} 1 ${end.x} ${end.y}`;
    return (
      <g key={label}>
        <circle cx={cx} cy={cy} r={radius} fill="none" stroke="var(--vs-border-panel)" strokeWidth={6} />
        {arcPath && <path d={arcPath} fill="none" stroke={color} strokeWidth={6} strokeLinecap="round" />}
        {sweepDeg >= 359.999 && <circle cx={cx} cy={cy} r={radius} fill="none" stroke={color} strokeWidth={6} />}
        {angles.map((angle, index) => {
          const dot = pt(((angle % 360) + 360) % 360);
          return <circle key={index} cx={dot.x} cy={dot.y} r={2.5} fill={color} />;
        })}
        <text x={cx} y={cy + 4} textAnchor="middle" fontSize={10} fill="var(--vs-text-secondary)">{`${coverage.toFixed(1)}°`}</text>
        <text x={cx} y={cy + radius + 18} textAnchor="middle" fontSize={11} fill="var(--vs-text-secondary)">{label}</text>
      </g>
    );
  };

  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 12 }}>
      <div>
        <Typography.Text type="secondary">{text('样本平面分布预览（箭头为 θ 方向，虚线圈标出重复或近重合姿态）', 'Sample planar distribution preview (arrows show θ; dashed rings mark duplicate or near-coincident poses)')}</Typography.Text>
        <svg width={width} height={height} role="img" aria-label={text('样本分布预览', 'Sample distribution preview')} style={{ display: 'block', maxWidth: '100%' }}>
          {renderPanel(robotPoints, 0, text(`机器人（${unit}）`, `Robot (${unit})`), 'var(--vs-text-brand)')}
          {renderPanel(visionPoints, panelWidth + 40, text(`视觉换算后（×${visionScale} → ${unit}）`, `Vision scaled (×${visionScale} → ${unit})`), 'var(--vs-status-success)')}
        </svg>
      </div>
      <div>
        <Typography.Text type="secondary">{text('角度跨度预览（圆环高亮为覆盖弧段，圆点为各样本 θ）', 'Angular span preview (ring highlight is the covered arc; dots are sample θ)')}</Typography.Text>
        <svg width={560} height={130} role="img" aria-label={text('角度跨度预览', 'Angular span preview')} style={{ display: 'block', maxWidth: '100%' }}>
          {renderRing(samples.map((s) => s.robotThetaDeg), 110, 58, 'var(--vs-text-brand)', text(`机器人角度覆盖 ${robotCoverage.toFixed(1)}°`, `Robot coverage ${robotCoverage.toFixed(1)}°`))}
          {renderRing(samples.map((s) => s.visionThetaDeg), 330, 58, 'var(--vs-status-success)', text(`视觉角度覆盖 ${visionCoverage.toFixed(1)}°`, `Vision coverage ${visionCoverage.toFixed(1)}°`))}
        </svg>
      </div>
    </div>
  );
}

type SolveMetricsProps = {
  result: Record<string, unknown>;
  unit: string;
  sampleCount: number;
  heldOutTranslationRms?: number;
  heldOutAngleRmsDeg?: number;
  outlierIndices: number[];
};

export function HandEyeSolveMetrics({
  result, unit, sampleCount, heldOutTranslationRms, heldOutAngleRmsDeg, outlierIndices
}: SolveMetricsProps) {
  const text = useText();
  const fitTranslation = typeof result.translationRms === 'number' ? result.translationRms : 0;
  return (
    <>
      <div style={{ display: 'flex', gap: 12, flexWrap: 'wrap' }}>
        <div style={{ flex: '1 1 240px', border: '1px solid var(--vs-border-panel)', borderRadius: 6, padding: 10 }}>
          <Typography.Text strong>{text('拟合误差（参与求解样本）', 'Fit error (samples used in solve)')}</Typography.Text>
          <div>{text('平移 RMS', 'Translation RMS')}：{Number(result.translationRms ?? 0).toFixed(4)} {unit}</div>
          <div>{text('角度 RMS', 'Angle RMS')}：{Number(result.angleRmsDeg ?? 0).toFixed(3)}°</div>
          <div>{text('最大平移 / 角度', 'Max translation / angle')}：{Number(result.maxTranslationError ?? 0).toFixed(4)} / {Number(result.maxAngleErrorDeg ?? 0).toFixed(3)}°</div>
        </div>
        <div style={{ flex: '1 1 240px', border: '1px solid var(--vs-border-panel)', borderRadius: 6, padding: 10 }}>
          <Typography.Text strong>{text('留出误差（未参与求解样本，泛化估计）', 'Held-out error (unseen samples, generalization)')}</Typography.Text>
          {heldOutTranslationRms != null && heldOutAngleRmsDeg != null ? (
            <>
              <div>{text('平移 RMS', 'Translation RMS')}：{heldOutTranslationRms.toFixed(4)} {unit}</div>
              <div>{text('角度 RMS', 'Angle RMS')}：{heldOutAngleRmsDeg.toFixed(3)}°</div>
              <div>{text('最大平移 / 角度', 'Max translation / angle')}：{Number(result.heldOutMaxTranslationError ?? 0).toFixed(4)} / {Number(result.heldOutMaxAngleErrorDeg ?? 0).toFixed(3)}°</div>
              <div>{text('验证方式', 'Method')}：{String(result.heldOutValidationMethod ?? (sampleCount <= 50 ? 'leaveOneOut' : 'kFold5'))} · {text('留出样本数', 'held-out samples')} {String(result.heldOutSampleCount ?? sampleCount)}</div>
            </>
          ) : (
            <Typography.Text type="secondary">{text('未提供（至少 5 对样本时计算留出误差）', 'Unavailable (requires at least 5 pose pairs)')}</Typography.Text>
          )}
        </div>
      </div>
      {heldOutTranslationRms != null && heldOutTranslationRms > Math.max(fitTranslation * 1.5, 1e-9) && (
        <Alert type="warning" showIcon
          title={text('留出误差明显高于拟合误差', 'Held-out error is much larger than fit error')}
          description={text('拟合误差只反映参与求解样本的残差，留出误差更接近对未见位姿的实际泛化。请检查鲁棒权重与异常样本编号，排除坏样本后并排对比两次解。',
            'Fit error only reflects samples used in the solve; held-out error is closer to real generalization on unseen poses. Check robust weights and outlier sample IDs, then exclude bad samples and compare both solutions side by side.')} />
      )}
      <Alert type="info" showIcon
        title={text('鲁棒权重与异常样本编号', 'Robust weights and outlier sample IDs')}
        description={text(`异常样本编号：[${outlierIndices.length ? outlierIndices.map((index) => `#${index}`).join(', ') : '无'}]。表格“鲁棒权重”列展示每个位姿对在加权求解中的权重（1 为完全保留，0 为已剔除）；可勾选样本后排除并重算，与基线解并排对比。`,
          `Outlier sample IDs: [${outlierIndices.length ? outlierIndices.map((index) => `#${index}`).join(', ') : 'none'}]. The robust-weight column shows each pose pair's weight (1 kept, 0 rejected). Select samples to exclude and re-solve to compare against the baseline side by side.`)} />
    </>
  );
}

type SolutionComparisonProps = {
  baseline: {
    result: Record<string, unknown>;
    samplesCount: number;
    excludedIndices: number[];
  };
  result: Record<string, unknown>;
  samplesCount: number;
  onRestore: () => void;
};

export function HandEyeSolutionComparison({ baseline, result, samplesCount, onRestore }: SolutionComparisonProps) {
  const text = useText();
  const before = baseline.result;
  const after = result;
  const beforePose = before.pose as { x: number; y: number; thetaDeg: number } | undefined;
  const afterPose = after.pose as { x: number; y: number; thetaDeg: number } | undefined;
  const toNumber = (value: unknown): number | undefined => {
    if (typeof value === 'number' && Number.isFinite(value)) return value;
    if (typeof value === 'string' && value.trim() !== '' && Number.isFinite(Number(value))) return Number(value);
    return undefined;
  };
  const fmt = (value: unknown, digits = 4) => {
    const valueNumber = toNumber(value);
    return valueNumber === undefined ? '-' : valueNumber.toFixed(digits);
  };
  const fmtDelta = (beforeValue: unknown, afterValue: unknown, digits = 4) => {
    const a = toNumber(beforeValue); const b = toNumber(afterValue);
    if (a === undefined || b === undefined) return '-';
    const delta = b - a;
    return `${delta >= 0 ? '+' : ''}${delta.toFixed(digits)}`;
  };
  const wrapDeg = (deg: number) => {
    let value = deg % 360;
    if (value > 180) value -= 360;
    if (value <= -180) value += 360;
    return value;
  };
  const outlierSampleText = (source: Record<string, unknown>) => {
    const indices = new Set<number>();
    if (source.outlierSampleIndex != null) {
      const value = Number(source.outlierSampleIndex);
      if (Number.isInteger(value)) indices.add(value);
    }
    try {
      const parsed = JSON.parse(String(source.outlierSampleIndicesJson ?? '[]')) as unknown[];
      if (Array.isArray(parsed)) parsed.forEach((value) => {
        const index = Number(value);
        if (Number.isInteger(index)) indices.add(index);
      });
    } catch { /* ignore malformed list */ }
    return indices.size === 0 ? text('无', 'none') : `#${[...indices].sort((a, b) => a - b).join(', #')}`;
  };
  const thetaDelta = beforePose && afterPose ? wrapDeg(afterPose.thetaDeg - beforePose.thetaDeg) : undefined;
  const metricRows = [
    { key: 'samples', metric: text('样本数', 'Samples'), before: String(baseline.samplesCount), after: String(samplesCount), delta: `-${baseline.excludedIndices.length}` },
    { key: 'excluded', metric: text('排除样本编号', 'Excluded sample IDs'), before: '-', after: baseline.excludedIndices.length ? `#${baseline.excludedIndices.join(', #')}` : '-', delta: '' },
    { key: 'poseX', metric: text('位姿 X', 'Pose X'), before: fmt(beforePose?.x), after: fmt(afterPose?.x), delta: fmtDelta(beforePose?.x, afterPose?.x) },
    { key: 'poseY', metric: text('位姿 Y', 'Pose Y'), before: fmt(beforePose?.y), after: fmt(afterPose?.y), delta: fmtDelta(beforePose?.y, afterPose?.y) },
    {
      key: 'poseTheta', metric: text('位姿 θ°', 'Pose θ (°)'),
      before: fmt(beforePose?.thetaDeg, 3), after: fmt(afterPose?.thetaDeg, 3),
      delta: thetaDelta === undefined ? '-' : `${thetaDelta >= 0 ? '+' : ''}${thetaDelta.toFixed(3)}`
    },
    { key: 'fitTranslation', metric: text('拟合平移 RMS', 'Fit translation RMS'), before: fmt(before.translationRms), after: fmt(after.translationRms), delta: fmtDelta(before.translationRms, after.translationRms) },
    { key: 'fitAngle', metric: text('拟合角度 RMS°', 'Fit angle RMS (°)'), before: fmt(before.angleRmsDeg, 3), after: fmt(after.angleRmsDeg, 3), delta: fmtDelta(before.angleRmsDeg, after.angleRmsDeg, 3) },
    { key: 'heldTranslation', metric: text('留出平移 RMS', 'Held-out translation RMS'), before: fmt(before.heldOutTranslationRms), after: fmt(after.heldOutTranslationRms), delta: fmtDelta(before.heldOutTranslationRms, after.heldOutTranslationRms) },
    { key: 'heldAngle', metric: text('留出角度 RMS°', 'Held-out angle RMS (°)'), before: fmt(before.heldOutAngleRmsDeg, 3), after: fmt(after.heldOutAngleRmsDeg, 3), delta: fmtDelta(before.heldOutAngleRmsDeg, after.heldOutAngleRmsDeg, 3) },
    { key: 'maxTranslation', metric: text('最大平移误差', 'Max translation error'), before: fmt(before.maxTranslationError), after: fmt(after.maxTranslationError), delta: fmtDelta(before.maxTranslationError, after.maxTranslationError) },
    { key: 'maxAngle', metric: text('最大角度误差°', 'Max angle error (°)'), before: fmt(before.maxAngleErrorDeg, 3), after: fmt(after.maxAngleErrorDeg, 3), delta: fmtDelta(before.maxAngleErrorDeg, after.maxAngleErrorDeg, 3) },
    { key: 'usedSamples', metric: text('有效样本数', 'Used samples'), before: fmt(before.usedSampleCount, 0), after: fmt(after.usedSampleCount, 0), delta: fmtDelta(before.usedSampleCount, after.usedSampleCount, 0) },
    { key: 'outliers', metric: text('异常样本编号', 'Outlier sample IDs'), before: outlierSampleText(before), after: outlierSampleText(after), delta: '' },
    {
      key: 'condition', metric: text('条件数', 'Condition number'),
      before: toNumber(before.conditionNumber) !== undefined ? Number(before.conditionNumber).toExponential(2) : '-',
      after: toNumber(after.conditionNumber) !== undefined ? Number(after.conditionNumber).toExponential(2) : '-',
      delta: ''
    }
  ];
  return (
    <div data-testid="handeye-solve-compare">
      <Alert type="info" showIcon style={{ marginBottom: 8 }}
        title={text('两次解并排对比', 'Side-by-side comparison of two solutions')}
        description={text(`已排除样本 #${baseline.excludedIndices.join(', #')} 后重新求解：左列为排除前基线解，右列为排除后本次解。`,
          `Re-solved after excluding sample(s) #${baseline.excludedIndices.join(', #')}: left is the pre-exclusion baseline, right is the current solution.`)} />
      <Table size="small" pagination={false} bordered rowKey="key" dataSource={metricRows}
        columns={[
          { title: text('指标', 'Metric'), dataIndex: 'metric' },
          { title: text('排除前（基线）', 'Before exclusion (baseline)'), dataIndex: 'before' },
          { title: text('排除后（本次）', 'After exclusion (current)'), dataIndex: 'after' },
          { title: text('变化', 'Delta'), dataIndex: 'delta' }
        ]} />
      <Button size="small" style={{ marginTop: 8 }} onClick={onRestore}>{text('恢复排除前样本与解', 'Restore pre-exclusion samples & solution')}</Button>
    </div>
  );
}
