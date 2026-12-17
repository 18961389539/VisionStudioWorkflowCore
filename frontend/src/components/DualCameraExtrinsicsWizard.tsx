import { useMemo, useState } from 'react';
import { Alert, Button, Checkbox, Input, InputNumber, Select, Space, Table, Tag, Typography } from 'antd';
import { apiJson } from '../services/apiClient';
import { calibration } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type Vec3 = { x: number; y: number; z: number };
type BoardPose = Vec3 & { distance: number; rotationDeg: number };

export type SyncPairPreview = {
  index: number;
  frameA: number | null;
  frameB: number | null;
  frameDelta: number | null;
  timeDelta: number | null;
};

export type SyncPairDiagnostic = SyncPairPreview & {
  timestampA: number | null;
  timestampB: number | null;
  boardPoseA: BoardPose;
  boardPoseB: BoardPose;
  pairBaseline: number;
  translationError: number;
  rotationErrorDeg: number;
  boardDisagreementTranslation: number;
  boardDisagreementRotationDeg: number;
  role: string;
  suspectedMismatch: boolean;
  mismatchReasons: string[];
};

type AxisDirection = {
  baseline: number;
  translation: Vec3;
  axis: Vec3;
  axisDefined: boolean;
  rotationAxis: Vec3;
  rotationDeg: number;
};

export type AxisBaseline = {
  unit: string;
  sourceFrame: string;
  targetFrame: string;
  aToB: AxisDirection;
  bToA: AxisDirection;
};

type HeldOutPair = {
  index: number;
  reprojectionAvailable: boolean;
  reprojectionRmsA: number | null;
  reprojectionRmsB: number | null;
  dualViewRms: number | null;
  scaleDeviation: number | null;
  scaleBasis: string;
};

export type HeldOutReport = {
  heldOutPairCount: number;
  reprojectionAvailable: boolean;
  reprojectionRms: number | null;
  scaleDeviation: number | null;
  scaleBasis: string;
  pairs: HeldOutPair[];
};

type ComparisonSide = {
  baseline: number;
  translationRms: number;
  rotationRmsDeg: number;
  pairCount: number;
  rawBaseline: number;
};

export type ExclusionComparison = {
  applied: boolean;
  excludedPairIndices: number[];
  before: ComparisonSide | null;
  after: ComparisonSide | null;
  baselineDelta: number | null;
  translationRmsDelta: number | null;
  rotationRmsDelta: number | null;
  rawBaselineBefore: number | null;
  rawBaselineAfter: number | null;
  rawBaselineDelta: number | null;
};

type SupportCluster = {
  majority: boolean;
  minoritySolution: boolean;
  pairCount: number;
  pairIndices: number[];
  baseline: number;
  internalTranslationRms: number;
  internalRotationRmsDeg: number;
};

type Influence = {
  index: number;
  baseline: number;
  baselineDelta: number;
  translationRms: number;
  translationRmsDelta: number;
  rotationRmsDeg: number;
  rotationRmsDelta: number;
};

export type SupportReport = {
  supportingPairCount: number;
  fitPairCount: number;
  supportRatio: number;
  minoritySupported: boolean;
  ambiguousSupport: boolean;
  clusters: SupportCluster[];
  influences: Influence[];
};

export type DualCameraSolveView = {
  pairs: SyncPairDiagnostic[];
  axes: AxisBaseline;
  heldOut: HeldOutReport;
  comparison: ExclusionComparison;
  support: SupportReport;
  baseline: number;
  translationRms: number;
  rotationRmsDeg: number;
};

type SolveResponse = {
  baseline: number;
  translationRms: number;
  rotationRmsDeg: number;
  syncPairDiagnosticsJson: string;
  axisBaselineJson: string;
  stereoHeldOutReportJson: string;
  exclusionComparisonJson: string;
  supportReportJson: string;
};

function finite(value: unknown): number | null {
  const number = typeof value === 'number' ? value : typeof value === 'string' && value.trim() !== '' ? Number(value) : NaN;
  return Number.isFinite(number) ? number : null;
}

export function previewSyncPairs(pairsJson: string): SyncPairPreview[] {
  try {
    const parsed = JSON.parse(pairsJson) as { pairs?: unknown } | unknown[];
    const pairs = Array.isArray(parsed) ? parsed : parsed?.pairs;
    if (!Array.isArray(pairs)) return [];
    return pairs.map((pair, index) => {
      const row = pair as { frameA?: unknown; frameB?: unknown; timestampA?: unknown; timestampB?: unknown };
      const frameA = finite(row?.frameA);
      const frameB = finite(row?.frameB);
      const timestampA = finite(row?.timestampA);
      const timestampB = finite(row?.timestampB);
      return {
        index,
        frameA,
        frameB,
        frameDelta: frameA != null && frameB != null ? Math.abs(frameA - frameB) : null,
        timeDelta: timestampA != null && timestampB != null ? Math.abs(timestampA - timestampB) : null
      };
    });
  } catch {
    return [];
  }
}

export function parseDualCameraSolve(raw: SolveResponse): DualCameraSolveView {
  return {
    pairs: JSON.parse(raw.syncPairDiagnosticsJson) as SyncPairDiagnostic[],
    axes: JSON.parse(raw.axisBaselineJson) as AxisBaseline,
    heldOut: JSON.parse(raw.stereoHeldOutReportJson) as HeldOutReport,
    comparison: JSON.parse(raw.exclusionComparisonJson) as ExclusionComparison,
    support: JSON.parse(raw.supportReportJson) as SupportReport,
    baseline: raw.baseline,
    translationRms: raw.translationRms,
    rotationRmsDeg: raw.rotationRmsDeg
  };
}

function fmt(value: number | null | undefined, digits = 3) {
  return value == null || !Number.isFinite(value) ? '—' : value.toFixed(digits);
}

function fmtVec(value?: Vec3) {
  return value ? `(${value.x.toFixed(3)}, ${value.y.toFixed(3)}, ${value.z.toFixed(3)})` : '—';
}

export function DualCameraExtrinsicsResults({ view }: { view: DualCameraSolveView }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const reasonLabel: Record<string, string> = {
    timeDelta: text('时间差', 'time delta'),
    frameDelta: text('帧号', 'frame'),
    poseOutlier: text('板姿态不一致', 'board pose')
  };
  const roleLabel: Record<string, string> = {
    fit: text('拟合', 'fit'),
    heldOut: text('留出', 'held out'),
    excluded: text('已剔除', 'excluded'),
    outlier: text('离群', 'outlier')
  };
  const axisRows = [
    { key: 'aToB', label: 'A→B', pose: view.axes.aToB },
    { key: 'bToA', label: 'B→A', pose: view.axes.bToA }
  ];
  const minorityClusters = view.support.clusters.filter(cluster => cluster.minoritySolution);

  return (
    <Space orientation="vertical" size={16} style={{ width: '100%' }}>
      <div>
        <Typography.Title level={5} style={{ marginTop: 0 }}>{text('配对列表', 'Pair list')}</Typography.Title>
        <Table
          size="small"
          pagination={false}
          rowKey="index"
          dataSource={view.pairs}
          columns={[
            { title: '#', dataIndex: 'index', width: 48 },
            { title: text('帧 A / B', 'Frame A / B'), render: (_: unknown, row: SyncPairDiagnostic) => `${row.frameA ?? '—'} / ${row.frameB ?? '—'}` },
            { title: text('帧差', 'Frame Δ'), render: (_: unknown, row: SyncPairDiagnostic) => fmt(row.frameDelta, 0) },
            { title: text('时间差', 'Time Δ'), render: (_: unknown, row: SyncPairDiagnostic) => fmt(row.timeDelta, 3) },
            { title: text('板距 A / B', 'Board A / B'), render: (_: unknown, row: SyncPairDiagnostic) => `${fmt(row.boardPoseA?.distance)} / ${fmt(row.boardPoseB?.distance)}` },
            { title: text('板转角 A / B (°)', 'Board rot. A / B (°)'), render: (_: unknown, row: SyncPairDiagnostic) => `${fmt(row.boardPoseA?.rotationDeg, 2)} / ${fmt(row.boardPoseB?.rotationDeg, 2)}` },
            { title: text('共享板偏差', 'Shared-board Δ'), render: (_: unknown, row: SyncPairDiagnostic) => `${fmt(row.boardDisagreementTranslation)} / ${fmt(row.boardDisagreementRotationDeg, 2)}°` },
            { title: text('角色', 'Role'), render: (_: unknown, row: SyncPairDiagnostic) => <Tag>{roleLabel[row.role] ?? row.role}</Tag> },
            {
              title: text('疑似错配', 'Suspected mismatch'),
              render: (_: unknown, row: SyncPairDiagnostic) => row.suspectedMismatch
                ? <Tag color="red">{row.mismatchReasons.map(reason => reasonLabel[reason] ?? reason).join('、')}</Tag>
                : <Tag>{text('一致', 'consistent')}</Tag>
            }
          ]}
        />
      </div>

      <div>
        <Typography.Title level={5}>{text('A→B 与 B→A 轴向和基线', 'A→B and B→A axes and baseline')}</Typography.Title>
        <Typography.Paragraph type="secondary">
          {text(
            `单位 ${view.axes.unit}。刚体基线长度在两个方向相同，轴向表示该基线在对应相机坐标系中的方向。`,
            `Unit ${view.axes.unit}. A rigid baseline has the same length in both directions; the axis is that baseline expressed in each camera frame.`)}
        </Typography.Paragraph>
        <Table
          size="small"
          pagination={false}
          rowKey="key"
          dataSource={axisRows}
          columns={[
            { title: text('方向', 'Direction'), dataIndex: 'label', width: 80 },
            { title: text('基线', 'Baseline'), render: (_: unknown, row: typeof axisRows[number]) => fmt(row.pose.baseline) },
            { title: text('平移', 'Translation'), render: (_: unknown, row: typeof axisRows[number]) => fmtVec(row.pose.translation) },
            { title: text('平移轴', 'Translation axis'), render: (_: unknown, row: typeof axisRows[number]) => row.pose.axisDefined ? fmtVec(row.pose.axis) : text('基线过短', 'baseline too short') },
            { title: text('旋转轴', 'Rotation axis'), render: (_: unknown, row: typeof axisRows[number]) => fmtVec(row.pose.rotationAxis) },
            { title: text('转角 (°)', 'Angle (°)'), render: (_: unknown, row: typeof axisRows[number]) => fmt(row.pose.rotationDeg, 3) }
          ]}
        />
      </div>

      <div>
        <Typography.Title level={5}>{text('留出同步板：双视图重投影与尺度', 'Held-out boards: dual-view reprojection and scale')}</Typography.Title>
        {view.heldOut.heldOutPairCount === 0
          ? <Typography.Text type="secondary">{text('未指定留出配对。这些配对不参与拟合，只用来检查未见过的同步板。', 'No held-out pairs. Those pairs stay out of the fit and check synchronized boards the solver did not use.')}</Typography.Text>
          : <>
            <Space wrap>
              <Tag color="blue">{text('留出', 'Held out')} {view.heldOut.heldOutPairCount}</Tag>
              <Tag>{text('重投影 RMS', 'Reprojection RMS')} {fmt(view.heldOut.reprojectionRms)} px</Tag>
              <Tag>{text('尺度偏差', 'Scale deviation')} {fmt(view.heldOut.scaleDeviation, 4)} ({view.heldOut.scaleBasis})</Tag>
            </Space>
            <Table
              size="small"
              pagination={false}
              style={{ marginTop: 8 }}
              rowKey="index"
              dataSource={view.heldOut.pairs}
              columns={[
                { title: '#', dataIndex: 'index', width: 48 },
                { title: text('重投影 A (px)', 'Reproj. A (px)'), render: (_: unknown, row: HeldOutPair) => fmt(row.reprojectionRmsA) },
                { title: text('重投影 B (px)', 'Reproj. B (px)'), render: (_: unknown, row: HeldOutPair) => fmt(row.reprojectionRmsB) },
                { title: text('双视图 RMS', 'Dual-view RMS'), render: (_: unknown, row: HeldOutPair) => fmt(row.dualViewRms) },
                { title: text('尺度偏差', 'Scale deviation'), render: (_: unknown, row: HeldOutPair) => fmt(row.scaleDeviation, 4) }
              ]}
            />
          </>}
      </div>

      <div>
        <Typography.Title level={5}>{text('剔除前后的基线与残差', 'Baseline and residuals before and after exclusion')}</Typography.Title>
        {!view.comparison.applied || !view.comparison.before || !view.comparison.after
          ? <Typography.Text type="secondary">{text('未剔除配对。填写剔除索引后，这里对比剔除前后的基线、平移残差和旋转残差。', 'No pairs excluded. After you list indices, this compares baseline, translation residual and rotation residual.')}</Typography.Text>
          : <Table
            size="small"
            pagination={false}
            rowKey="metric"
            dataSource={[
              { metric: text('基线（发布解）', 'Baseline (published)'), before: fmt(view.comparison.before.baseline), after: fmt(view.comparison.after.baseline), delta: fmt(view.comparison.baselineDelta) },
              { metric: text('原始基线（含离群）', 'Raw baseline (with outliers)'), before: fmt(view.comparison.rawBaselineBefore), after: fmt(view.comparison.rawBaselineAfter), delta: fmt(view.comparison.rawBaselineDelta) },
              { metric: text('平移 RMS', 'Translation RMS'), before: fmt(view.comparison.before.translationRms), after: fmt(view.comparison.after.translationRms), delta: fmt(view.comparison.translationRmsDelta) },
              { metric: text('旋转 RMS (°)', 'Rotation RMS (°)'), before: fmt(view.comparison.before.rotationRmsDeg, 3), after: fmt(view.comparison.after.rotationRmsDeg, 3), delta: fmt(view.comparison.rotationRmsDelta, 3) }
            ]}
            columns={[
              { title: text('指标', 'Metric'), dataIndex: 'metric' },
              { title: text('剔除前', 'Before'), dataIndex: 'before' },
              { title: text('剔除后', 'After'), dataIndex: 'after' },
              { title: text('变化', 'Delta'), dataIndex: 'delta' }
            ]}
          />}
      </div>

      <div>
        <Typography.Title level={5}>{text('配对支撑', 'Pair support')}</Typography.Title>
        {view.support.minoritySupported && <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={text(
          `当前解只由 ${view.support.supportingPairCount}/${view.support.fitPairCount} 对支撑。`,
          `The current solution is supported by only ${view.support.supportingPairCount}/${view.support.fitPairCount} pairs.`)} />}
        {minorityClusters.length > 0 && <Alert type="info" showIcon style={{ marginBottom: 8 }} title={text(
          `另有 ${minorityClusters.length} 组只由少数配对支撑的解，见下方簇。`,
          `${minorityClusters.length} additional solution cluster(s) are supported by only a few pairs.`)} />}
        <Table
          size="small"
          pagination={false}
          rowKey={row => row.pairIndices.join('-')}
          dataSource={view.support.clusters}
          columns={[
            { title: text('簇', 'Cluster'), render: (_: unknown, row: SupportCluster) => row.majority ? text('多数', 'majority') : row.minoritySolution ? <Tag color="orange">{text('少数支撑', 'few pairs')}</Tag> : text('零散', 'scattered') },
            { title: text('配对数', 'Pairs'), dataIndex: 'pairCount', width: 80 },
            { title: text('索引', 'Indices'), render: (_: unknown, row: SupportCluster) => row.pairIndices.join(', ') },
            { title: text('基线', 'Baseline'), render: (_: unknown, row: SupportCluster) => fmt(row.baseline) },
            { title: text('簇内平移 RMS', 'Internal trans. RMS'), render: (_: unknown, row: SupportCluster) => fmt(row.internalTranslationRms) }
          ]}
        />
        {view.support.influences.length > 0 && <>
          <Typography.Text type="secondary">{text('去掉单对后，相对位姿平均的基线和残差如何变化。变化大的对在支撑当前基线。', 'How the relative-pose average baseline and residuals change after dropping one pair. A large change means that pair is holding the baseline up.')}</Typography.Text>
          <Table
            size="small"
            pagination={false}
            style={{ marginTop: 8 }}
            rowKey="index"
            dataSource={view.support.influences.slice(0, 8)}
            columns={[
              { title: '#', dataIndex: 'index', width: 48 },
              { title: text('去掉后基线', 'Baseline without it'), render: (_: unknown, row: Influence) => fmt(row.baseline) },
              { title: text('基线变化', 'Baseline Δ'), render: (_: unknown, row: Influence) => fmt(row.baselineDelta) },
              { title: text('平移 RMS 变化', 'Trans. RMS Δ'), render: (_: unknown, row: Influence) => fmt(row.translationRmsDelta) },
              { title: text('旋转 RMS 变化', 'Rot. RMS Δ'), render: (_: unknown, row: Influence) => fmt(row.rotationRmsDelta, 3) }
            ]}
          />
        </>}
      </div>
    </Space>
  );
}

type Props = {
  canApplyToSelectedNode: boolean;
  onApplyToSelectedNode: (parameters: Record<string, unknown>) => void;
};

export default function DualCameraExtrinsicsWizard({ canApplyToSelectedNode, onApplyToSelectedNode }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [pairsJson, setPairsJson] = useState('{"pairs":[]}');
  const [inputMode, setInputMode] = useState('poses');
  const [method, setMethod] = useState('average');
  const [heldOutPairIndices, setHeldOutPairIndices] = useState('');
  const [excludedPairIndices, setExcludedPairIndices] = useState('');
  const [maxSyncTimeDelta, setMaxSyncTimeDelta] = useState(0);
  const [maxFrameDelta, setMaxFrameDelta] = useState(0);
  const [maxHeldOutReprojectionPx, setMaxHeldOutReprojectionPx] = useState(0);
  const [maxHeldOutScaleDeviation, setMaxHeldOutScaleDeviation] = useState(0);
  const [minSupportRatio, setMinSupportRatio] = useState(0.5);
  const [rejectMinoritySupport, setRejectMinoritySupport] = useState(false);
  const [sourceFrame, setSourceFrame] = useState('CameraA');
  const [targetFrame, setTargetFrame] = useState('CameraB');
  const [unit, setUnit] = useState('mm');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const [view, setView] = useState<DualCameraSolveView>();
  const preview = useMemo(() => previewSyncPairs(pairsJson), [pairsJson]);

  const solve = async () => {
    setBusy(true);
    setError(undefined);
    try {
      const data = await apiJson<SolveResponse>(calibration.wizardDualCameraSolve, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          pairsJson, inputMode, method, heldOutPairIndices, excludedPairIndices,
          maxSyncTimeDelta, maxFrameDelta, maxHeldOutReprojectionPx, maxHeldOutScaleDeviation,
          minSupportRatio, rejectMinoritySupport, sourceFrame, targetFrame, unit
        }),
        errorLabel: text('双相机外参求解失败', 'Dual-camera solve failed')
      });
      setView(parseDualCameraSolve(data));
    } catch (caught) {
      setView(undefined);
      setError(caught instanceof Error ? caught.message : text('双相机外参求解失败', 'Dual-camera solve failed'));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Space orientation="vertical" size={12} style={{ width: '100%' }}>
      <Alert type="info" showIcon title={text('双相机外参', 'Dual-camera extrinsics')} description={text(
        '在配对列表核对时间差、帧号和共享板姿态。求解后同时看 A→B 与 B→A 的轴向和基线，用未参与拟合的同步板检查重投影和尺度，并对比剔除视图前后的基线与残差。',
        'Check time delta, frame numbers and the shared board pose in the pair list. After solving, read both A→B and B→A axes and baselines, check held-out boards, and compare baseline and residuals before and after excluding views.')} />
      <Input.TextArea rows={8} value={pairsJson} onChange={event => setPairsJson(event.target.value)} />
      <Space wrap>
        <Select value={inputMode} style={{ width: 160 }} onChange={setInputMode} options={[
          { value: 'poses', label: text('位姿对', 'Pose pairs') },
          { value: 'points', label: text('板点 + 内参', 'Board points') }
        ]} />
        <Select value={method} style={{ width: 180 }} disabled={inputMode !== 'points'} onChange={setMethod} options={[
          { value: 'average', label: text('位姿平均', 'Average') },
          { value: 'stereoCalibrate', label: 'StereoCalibrate' }
        ]} />
        <Input style={{ width: 140 }} value={sourceFrame} onChange={event => setSourceFrame(event.target.value)} placeholder="CameraA" />
        <Input style={{ width: 140 }} value={targetFrame} onChange={event => setTargetFrame(event.target.value)} placeholder="CameraB" />
        <Input style={{ width: 80 }} value={unit} onChange={event => setUnit(event.target.value)} />
      </Space>
      <Space wrap>
        <Input style={{ width: 180 }} value={heldOutPairIndices} placeholder={text('留出索引', 'Held-out indices')} onChange={event => setHeldOutPairIndices(event.target.value)} />
        <Input style={{ width: 180 }} value={excludedPairIndices} placeholder={text('剔除索引', 'Excluded indices')} onChange={event => setExcludedPairIndices(event.target.value)} />
        <Space.Compact>
          <Space.Addon>{text('时间差', 'Time Δ')}</Space.Addon>
          <InputNumber value={maxSyncTimeDelta} min={0} onChange={value => setMaxSyncTimeDelta(value ?? 0)} />
        </Space.Compact>
        <Space.Compact>
          <Space.Addon>{text('帧差', 'Frame Δ')}</Space.Addon>
          <InputNumber value={maxFrameDelta} min={0} precision={0} onChange={value => setMaxFrameDelta(value ?? 0)} />
        </Space.Compact>
        <Space.Compact>
          <Space.Addon>{text('支撑比例', 'Support')}</Space.Addon>
          <InputNumber value={minSupportRatio} min={0.05} max={1} step={0.05} onChange={value => setMinSupportRatio(value ?? 0.5)} />
        </Space.Compact>
        <Checkbox checked={rejectMinoritySupport} onChange={event => setRejectMinoritySupport(event.target.checked)}>{text('拒绝少数支撑', 'Reject minority support')}</Checkbox>
      </Space>
      <Space wrap>
        <Space.Compact>
          <Space.Addon>{text('留出重投影', 'Held-out reproj.')}</Space.Addon>
          <InputNumber value={maxHeldOutReprojectionPx} min={0} onChange={value => setMaxHeldOutReprojectionPx(value ?? 0)} />
        </Space.Compact>
        <Space.Compact>
          <Space.Addon>{text('留出尺度', 'Held-out scale')}</Space.Addon>
          <InputNumber value={maxHeldOutScaleDeviation} min={0} step={0.01} onChange={value => setMaxHeldOutScaleDeviation(value ?? 0)} />
        </Space.Compact>
        <Button type="primary" loading={busy} onClick={() => void solve()}>{text('求解双相机外参', 'Solve dual-camera extrinsics')}</Button>
        <Button disabled={!canApplyToSelectedNode} onClick={() => onApplyToSelectedNode({
          pairsJson, inputMode, method, heldOutPairIndices, excludedPairIndices, maxSyncTimeDelta, maxFrameDelta,
          maxHeldOutReprojectionPx, maxHeldOutScaleDeviation, minSupportRatio, rejectMinoritySupport, sourceFrame, targetFrame, unit
        })}>{text('写入当前节点', 'Write to the selected node')}</Button>
      </Space>
      {error && <Alert type="error" showIcon title={error} />}
      {!view && preview.length > 0 && <Table
        size="small"
        pagination={false}
        rowKey="index"
        dataSource={preview}
        columns={[
          { title: '#', dataIndex: 'index', width: 48 },
          { title: text('帧 A / B', 'Frame A / B'), render: (_: unknown, row: SyncPairPreview) => `${row.frameA ?? '—'} / ${row.frameB ?? '—'}` },
          { title: text('帧差', 'Frame Δ'), render: (_: unknown, row: SyncPairPreview) => fmt(row.frameDelta, 0) },
          { title: text('时间差', 'Time Δ'), render: (_: unknown, row: SyncPairPreview) => fmt(row.timeDelta, 3) }
        ]}
      />}
      {view && <DualCameraExtrinsicsResults view={view} />}
    </Space>
  );
}
