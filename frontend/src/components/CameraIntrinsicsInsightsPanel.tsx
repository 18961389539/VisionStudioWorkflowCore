import { useCallback, useMemo, useState } from 'react';
import { Alert, Button, Input, InputNumber, Select, Space, Table, Tag, Typography } from 'antd';
import { useI18n } from '../i18n/provider';
import {
  normalizeWorkingProfile,
  parseJsonField,
  pickField,
  workingProfileComplete,
  type CameraWorkingProfile,
  type CandidateComparison,
  type CandidateReport,
  type CoverageBlindCell,
  type CoverageViewStat,
  type HeldOutReport,
  type HeldOutViewReport,
  type SensorCoverageReport
} from '../domain/cameraIntrinsicsInsights';

export type IntrinsicsSolveOptions = {
  heldOutViewIndices: string;
  zoneEdgeRatio: number;
  maxHeldOutEdgeRms: number;
  compareCandidates: boolean;
  coverageGridColumns: number;
  coverageGridRows: number;
};

export const DEFAULT_INTRINSICS_SOLVE_OPTIONS: IntrinsicsSolveOptions = {
  heldOutViewIndices: '',
  zoneEdgeRatio: 0.6,
  maxHeldOutEdgeRms: 0,
  compareCandidates: false,
  coverageGridColumns: 12,
  coverageGridRows: 9
};

function formatNumber(value: unknown, digits = 4): string {
  if (value === null || value === undefined || value === '') return '-';
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed.toFixed(digits) : '-';
}

function formatPercent(value: unknown): string {
  if (value === null || value === undefined) return '-';
  const parsed = Number(value);
  return Number.isFinite(parsed) ? `${(parsed * 100).toFixed(1)}%` : '-';
}

function sameWorkingProfile(left?: CameraWorkingProfile | null, right?: CameraWorkingProfile | null): boolean {
  const a = normalizeWorkingProfile(left);
  const b = normalizeWorkingProfile(right);
  return Boolean(a && b) && JSON.stringify(a) === JSON.stringify(b);
}

function defaultWorkingProfile(lensType: CameraWorkingProfile['lensType'], width: number, height: number): CameraWorkingProfile {
  return {
    workingMode: '',
    roiMode: 'fullSensor',
    roiOffsetX: 0,
    roiOffsetY: 0,
    roiWidth: width,
    roiHeight: height,
    imageWidth: width,
    imageHeight: height,
    lensType,
    lensSetting: '',
    lensFocalLengthMm: null,
    lensWorkingDistanceMm: null,
    telecentricMagnification: null,
    pixelSizeUm: null,
    note: null
  };
}

export function IntrinsicsSolveOptionsFields({ value, onChange, viewCount }: {
  value: IntrinsicsSolveOptions;
  onChange: (next: IntrinsicsSolveOptions) => void;
  viewCount: number;
}) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const update = (patch: Partial<IntrinsicsSolveOptions>) => onChange({ ...value, ...patch });
  return (
    <Space orientation="vertical" style={{ width: '100%' }} size="small">
      <Space wrap>
        <Space.Compact>
          <Space.Addon>{text('留出视图索引', 'Held-out view indices')}</Space.Addon>
          <Input style={{ width: 200 }} value={value.heldOutViewIndices}
            onChange={(event) => update({ heldOutViewIndices: event.target.value })}
            placeholder={text('例如 6,7（留空=全部参与拟合）', 'e.g. 6,7 (blank = fit all views)')} />
        </Space.Compact>
        <Space.Compact>
          <Space.Addon>{text('边缘分区阈值', 'Edge zone ratio')}</Space.Addon>
          <InputNumber min={0.05} max={1} step={0.05} value={value.zoneEdgeRatio}
            onChange={(next) => update({ zoneEdgeRatio: Number(next ?? 0.6) })} />
        </Space.Compact>
        <Space.Compact>
          <Space.Addon>{text('留出边缘 RMS 上限', 'Max held-out edge RMS')}</Space.Addon>
          <InputNumber min={0} max={100} step={0.1} value={value.maxHeldOutEdgeRms}
            onChange={(next) => update({ maxHeldOutEdgeRms: Number(next ?? 0) })} />
        </Space.Compact>
        <Space.Compact>
          <Space.Addon>{text('覆盖网格列', 'Coverage cols')}</Space.Addon>
          <InputNumber min={2} max={128} value={value.coverageGridColumns}
            onChange={(next) => update({ coverageGridColumns: Number(next ?? 12) })} />
        </Space.Compact>
        <Space.Compact>
          <Space.Addon>{text('覆盖网格行', 'Coverage rows')}</Space.Addon>
          <InputNumber min={2} max={128} value={value.coverageGridRows}
            onChange={(next) => update({ coverageGridRows: Number(next ?? 9) })} />
        </Space.Compact>
        <Select style={{ width: 280 }} value={value.compareCandidates ? 'yes' : 'no'}
          onChange={(next) => update({ compareCandidates: next === 'yes' })}
          options={[
            { value: 'no', label: text('不对比候选镜头模型', 'Do not compare lens candidates') },
            { value: 'yes', label: text('对比针孔 / 鱼眼 / 远心候选（仅报告）', 'Compare pinhole / fisheye / telecentric (report only)') }
          ]} />
      </Space>
      <Typography.Text type="secondary">
        {text(`留出视图不参与拟合，只用拟合模型计算中心/边缘分区残差（当前启用 ${viewCount} 张视图，索引从 0 开始）。候选对比只报告误差与视场覆盖，不会自动替换所选镜头模型。`,
          `Held-out views are excluded from fitting and scored with the fitted model using center/edge zone residuals (${viewCount} enabled views, 0-based indexes). Candidate comparison reports error and field coverage only and never replaces the selected lens model.`)}
      </Typography.Text>
    </Space>
  );
}

export function CameraWorkingProfileFields({ value, onChange, lensType, defaultWidth, defaultHeight, telecentricMagnification, telecentricPixelSizeUm }: {
  value?: CameraWorkingProfile;
  onChange: (profile: CameraWorkingProfile) => void;
  lensType: CameraWorkingProfile['lensType'];
  defaultWidth?: number | null;
  defaultHeight?: number | null;
  telecentricMagnification?: number;
  telecentricPixelSizeUm?: number;
}) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const width = defaultWidth && defaultWidth >= 16 ? defaultWidth : value?.imageWidth ?? 0;
  const height = defaultHeight && defaultHeight >= 16 ? defaultHeight : value?.imageHeight ?? 0;
  const base = value ?? defaultWorkingProfile(lensType, width, height);
  const profile: CameraWorkingProfile = {
    ...base,
    lensType,
    imageWidth: width || base.imageWidth,
    imageHeight: height || base.imageHeight,
    roiWidth: width || base.roiWidth,
    roiHeight: height || base.roiHeight
  };
  const complete = workingProfileComplete(profile);
  const update = (patch: Partial<CameraWorkingProfile>) => {
    const next: CameraWorkingProfile = { ...profile, ...patch, lensType };
    if (next.lensType === 'telecentric') {
      if (next.telecentricMagnification == null && telecentricMagnification != null) next.telecentricMagnification = telecentricMagnification;
      if (next.pixelSizeUm == null && telecentricPixelSizeUm != null) next.pixelSizeUm = telecentricPixelSizeUm;
    }
    if (next.roiMode === 'fullSensor') {
      next.roiOffsetX = 0;
      next.roiOffsetY = 0;
    }
    next.roiWidth = next.imageWidth;
    next.roiHeight = next.imageHeight;
    onChange(next);
  };
  return (
    <Space orientation="vertical" style={{ width: '100%' }} size="small">
      <Space wrap>
        <Space.Compact>
          <Space.Addon>{text('工作模式', 'Working mode')}</Space.Addon>
          <Input style={{ width: 190 }} maxLength={64} value={profile.workingMode}
            placeholder={text('例如 freeRun / softwareTrigger', 'e.g. freeRun / softwareTrigger')}
            onChange={(event) => update({ workingMode: event.target.value })} />
        </Space.Compact>
        <Space.Compact>
          <Space.Addon>{text('镜头设置', 'Lens setting')}</Space.Addon>
          <Input style={{ width: 240 }} maxLength={256} value={profile.lensSetting}
            placeholder={text('例如 12mm F4 / 0.5x 远心', 'e.g. 12mm F4 / 0.5x telecentric')}
            onChange={(event) => update({ lensSetting: event.target.value })} />
        </Space.Compact>
        <Select style={{ width: 190 }} value={profile.lensType} disabled options={[
          { value: 'pinhole', label: text('镜头类型：针孔', 'Lens type: pinhole') },
          { value: 'fisheye', label: text('镜头类型：鱼眼', 'Lens type: fisheye') },
          { value: 'telecentric', label: text('镜头类型：远心', 'Lens type: telecentric') }
        ]} />
        <Select style={{ width: 200 }} value={profile.roiMode} onChange={(next) => update({ roiMode: next })} options={[
          { value: 'fullSensor', label: text('ROI：全传感器', 'ROI: full sensor') },
          { value: 'roi', label: text('ROI：感兴趣区域', 'ROI: region of interest') },
          { value: 'crop', label: text('ROI：裁切', 'ROI: crop') }
        ]} />
      </Space>
      <Space wrap>
        <Space.Compact><Space.Addon>{text('图像宽', 'Image width')}</Space.Addon><InputNumber min={16} max={32768} value={profile.imageWidth || undefined} disabled={width >= 16} onChange={(next) => update({ imageWidth: Number(next ?? 0) })} /></Space.Compact>
        <Space.Compact><Space.Addon>{text('图像高', 'Image height')}</Space.Addon><InputNumber min={16} max={32768} value={profile.imageHeight || undefined} disabled={height >= 16} onChange={(next) => update({ imageHeight: Number(next ?? 0) })} /></Space.Compact>
        <Space.Compact><Space.Addon>{text('ROI 偏移 X', 'ROI offset X')}</Space.Addon><InputNumber min={0} value={profile.roiOffsetX} disabled={profile.roiMode === 'fullSensor'} onChange={(next) => update({ roiOffsetX: Number(next ?? 0) })} /></Space.Compact>
        <Space.Compact><Space.Addon>{text('ROI 偏移 Y', 'ROI offset Y')}</Space.Addon><InputNumber min={0} value={profile.roiOffsetY} disabled={profile.roiMode === 'fullSensor'} onChange={(next) => update({ roiOffsetY: Number(next ?? 0) })} /></Space.Compact>
        <Space.Compact><Space.Addon>{text('ROI 宽', 'ROI width')}</Space.Addon><InputNumber min={16} max={32768} value={profile.roiWidth || undefined} disabled /></Space.Compact>
        <Space.Compact><Space.Addon>{text('ROI 高', 'ROI height')}</Space.Addon><InputNumber min={16} max={32768} value={profile.roiHeight || undefined} disabled /></Space.Compact>
      </Space>
      <Typography.Text type="secondary">{text('图像与 ROI 宽高由标定图像决定，必须与标定分辨率一致；ROI 偏移用于记录裁切区域在原传感器中的位置。', 'Image and ROI width/height come from the calibration images and must match the calibrated resolution; ROI offsets record where the crop sits on the full sensor.')}</Typography.Text>
      <Space wrap>
        <Space.Compact><Space.Addon>{text('焦距 mm', 'Focal length mm')}</Space.Addon><InputNumber min={0.1} max={10000} step={0.1} value={profile.lensFocalLengthMm ?? undefined} onChange={(next) => update({ lensFocalLengthMm: next == null ? null : Number(next) })} /></Space.Compact>
        <Space.Compact><Space.Addon>{text('工作距离 mm', 'Working distance mm')}</Space.Addon><InputNumber min={0.1} max={100000} step={0.1} value={profile.lensWorkingDistanceMm ?? undefined} onChange={(next) => update({ lensWorkingDistanceMm: next == null ? null : Number(next) })} /></Space.Compact>
        {profile.lensType === 'telecentric' && <>
          <Space.Compact><Space.Addon>{text('远心倍率', 'Magnification')}</Space.Addon><InputNumber min={0.001} max={10} step={0.01} value={profile.telecentricMagnification ?? undefined} onChange={(next) => update({ telecentricMagnification: next == null ? null : Number(next) })} /></Space.Compact>
          <Space.Compact><Space.Addon>{text('像元尺寸 μm', 'Pixel size μm')}</Space.Addon><InputNumber min={0.1} max={100} step={0.01} value={profile.pixelSizeUm ?? undefined} onChange={(next) => update({ pixelSizeUm: next == null ? null : Number(next) })} /></Space.Compact>
        </>}
        <Space.Compact style={{ width: 300 }}><Space.Addon>{text('备注', 'Note')}</Space.Addon><Input maxLength={500} value={profile.note ?? ''} onChange={(event) => update({ note: event.target.value || null })} /></Space.Compact>
      </Space>
      <Alert type={complete ? 'success' : 'warning'} showIcon
        title={complete
          ? text('相机工作配置完整：求解后会写入标定模型，并在发布前复核分辨率与镜头类型', 'Camera working profile is complete: it is embedded in the calibration model and re-checked against resolution and lens type before publishing')
          : text('相机工作配置不完整：发布内参资产前需填写工作模式、镜头设置、分辨率与 ROI，远心还需倍率与像元尺寸', 'Camera working profile is incomplete: publishing requires working mode, lens setting, resolution and ROI; telecentric also needs magnification and pixel size')} />
    </Space>
  );
}

export function WorkingProfileSummary({ profile, solvedProfile, onEdit }: {
  profile?: CameraWorkingProfile;
  solvedProfile?: CameraWorkingProfile;
  onEdit?: () => void;
}) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const complete = workingProfileComplete(profile);
  const embedded = complete && sameWorkingProfile(profile, solvedProfile);
  if (!profile || !complete) {
    return <Alert type="warning" showIcon
      title={text('发布前需要完整的相机工作配置', 'A complete camera working profile is required before publishing')}
      description={text('请返回求解步骤填写相机工作模式、ROI／裁切、分辨率和镜头设置，再重新求解，使配置写入标定模型。', 'Go back to the solve step, fill in the camera working mode, ROI/crop, resolution and lens settings, then solve again so the profile is embedded in the model.')}
      action={onEdit ? <Button size="small" onClick={onEdit}>{text('填写工作配置', 'Fill working profile')}</Button> : undefined} />;
  }
  if (!embedded) {
    return <Alert type="warning" showIcon
      title={text('工作配置尚未写入当前标定模型', 'The working profile is not embedded in the current model yet')}
      description={text('返回求解步骤重新求解后，工作配置才会随模型保存并允许发布。', 'Solve again from the solve step so the profile is saved with the model and publishing is allowed.')}
      action={onEdit ? <Button size="small" onClick={onEdit}>{text('重新求解', 'Re-solve')}</Button> : undefined} />;
  }
  return <Alert type="success" showIcon
    title={text('已记录相机工作配置', 'Camera working profile recorded')}
    description={`${profile.workingMode} · ${profile.roiMode} · ${profile.imageWidth}×${profile.imageHeight} · ${profile.lensType} · ${profile.lensSetting}`} />;
}

function CoverageHeatmap({ heatmap, columns, rows, edgeBlindCells }: {
  heatmap?: number[][];
  columns: number;
  rows: number;
  edgeBlindCells?: CoverageBlindCell[];
}) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  if (!heatmap || heatmap.length === 0 || columns < 1 || rows < 1) return null;
  const edgeSet = new Set<string>();
  if (edgeBlindCells) {
    for (const cell of edgeBlindCells) edgeSet.add(`${cell.column}:${cell.row}`);
  } else {
    for (let rowIndex = 0; rowIndex < heatmap.length; rowIndex += 1) {
      const row = heatmap[rowIndex] ?? [];
      for (let columnIndex = 0; columnIndex < row.length; columnIndex += 1) {
        const edge = rowIndex === 0 || columnIndex === 0 || rowIndex === heatmap.length - 1 || columnIndex === row.length - 1;
        if (edge && Number(row[columnIndex] ?? 0) <= 0) edgeSet.add(`${columnIndex}:${rowIndex}`);
      }
    }
  }
  return (
    <div style={{ display: 'grid', gridTemplateColumns: `repeat(${columns}, minmax(10px, 1fr))`, gap: 2, maxWidth: 540 }}>
      {heatmap.map((row, rowIndex) => row.map((raw, columnIndex) => {
        const value = Math.max(0, Math.min(1, Number(raw) || 0));
        const blindEdge = edgeSet.has(`${columnIndex}:${rowIndex}`);
        return (
          <div key={`${rowIndex}:${columnIndex}`}
            title={text(`列 ${columnIndex} · 行 ${rowIndex} · 覆盖 ${value.toFixed(2)}${blindEdge ? ' · 边缘盲区' : ''}`, `col ${columnIndex} · row ${rowIndex} · coverage ${value.toFixed(2)}${blindEdge ? ' · edge blind' : ''}`)}
            style={{ aspectRatio: '1 / 1', position: 'relative', background: 'var(--vs-bg-card)', border: `1px solid ${blindEdge ? 'var(--vs-danger)' : 'var(--vs-border-panel)'}` }}>
            <div style={{ position: 'absolute', inset: 0, background: 'var(--vs-accent)', opacity: 0.06 + value * 0.86 }} />
          </div>
        );
      }))}
    </div>
  );
}

export function IntrinsicsInsightsPanel({ summary }: { summary?: Record<string, unknown> }) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [viewIndex, setViewIndex] = useState('all');
  const coverage = useMemo(() => parseJsonField<SensorCoverageReport>(pickField(summary, 'coverageHeatmapJson', 'CoverageHeatmapJson')), [summary]);
  const heldOut = useMemo(() => parseJsonField<HeldOutReport>(pickField(summary, 'heldOutReportJson', 'HeldOutReportJson')), [summary]);
  const comparison = useMemo(() => parseJsonField<CandidateComparison>(pickField(summary, 'candidateComparisonJson', 'CandidateComparisonJson')), [summary]);
  if (!summary) return null;
  const viewStats = coverage?.views ?? [];
  const selectedView = viewIndex === 'all' ? undefined : viewStats.find((view) => String(view.index) === viewIndex);
  const activeHeatmap = selectedView?.heatmap ?? coverage?.heatmap;
  const gridColumns = coverage?.gridColumns ?? activeHeatmap?.[0]?.length ?? 0;
  const gridRows = coverage?.gridRows ?? activeHeatmap?.length ?? 0;
  return (
    <Space orientation="vertical" style={{ width: '100%' }} size="middle">
      {coverage && (
        <div>
          <Typography.Title level={5} style={{ marginTop: 0 }}>{text('传感器覆盖热图与边缘盲区', 'Sensor coverage heatmap and edge blind zones')}</Typography.Title>
          <Space wrap style={{ marginBottom: 8 }}>
            <Tag color="blue">{text('网格', 'Grid')} {coverage.gridColumns}×{coverage.gridRows}</Tag>
            <Tag>{text('总覆盖率', 'Covered ratio')} {formatPercent(coverage.coveredRatio)}</Tag>
            <Tag color={coverage.edgeCoverageRatio >= 0.8 ? 'green' : 'gold'}>{text('边缘覆盖率', 'Edge coverage')} {formatPercent(coverage.edgeCoverageRatio)}</Tag>
            <Tag color={coverage.blindCells.length ? 'gold' : 'green'}>{text('盲区格数', 'Blind cells')} {coverage.blindCells.length}</Tag>
            <Tag color={coverage.edgeBlindCells.length ? 'red' : 'green'}>{text('边缘盲区格数', 'Edge blind cells')} {coverage.edgeBlindCells.length}</Tag>
            <Select size="small" style={{ width: 220 }} value={viewIndex} onChange={setViewIndex} options={[
              { value: 'all', label: text('全部视图汇总热图', 'Aggregate heatmap (all views)') },
              ...viewStats.map((view) => ({
                value: String(view.index),
                label: text(`视图 ${view.index}（边缘盲区 ${view.edgeBlindCellCount}）`, `View ${view.index} (edge blind ${view.edgeBlindCellCount})`)
              }))
            ]} />
          </Space>
          <CoverageHeatmap heatmap={activeHeatmap} columns={gridColumns} rows={gridRows}
            edgeBlindCells={selectedView ? undefined : coverage.edgeBlindCells} />
          {coverage.edgeBlindCells.length > 0 && (
            <div style={{ marginTop: 8 }}>
              <Typography.Text type="secondary">{text('汇总边缘盲区单元格（列,行）：', 'Aggregate edge blind cells (col,row): ')}</Typography.Text>
              <Space wrap size={4} style={{ marginTop: 4 }}>
                {coverage.edgeBlindCells.slice(0, 36).map((cell) => <Tag key={`${cell.column}:${cell.row}`} color="red">{`${cell.column},${cell.row}`}</Tag>)}
                {coverage.edgeBlindCells.length > 36 && <Tag>+{coverage.edgeBlindCells.length - 36}</Tag>}
              </Space>
            </div>
          )}
          {viewStats.length > 0 && (
            <Table<CoverageViewStat> size="small" pagination={false} rowKey={(row) => String(row.index)} dataSource={viewStats} scroll={{ x: 760, y: 240 }} style={{ marginTop: 8 }}
              columns={[
                { title: text('视图', 'View'), dataIndex: 'index', width: 60 },
                { title: text('角点数', 'Points'), width: 76, render: (_: unknown, row: CoverageViewStat) => row.pointCount },
                { title: text('覆盖格', 'Covered'), width: 90, render: (_: unknown, row: CoverageViewStat) => `${row.coveredCells}/${row.coveredCells + row.blindCellCount}` },
                { title: text('边缘覆盖格', 'Edge covered'), width: 110, render: (_: unknown, row: CoverageViewStat) => `${row.edgeCoveredCells}/${row.edgeCoveredCells + row.edgeBlindCellCount}` },
                { title: text('边缘盲区', 'Edge blind'), width: 90, render: (_: unknown, row: CoverageViewStat) => <Tag color={row.edgeBlindCellCount ? 'red' : 'green'}>{row.edgeBlindCellCount}</Tag> },
                { title: text('覆盖率', 'Covered ratio'), width: 100, render: (_: unknown, row: CoverageViewStat) => formatPercent(row.coveredRatio) },
                { title: text('边缘覆盖率', 'Edge coverage'), width: 110, render: (_: unknown, row: CoverageViewStat) => formatPercent(row.edgeCoverageRatio) }
              ]} />
          )}
        </div>
      )}
      {heldOut && (
        <div>
          <Typography.Title level={5} style={{ marginTop: 0 }}>{text('留出视图中心 / 边缘分区残差', 'Held-out view center / edge zone residuals')}</Typography.Title>
          <Space wrap style={{ marginBottom: 8 }}>
            <Tag color="blue">{text('留出视图', 'Held-out views')} {heldOut.heldOutViewIndices.join(', ')}</Tag>
            <Tag>{text('拟合视图数', 'Training views')} {heldOut.trainingViewCount}</Tag>
            <Tag>{text('边缘分区阈值', 'Edge ratio')} {formatNumber(heldOut.edgeRatio, 2)}</Tag>
            <Tag>{text('整体 RMS', 'Overall RMS')} {formatNumber(heldOut.aggregate?.overallRms)}</Tag>
            <Tag>{text('中心区 RMS', 'Center RMS')} {formatNumber(heldOut.aggregate?.center?.rms)}</Tag>
            <Tag color={(heldOut.aggregate?.edge?.rms ?? 0) > (heldOut.aggregate?.center?.rms ?? 0) ? 'gold' : 'green'}>{text('边缘区 RMS', 'Edge RMS')} {formatNumber(heldOut.aggregate?.edge?.rms)}</Tag>
            <Tag>{text('边缘/中心比', 'Edge/center ratio')} {formatNumber(heldOut.aggregate?.edgeToCenterRatio, 3)}</Tag>
            {heldOut.aggregate?.worstEdgeViewIndex != null && (
              <Tag color="red">{text('最差边缘视图', 'Worst edge view')} {heldOut.aggregate.worstEdgeViewIndex}（{formatNumber(heldOut.aggregate.worstEdgeRms)} px）</Tag>
            )}
          </Space>
          <Table<HeldOutViewReport> size="small" pagination={false} rowKey={(row) => String(row.index)} dataSource={heldOut.views} scroll={{ x: 760 }}
            columns={[
              { title: text('视图', 'View'), dataIndex: 'index', width: 60 },
              { title: text('可用', 'Available'), width: 80, render: (_: unknown, row: HeldOutViewReport) => row.available ? <Tag color="green">{text('是', 'Yes')}</Tag> : <Tag color="red">{text('否', 'No')}</Tag> },
              { title: text('方法', 'Method'), width: 120, render: (_: unknown, row: HeldOutViewReport) => row.method ?? '-' },
              { title: text('点数', 'Points'), width: 70, render: (_: unknown, row: HeldOutViewReport) => row.pointCount ?? '-' },
              { title: text('整体 RMS', 'Overall RMS'), width: 100, render: (_: unknown, row: HeldOutViewReport) => formatNumber(row.overallRms) },
              { title: text('中心区 RMS', 'Center RMS'), width: 110, render: (_: unknown, row: HeldOutViewReport) => formatNumber(row.center?.rms) },
              { title: text('边缘区 RMS', 'Edge RMS'), width: 110, render: (_: unknown, row: HeldOutViewReport) => formatNumber(row.edge?.rms) },
              { title: text('说明', 'Note'), render: (_: unknown, row: HeldOutViewReport) => row.reason ?? '-' }
            ]} />
        </div>
      )}
      {comparison && (
        <div>
          <Typography.Title level={5} style={{ marginTop: 0 }}>{text('镜头候选对比（仅报告，不自动替换模型）', 'Lens candidate comparison (report only, no automatic model switch)')}</Typography.Title>
          <Alert type="info" showIcon style={{ marginBottom: 8 }}
            title={text(`当前选用模型：${comparison.selectedCameraModel}；候选对比仅报告误差与视场覆盖，不会自动替换镜头模型。`, `Selected model: ${comparison.selectedCameraModel}; candidate comparison reports error and field coverage only and never replaces the lens model.`)}
            description={comparison.note} />
          <Table<CandidateReport> size="small" pagination={false} rowKey={(row) => row.cameraModel} dataSource={comparison.candidates} scroll={{ x: 1100 }}
            columns={[
              { title: text('候选模型', 'Candidate'), width: 150, render: (_: unknown, row: CandidateReport) => <Space size={4}><span>{row.cameraModel}</span>{row.selected && <Tag color="blue">{text('当前', 'Selected')}</Tag>}{!row.available && <Tag color="red">{text('失败', 'Failed')}</Tag>}</Space> },
              { title: text('整体 RMS', 'Overall RMS'), width: 100, render: (_: unknown, row: CandidateReport) => formatNumber(row.rms) },
              { title: text('最差视图 RMS', 'Worst view RMS'), width: 115, render: (_: unknown, row: CandidateReport) => formatNumber(row.worstViewRms) },
              { title: text('中心区 RMS', 'Center RMS'), width: 105, render: (_: unknown, row: CandidateReport) => formatNumber(row.center?.rms) },
              { title: text('边缘区 RMS', 'Edge RMS'), width: 105, render: (_: unknown, row: CandidateReport) => formatNumber(row.edge?.rms) },
              { title: text('留出整体 RMS', 'Held-out overall'), width: 115, render: (_: unknown, row: CandidateReport) => formatNumber(row.heldOutOverallRms) },
              { title: text('留出边缘 RMS', 'Held-out edge'), width: 115, render: (_: unknown, row: CandidateReport) => formatNumber(row.heldOutEdgeRms) },
              { title: text('视场覆盖', 'FOV coverage'), width: 100, render: (_: unknown, row: CandidateReport) => formatPercent(row.fovCoverageRatio) },
              { title: text('传感器角点覆盖', 'Sensor corner coverage'), width: 130, render: (_: unknown, row: CandidateReport) => formatPercent(row.sensorCornerCoverageRatio) },
              { title: text('镜头模型', 'Lens model'), width: 140, render: (_: unknown, row: CandidateReport) => row.lensModel ?? '-' },
              { title: text('错误', 'Error'), render: (_: unknown, row: CandidateReport) => row.error ?? '-' }
            ]} />
        </div>
      )}
    </Space>
  );
}
