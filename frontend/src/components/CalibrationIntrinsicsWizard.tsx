import { useCallback, useMemo } from 'react';
import { Alert, Button, Input, InputNumber, Select, Space, Steps, Table, Tag, Typography, Upload, message } from 'antd';
import type { CameraIntrinsicAssetDescriptor } from '../domain/types';
import { useI18n } from '../i18n/provider';
import DataErrorAlert from './DataErrorAlert';
import { IntrinsicsInsightsPanel, WorkingProfileSummary } from './CameraIntrinsicsInsightsPanel';
import { normalizeWorkingProfile, pickField } from '../domain/cameraIntrinsicsInsights';
import { IntrinsicsModelParamsForm } from './IntrinsicsModelParamsForm';
import { IntrinsicsSolveStatsTable, IntrinsicsViewsTable } from './IntrinsicsViewsResultTable';
import { useIntrinsicsWizardSession } from './useIntrinsicsWizardSession';
import CalibrationAiDiagnosisCard from './CalibrationAiDiagnosisCard';

type Props = {
  canApplyToSelectedNode: boolean;
  selectedNodeType?: string;
  onApplyToSelectedNode: (parameters: Record<string, unknown>) => void;
};

export default function CalibrationIntrinsicsWizard({ canApplyToSelectedNode, selectedNodeType, onApplyToSelectedNode }: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const stepTitles = useMemo(() => [
    text('标定板设置', 'Board setup'),
    text('采集 / 导入视图', 'Capture / import views'),
    text('审核视图', 'Review views'),
    text('求解内参', 'Solve intrinsics'),
    text('导出应用', 'Export & apply')
  ], [text]);
  const [messageApi, contextHolder] = message.useMessage();
  const s = useIntrinsicsWizardSession({ text, messageApi, selectedNodeType, onApplyToSelectedNode });

  return (
    <div>
      {contextHolder}
      <DataErrorAlert scope={text('标定基础数据', 'Calibration base data')} error={s.loadError} onRetry={() => void s.refreshIntrinsicAssets()} />
      {!s.session && s.lastSession && (
        <Alert type="info" showIcon style={{ marginBottom: 12 }}
          title={text(`发现上次未结束的标定：${s.lastSession.views} 张视图${s.lastSession.solved ? ' · 已求解' : ''}`, `Previous calibration found: ${s.lastSession.views} view(s)${s.lastSession.solved ? ' · solved' : ''}`)}
          description={text(`最后活动 ${new Date(s.lastSession.updatedAt).toLocaleString()}${s.lastSession.cameraId ? ` · 相机 ${s.lastSession.cameraId}` : ''}。会话保存在服务器，可继续采集、审核或求解。`, `Last activity ${new Date(s.lastSession.updatedAt).toLocaleString()}${s.lastSession.cameraId ? ` · camera ${s.lastSession.cameraId}` : ''}. The session is stored on the server; continue capture, review or solve.`)}
          action={<Space>
            <Button size="small" type="primary" loading={s.busy} onClick={() => void s.resumeLastSession()}>{text('继续上次', 'Resume')}</Button>
            <Button size="small" onClick={s.dismissLastSession}>{text('忽略', 'Dismiss')}</Button>
          </Space>} />
      )}
      <Steps size="small" current={s.step} items={stepTitles.map((title) => ({ title }))} style={{ marginBottom: 16 }}
        onChange={(value) => s.setStep(value)} />
      <Alert type="info" showIcon style={{ marginBottom: 12 }}
        title={text('相机内参向导（Batch F）', 'Camera intrinsics wizard (Batch F)')}
        description={text('会话落盘 · 质量审核与离群处理 · JLVision 多项式针孔 / 物方远心模型、OpenCV 鱼眼模型 · SQLite 不可变内参版本、发布/回滚 · 可绑定到去畸变节点。远心倍率和像元尺寸请按镜头与相机数据表填写。',
          'Sessions saved to disk · quality review and outlier handling · JLVision polynomial pinhole / object-space telecentric models, OpenCV fisheye model · immutable intrinsic versions in SQLite with publish/rollback · bindable to undistort nodes. Take the telecentric magnification and pixel size from the lens and camera datasheets.')} />
      <Typography.Paragraph type="secondary">{s.guidance}</Typography.Paragraph>
      <CalibrationAiDiagnosisCard sessionId={s.session?.sessionId} kind="Intrinsics" />
      {s.hints.length > 0 && (
        <Alert type="warning" showIcon style={{ marginBottom: 12 }}
          title={text('建议下一姿态（规则提示，非自动规划）', 'Suggested next pose (rule-based hint, not automatic planning)')}
          description={<ul style={{ margin: 0, paddingLeft: 18 }}>{s.hints.map((h) => <li key={h.code}>{h.message}</li>)}</ul>} />
      )}

      {s.step === 0 && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          <Space wrap>
            <Select value={s.pattern} onChange={s.setPattern} style={{ width: 160 }} options={[
              { value: 'chessboard', label: text('棋盘格', 'Chessboard') }, { value: 'circles', label: text('对称圆点阵', 'Symmetric dot grid') }
            ]} />
            <Space.Compact><Space.Addon>{text('列', 'Cols')}</Space.Addon><InputNumber min={2} max={30} value={s.columns} onChange={(v) => s.setColumns(Number(v ?? 7))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('行', 'Rows')}</Space.Addon><InputNumber min={2} max={30} value={s.rows} onChange={(v) => s.setRows(Number(v ?? 6))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('间距 mm', 'Spacing mm')}</Space.Addon><InputNumber min={0.001} max={10000} step={0.1} value={s.spacingMm} onChange={(v) => s.setSpacingMm(Number(v ?? 10))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('最小清晰度', 'Min sharpness')}</Space.Addon><InputNumber min={0} value={s.minBlurVariance} onChange={(v) => s.setMinBlurVariance(Number(v ?? 0))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('最小覆盖', 'Min coverage')}</Space.Addon><InputNumber min={0} max={1} step={0.01} value={s.minCoverage} onChange={(v) => s.setMinCoverage(Number(v ?? 0))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('宽', 'Width')}</Space.Addon><InputNumber min={16} value={s.imageWidth ?? undefined} onChange={(v) => s.setImageWidth(v == null ? null : Number(v))} placeholder={text('可选', 'Optional')} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('高', 'Height')}</Space.Addon><InputNumber min={16} value={s.imageHeight ?? undefined} onChange={(v) => s.setImageHeight(v == null ? null : Number(v))} placeholder={text('可选', 'Optional')} /></Space.Compact>
          </Space>
          <Button type="primary" loading={s.busy} onClick={s.createSession}>{text('创建向导会话', 'Create wizard session')}</Button>
          <Input.TextArea rows={4} value={s.documentJson} onChange={(e) => s.setDocumentJson(e.target.value)}
            placeholder={text('或粘贴完整会话 documentJson（intrinsics-wizard-v1）以恢复上次进度', 'Or paste a full session documentJson (intrinsics-wizard-v1) to restore previous progress')} />
          <Button loading={s.busy} disabled={!s.documentJson.trim()} onClick={() => void s.importDocument()}>{text('从会话文档恢复', 'Restore from session document')}</Button>
        </Space>
      )}

      {s.step === 1 && s.session && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          <Typography.Text code>session {s.session.sessionId}</Typography.Text>
          <Space wrap>
            <Select
              style={{ minWidth: 220 }}
              placeholder={text('选择相机', 'Select a camera')}
              value={s.cameraId}
              onChange={s.setCameraId}
              options={s.cameras.map((c) => ({ value: c.id, label: `${c.id}${c.acquisition?.acquisitionState ? ` (${c.acquisition.acquisitionState})` : ''}` }))}
            />
            <Button loading={s.busy} onClick={() => void s.previewCamera(false)}>{text('刷新检测预览', 'Refresh detection preview')}</Button>
            <Button type="primary" loading={s.busy} onClick={() => void s.previewCamera(true)}>{text('检测并接受当前帧', 'Detect and accept current frame')}</Button>
          </Space>
          {s.previewUrl && (
            <div>
              <Typography.Text type="secondary">{s.previewQuality}</Typography.Text>
              <div><img src={s.previewUrl} alt="board preview" style={{ maxWidth: '100%', maxHeight: 320, border: '1px solid var(--vs-border-panel)' }} /></div>
            </div>
          )}
          <Upload.Dragger multiple accept="image/*" disabled={s.busy} beforeUpload={() => false}
            onChange={(info) => {
              const files = info.fileList.map((f) => f.originFileObj).filter(Boolean) as File[];
              if (files.length) void s.uploadImages(files);
            }}>
            <p>{text('拖拽或点击上传标定板图像（将调用 detectBoard + 质量门控）', 'Drag or click to upload calibration board images (runs detectBoard with quality gating)')}</p>
          </Upload.Dragger>
          <Input.TextArea rows={6} value={s.importJson} onChange={(e) => s.setImportJson(e.target.value)}
            placeholder={text('或粘贴 calibrationDataJson：{"imageWidth":...,"imageHeight":...,"views":[...]}', 'Or paste calibrationDataJson: {"imageWidth":...,"imageHeight":...,"views":[...]}')} />
          <Space>
            <Button loading={s.busy} onClick={s.importCalibrationJson} disabled={!s.importJson.trim()}>{text('导入 JSON 视图', 'Import JSON views')}</Button>
            <Button onClick={() => s.setStep(2)} disabled={!s.session.views.length}>{text('去审核', 'Go to review')}</Button>
          </Space>
        </Space>
      )}

      {s.step === 2 && s.session && (
        <IntrinsicsViewsTable
          text={text}
          views={s.session.views}
          enabledCount={s.enabledCount}
          onToggleEnabled={(index, enabled) => void s.setEnabled(index, enabled)}
          onRemoveView={(index) => void s.removeView(index)}
          onBackToCapture={() => s.setStep(1)}
          onGoToSolve={() => s.setStep(3)}
        />
      )}

      {s.step === 3 && s.session && (
        <IntrinsicsModelParamsForm
          text={text}
          busy={s.busy}
          enabledCount={s.enabledCount}
          session={s.session}
          imageWidth={s.imageWidth}
          imageHeight={s.imageHeight}
          cameraModel={s.cameraModel}
          telecentricMagnification={s.telecentricMagnification}
          telecentricPixelSizeUm={s.telecentricPixelSizeUm}
          maxViewRms={s.maxViewRms}
          maxPoseViewRms={s.maxPoseViewRms}
          maxRms={s.maxRms}
          insightsOptions={s.insightsOptions}
          workingProfile={s.workingProfile}
          onChangeCameraModel={s.changeCameraModel}
          onChangeTelecentricParameters={s.changeTelecentricParameters}
          onChangeMaxViewRms={s.setMaxViewRms}
          onChangeMaxPoseViewRms={s.setMaxPoseViewRms}
          onChangeMaxRms={s.setMaxRms}
          onChangeInsightsOptions={s.setInsightsOptions}
          onChangeWorkingProfile={s.setWorkingProfile}
          onCalibrate={s.calibrate}
        />
      )}

      {s.step === 4 && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          {s.solveSummary && (
            <Alert type="success" showIcon title={text(`RMS ${Number(s.solveSummary.rms ?? 0).toFixed(4)} px · 启用视图 ${String(s.solveSummary.enabledViews ?? s.enabledCount)}`, `RMS ${Number(s.solveSummary.rms ?? 0).toFixed(4)} px · ${String(s.solveSummary.enabledViews ?? s.enabledCount)} view(s) enabled`)}
              description={text(`最差视图索引 ${String(s.solveSummary.worstViewIndex ?? '无')} · 离群: ${String((s.solveSummary.nodeSummary as Record<string, unknown> | undefined)?.outlierViewIndex ?? '无')}`, `Worst view index ${String(s.solveSummary.worstViewIndex ?? 'none')} · outlier: ${String((s.solveSummary.nodeSummary as Record<string, unknown> | undefined)?.outlierViewIndex ?? 'none')}`)} />
          )}
          <IntrinsicsSolveStatsTable text={text} viewStatsRows={s.viewStatsRows} />
          <WorkingProfileSummary profile={s.workingProfile}
            solvedProfile={normalizeWorkingProfile(pickField(s.session?.model, 'workingProfile', 'WorkingProfile'))}
            onEdit={() => s.setStep(3)} />
          <IntrinsicsInsightsPanel summary={s.solveSummary} />
          <Space wrap>
            <Space.Compact style={{ width: 300 }}><Space.Addon>{text('资产 ID', 'Asset ID')}</Space.Addon><Input value={s.intrinsicAssetId} onChange={(event) => s.setIntrinsicAssetId(event.target.value)} /></Space.Compact>
            <Space.Compact style={{ width: 330 }}><Space.Addon>{text('名称', 'Name')}</Space.Addon><Input value={s.intrinsicAssetName} onChange={(event) => s.setIntrinsicAssetName(event.target.value)} /></Space.Compact>
            <Button type="primary" loading={s.busy} disabled={!s.session?.model} onClick={() => void s.saveIntrinsicAsset()}>
              {s.intrinsicAssets.some((asset) => asset.id === s.intrinsicAssetId.trim()) ? text('保存新版本', 'Save new version') : text('创建版本资产', 'Create versioned asset')}
            </Button>
            <Button loading={s.busy} onClick={() => void s.refreshIntrinsicAssets()}>{text('刷新资产', 'Refresh assets')}</Button>
            {s.pinMatchesSession && s.pinnedAssetId && <Tag color="green">{text(`绑定 ${s.pinnedAssetId} V${s.pinnedVersion}`, `Pinned ${s.pinnedAssetId} V${s.pinnedVersion}`)}</Tag>}
          </Space>
          {selectedNodeType === 'image.undistort' && s.cameraModel === 'fisheye' && (
            <Space>
              <Space.Compact><Space.Addon>{text('鱼眼视场平衡', 'Fisheye balance')}</Space.Addon><InputNumber min={0} max={1} step={0.01} value={s.fisheyeBalance} onChange={(value) => s.setFisheyeBalance(Number(value ?? 0))} /></Space.Compact>
              <Typography.Text type="secondary">{text('0 收紧校正视场，1 保留更多视场并允许边缘留黑。', '0 tightens the rectified field of view; 1 keeps more of the field and allows black edges.')}</Typography.Text>
            </Space>
          )}
          <Table size="small" rowKey="id" pagination={false} dataSource={s.intrinsicAssets} scroll={{ x: 900, y: 220 }}
            columns={[
              { title: text('资产', 'Asset'), width: 240, render: (_: unknown, row: CameraIntrinsicAssetDescriptor) => <><b>{row.name}</b><div><Typography.Text type="secondary" code>{row.id}</Typography.Text></div></> },
              { title: text('已发布', 'Published'), width: 90, render: (_: unknown, row: CameraIntrinsicAssetDescriptor) => row.publishedVersion ? <Tag color="green">V{row.publishedVersion}</Tag> : <Tag>{text('无', 'None')}</Tag> },
              { title: text('版本 / 加载 / 发布', 'Version / load / publish'), render: (_: unknown, row: CameraIntrinsicAssetDescriptor) => <Space wrap>{row.versions.map((version) => <Space key={version.version} size={4}><Button size="small" loading={s.busy} type={version.published ? 'primary' : 'default'} onClick={() => void s.loadIntrinsicVersion(row.id, version.version)}>{text('加载', 'Load')} V{version.version}</Button>{version.published ? <Tag color="green">{text('生效', 'Active')}</Tag> : <Button size="small" loading={s.busy} onClick={() => void s.publishIntrinsicVersion(row.id, version.version, Boolean(row.publishedVersion && version.version < row.latestVersion))}>{row.publishedVersion && version.version < row.latestVersion ? text(`回滚到 V${version.version}`, `Roll back to V${version.version}`) : text(`发布 V${version.version}`, `Publish V${version.version}`)}</Button>}</Space>)}</Space> }
            ]} />
          <Space wrap>
            <Button danger loading={s.busy} onClick={() => void s.disableOutliers()}>{text('禁用离群/最差视图', 'Disable outlier/worst views')}</Button>
            <Button loading={s.busy} onClick={() => void s.exportDocument()}>{text('导出完整会话文档', 'Export full session document')}</Button>
            <Button type="primary" loading={s.busy} disabled={!canApplyToSelectedNode} onClick={s.applyModel}>
              {text('应用到所选节点', 'Apply to selected node')}{selectedNodeType ? `（${selectedNodeType}）` : ''}
            </Button>
            <Button onClick={() => s.setStep(2)}>{text('返回审核', 'Back to review')}</Button>
          </Space>
          {s.documentJson && <Input.TextArea rows={5} value={s.documentJson} readOnly />}
        </Space>
      )}
    </div>
  );
}
