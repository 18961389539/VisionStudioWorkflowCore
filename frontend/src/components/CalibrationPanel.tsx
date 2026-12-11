import { useCallback, useEffect, useMemo, useState } from 'react';
import { Button, Checkbox, Input, InputNumber, message, Modal, Popconfirm, Select, Space, Statistic, Table, Tabs, Tag, Typography } from 'antd';
import CalibrationIntrinsicsWizard from './CalibrationIntrinsicsWizard';
import CalibrationHandEyeWizard from './CalibrationHandEyeWizard';
import CalibrationHandEye3DWizard from './CalibrationHandEye3DWizard';
import DataErrorAlert from './DataErrorAlert';
import type {
  CalibrationAssetDescriptor,
  CalibrationResidual,
  CalibrationVersionSnapshot,
  CalibrationWorkspacePoint,
  CalibrationWorkspaceRequest,
  CalibrationWorkspaceResult
} from '../domain/types';
import { apiJson, apiJsonResult } from '../services/apiClient';
import { apiUrl, calibrations } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type Props = {
  open: boolean;
  onClose: () => void;
  canApplyToSelectedNode: boolean;
  selectedNodeType?: string;
  onApplyToSelectedNode: (parameters: Record<string, unknown>) => void;
};

function ninePointGrid(source = 'Manual'): CalibrationWorkspacePoint[] {
  const xs = [0, 22, 44];
  const ys = [0, 14, 28];
  let index = 1;
  return ys.flatMap((worldY) => xs.map((worldX) => ({
    index: index++,
    imageX: 100 + worldX * 10,
    imageY: 100 + worldY * 10,
    worldX,
    worldY,
    enabled: true,
    source
  })));
}

function verificationGrid(): CalibrationWorkspacePoint[] {
  return [
    { index: 101, worldX: 11, worldY: 7 },
    { index: 102, worldX: 33, worldY: 7 },
    { index: 103, worldX: 11, worldY: 21 },
    { index: 104, worldX: 33, worldY: 21 },
    { index: 105, worldX: 22, worldY: 14 }
  ].map((x) => ({ ...x, imageX: 100 + x.worldX * 10, imageY: 100 + x.worldY * 10, enabled: true, source: 'Verification' }));
}

export default function CalibrationPanel({ open, onClose, canApplyToSelectedNode, selectedNodeType, onApplyToSelectedNode }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, contextHolder] = message.useMessage();
  const [sourceFrame, setSourceFrame] = useState('ImagePixel');
  const [targetFrame, setTargetFrame] = useState('Workpiece');
  const [targetUnit, setTargetUnit] = useState('mm');
  const [points, setPoints] = useState<CalibrationWorkspacePoint[]>(ninePointGrid());
  const [verificationPoints, setVerificationPoints] = useState<CalibrationWorkspacePoint[]>(verificationGrid());
  const [maxRmse, setMaxRmse] = useState(0);
  const [maxPointError, setMaxPointError] = useState(0);
  const [result, setResult] = useState<CalibrationWorkspaceResult>();
  const [assets, setAssets] = useState<CalibrationAssetDescriptor[]>([]);
  const [assetError, setAssetError] = useState<string>();
  const [selectedAssetId, setSelectedAssetId] = useState<string>();
  const [loadedAssetVersion, setLoadedAssetVersion] = useState<number>(0);
  const [workspaceDirty, setWorkspaceDirty] = useState(true);
  const [assetId, setAssetId] = useState('calib-workpiece-1');
  const [assetName, setAssetName] = useState('Workpiece Calibration');
  const [busy, setBusy] = useState(false);

  const workspace = useMemo<CalibrationWorkspaceRequest>(() => ({
    sourceFrame, targetFrame, targetUnit, points, verificationPoints, heatmapColumns: 5, heatmapRows: 5, maxRmse, maxPointError
  }), [sourceFrame, targetFrame, targetUnit, points, verificationPoints, maxRmse, maxPointError]);

  const refreshAssets = useCallback(async () => {
    // 局部 text 只依赖 lang：避免把每次渲染都新建的 text 带进依赖数组。
    const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
    try {
      const result = await apiJsonResult<CalibrationAssetDescriptor[]>(apiUrl('calibrations'), { errorLabel: text('读取标定资产失败', 'Failed to read calibration assets') });
      if (!result.ok) {
        // 失败不能落成"没有资产"：保留上一次已知列表，同时给出可重试的原因。
        setAssetError(result.message);
        return;
      }
      setAssets(result.data);
      setAssetError(undefined);
    } catch (error) {
      setAssetError(error instanceof Error ? text(`读取标定资产失败：${error.message}`, `Failed to read calibration assets: ${error.message}`) : text('读取标定资产失败：网络请求未完成', 'Failed to read calibration assets: the network request did not complete'));
    }
  }, [lang]);

  useEffect(() => { if (open) refreshAssets(); }, [open, refreshAssets]);

  const solve = async () => {
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWorkspaceResult>(apiUrl('calibration/solve'), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(workspace), errorLabel: text('标定计算失败', 'Calibration solve failed')
      });
      setResult(data);
      messageApi.success(text(`已使用 ${data.usedPointCount} 个点完成计算 · RMSE ${data.rmse.toFixed(4)} ${targetUnit}`, `Solved with ${data.usedPointCount} points · RMSE ${data.rmse.toFixed(4)} ${targetUnit}`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('标定计算失败', 'Calibration solve failed')); }
    finally { setBusy(false); }
  };

  const autoCapture = async () => {
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWorkspacePoint[]>(apiUrl('calibration/capture-grid'), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ providerId: 'virtual', columns: 3, rows: 3, originX: 0, originY: 0, stepX: 22, stepY: 14 }),
        errorLabel: text('自动采集失败', 'Auto-capture failed')
      });
      setPoints(data);
      setWorkspaceDirty(true);
      setResult(undefined);
      messageApi.success(text('虚拟采集器已采集 3×3 标定点', 'Virtual provider captured a 3×3 calibration grid'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('自动采集失败', 'Auto-capture failed')); }
    finally { setBusy(false); }
  };

  const saveVersion = async () => {
    setBusy(true);
    try {
      const existing = assets.find((x) => x.id === assetId);
      const url = existing ? calibrations.versions(assetId) : apiUrl('calibrations');
      const body = existing
        ? { workspace, note: `Workspace save ${new Date().toISOString()}` }
        : { id: assetId, name: assetName, description: 'VisionStudio calibration workspace asset', workspace, note: 'Initial workspace version' };
      const data = await apiJson<{ version?: number; latestVersion?: number }>(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), errorLabel: text('保存标定版本失败', 'Failed to save calibration version') });
      await refreshAssets();
      setSelectedAssetId(assetId);
      setLoadedAssetVersion(existing ? Number(data.version ?? existing.latestVersion + 1) : Number(data.latestVersion ?? 1));
      setWorkspaceDirty(false);
      messageApi.success(existing ? text('已创建新的不可变标定版本', 'New immutable calibration version created') : text('标定资产已创建', 'Calibration asset created'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('保存失败', 'Save failed')); }
    finally { setBusy(false); }
  };

  const publish = async (id: string, version: number, rollback = false) => {
    const url = rollback
      ? calibrations.rollback(id, String(version))
      : calibrations.publish(id, String(version));
    const result = await apiJsonResult<unknown>(url, { method: 'POST', errorLabel: text('发布失败', 'Publish failed') });
    if (!result.ok) return messageApi.error(result.message);
    await refreshAssets();
    messageApi.success(text(`${rollback ? '已回滚' : '已发布'}标定资产 ${id} V${version}`, `${rollback ? 'Rolled back' : 'Published'} calibration asset ${id} V${version}`));
  };

  const loadVersion = async (id: string, version: number) => {
    const result = await apiJsonResult<CalibrationVersionSnapshot & { error?: string }>(calibrations.version(id, String(version)), { errorLabel: text('加载标定版本失败', 'Failed to load calibration version') });
    if (!result.ok) return messageApi.error(result.message);
    const data = result.data;
    setSourceFrame(data.workspace.sourceFrame);
    setTargetFrame(data.workspace.targetFrame);
    setTargetUnit(data.workspace.targetUnit);
    setPoints(data.workspace.points);
    setVerificationPoints(data.workspace.verificationPoints ?? []);
    setMaxRmse(Number(data.workspace.maxRmse ?? 0));
    setMaxPointError(Number(data.workspace.maxPointError ?? 0));
    setResult(data.result);
    setAssetId(id);
    setSelectedAssetId(id);
    setLoadedAssetVersion(version);
    setWorkspaceDirty(false);
    const descriptor = assets.find((x) => x.id === id);
    if (descriptor) setAssetName(descriptor.name);
    messageApi.success(text(`已加载 ${id} V${version}`, `Loaded ${id} V${version}`));
  };

  const updatePoint = (verification: boolean, index: number, patch: Partial<CalibrationWorkspacePoint>) => {
    const setter = verification ? setVerificationPoints : setPoints;
    setter((current) => current.map((p) => p.index === index ? { ...p, ...patch } : p));
    setWorkspaceDirty(true);
    setResult(undefined);
  };

  const addPoint = (verification: boolean) => {
    const current = verification ? verificationPoints : points;
    const nextIndex = Math.max(verification ? 100 : 0, ...current.map((x) => x.index)) + 1;
    const next: CalibrationWorkspacePoint = { index: nextIndex, imageX: 0, imageY: 0, worldX: 0, worldY: 0, enabled: true, source: verification ? 'Verification' : 'Manual' };
    (verification ? setVerificationPoints : setPoints)((items) => [...items, next]);
    setWorkspaceDirty(true);
    setResult(undefined);
  };

  const removePoint = (verification: boolean, index: number) => {
    (verification ? setVerificationPoints : setPoints)((items) => items.filter((x) => x.index !== index));
    setWorkspaceDirty(true);
    setResult(undefined);
  };

  const pointColumns = (verification: boolean) => [
    { title: '#', dataIndex: 'index', width: 48 },
    { title: 'Use', width: 50, render: (_: unknown, row: CalibrationWorkspacePoint) => <Checkbox checked={row.enabled} onChange={(e) => updatePoint(verification, row.index, { enabled: e.target.checked })} /> },
    { title: 'Image X', width: 94, render: (_: unknown, row: CalibrationWorkspacePoint) => <InputNumber size="small" value={row.imageX} step={0.01} onChange={(v) => updatePoint(verification, row.index, { imageX: Number(v ?? 0) })} /> },
    { title: 'Image Y', width: 94, render: (_: unknown, row: CalibrationWorkspacePoint) => <InputNumber size="small" value={row.imageY} step={0.01} onChange={(v) => updatePoint(verification, row.index, { imageY: Number(v ?? 0) })} /> },
    { title: `World X (${targetUnit})`, width: 108, render: (_: unknown, row: CalibrationWorkspacePoint) => <InputNumber size="small" value={row.worldX} step={0.001} onChange={(v) => updatePoint(verification, row.index, { worldX: Number(v ?? 0) })} /> },
    { title: `World Y (${targetUnit})`, width: 108, render: (_: unknown, row: CalibrationWorkspacePoint) => <InputNumber size="small" value={row.worldY} step={0.001} onChange={(v) => updatePoint(verification, row.index, { worldY: Number(v ?? 0) })} /> },
    { title: 'Source', dataIndex: 'source', width: 90 },
    { title: '', width: 52, render: (_: unknown, row: CalibrationWorkspacePoint) => <Button size="small" danger onClick={() => removePoint(verification, row.index)}>×</Button> }
  ];

  const residualColumns = [
    { title: '#', dataIndex: 'index', width: 42 },
    { title: 'dX', dataIndex: 'dx', width: 82, render: (v: number) => v.toFixed(4) },
    { title: 'dY', dataIndex: 'dy', width: 82, render: (v: number) => v.toFixed(4) },
    { title: `Error (${targetUnit})`, dataIndex: 'error', width: 105, render: (v: number) => <Tag color={v <= 0.05 ? 'green' : v <= 0.1 ? 'gold' : 'red'}>{v.toFixed(4)}</Tag> },
    { title: 'Source', dataIndex: 'source', width: 100 }
  ];

  const selectedAsset = assets.find((x) => x.id === selectedAssetId);
  const heatMax = Math.max(0.000001, ...(result?.heatmap.map((x) => x.error) ?? [0.000001]));
  // 未计算时不显示 0 误差：改为“待计算”弱化文本，避免被误读为零误差
  const pendingFormatter = result ? undefined : () => <Typography.Text type="secondary">{text('待计算', 'Pending')}</Typography.Text>;

  const applyToNode = () => {
    onApplyToSelectedNode({
      sourceFrame,
      targetFrame,
      targetUnit,
      maxRmse,
      maxPointError,
      assetId: workspaceDirty ? '' : (selectedAssetId ?? ''),
      assetVersion: workspaceDirty ? 0 : loadedAssetVersion,
      pairsJson: JSON.stringify(points.filter((x) => x.enabled).map((x) => ({ imageX: x.imageX, imageY: x.imageY, worldX: x.worldX, worldY: x.worldY })))
    });
    messageApi.success(text('标定工作区已应用到所选平面标定节点', 'Calibration workspace applied to the selected planar calibration node'));
  };

  return (
    // 非模态（2026-10-25）：标定要对着画布上的 ROI / 坐标系操作，遮罩挡住的正是要看的区域。
    <Modal open={open} onCancel={onClose} footer={null} width="min(1480px, calc(100vw - 32px))" mask={false} title={text('标定 · 平面九点 / 相机内参向导', 'Calibration · Planar 9-point / camera intrinsics wizard')} destroyOnHidden>
      {contextHolder}
      <DataErrorAlert scope={text('标定资产', 'Calibration assets')} error={assetError} onRetry={() => void refreshAssets()} />
      <Tabs
        items={[
          {
            key: 'planar',
            label: text('平面九点标定', 'Planar 9-point calibration'),
            children: (
              <>

      <div className="calibration-toolbar">
        <Space wrap>
          <Space.Compact style={{ width: 205 }}>
            <Space.Addon>{text('源坐标系', 'Source frame')}</Space.Addon>
            <Input value={sourceFrame} onChange={(e) => { setSourceFrame(e.target.value); setWorkspaceDirty(true); setResult(undefined); }} />
          </Space.Compact>
          <Space.Compact style={{ width: 205 }}>
            <Space.Addon>{text('目标坐标系', 'Target frame')}</Space.Addon>
            <Input value={targetFrame} onChange={(e) => { setTargetFrame(e.target.value); setWorkspaceDirty(true); setResult(undefined); }} />
          </Space.Compact>
          <Select value={targetUnit} onChange={(v) => { setTargetUnit(v); setWorkspaceDirty(true); setResult(undefined); }} style={{ width: 88 }} options={[{ value: 'mm' }, { value: 'cm' }, { value: 'm' }, { value: 'px' }]} />
          <Space.Compact style={{ width: 178 }}>
            <Space.Addon>{text('RMSE 上限', 'Max RMSE')}</Space.Addon>
            <InputNumber value={maxRmse} min={0} step={0.001} onChange={(value) => { setMaxRmse(Number(value ?? 0)); setWorkspaceDirty(true); setResult(undefined); }} />
            <Space.Addon>{targetUnit}</Space.Addon>
          </Space.Compact>
          <Space.Compact style={{ width: 198 }}>
            <Space.Addon>{text('单点误差上限', 'Max point error')}</Space.Addon>
            <InputNumber value={maxPointError} min={0} step={0.001} onChange={(value) => { setMaxPointError(Number(value ?? 0)); setWorkspaceDirty(true); setResult(undefined); }} />
            <Space.Addon>{targetUnit}</Space.Addon>
          </Space.Compact>
          <Button onClick={() => { setPoints(ninePointGrid()); setVerificationPoints(verificationGrid()); setWorkspaceDirty(true); setResult(undefined); }}>{text('重置 9 点', 'Reset 9 points')}</Button>
          <Button onClick={autoCapture} loading={busy}>{text('自动采集 9 点', 'Auto-capture 9 points')}</Button>
          <Button type="primary" onClick={solve} loading={busy}>{text('计算', 'Solve')}</Button>
          <Tag color={workspaceDirty ? 'gold' : 'green'}>{workspaceDirty ? text('已修改 / 未保存版本', 'Edited / unsaved version') : text(`资产 V${loadedAssetVersion}`, `Asset V${loadedAssetVersion}`)}</Tag>
          <Button disabled={!canApplyToSelectedNode || !result} onClick={applyToNode}>{text('应用到节点', 'Apply to node')}</Button>
        </Space>
      </div>

      <div className="calibration-metrics">
        <Statistic title={text('标定点数', 'Calibration points')} value={result?.usedPointCount ?? points.filter((x) => x.enabled).length} />
        <Statistic title={text(`均方根误差 (${targetUnit})`, `RMS error (${targetUnit})`)} value={result?.rmse ?? 0} precision={4} formatter={pendingFormatter} />
        <Statistic title={text(`最大误差 (${targetUnit})`, `Max error (${targetUnit})`)} value={result?.maxError ?? 0} precision={4} formatter={pendingFormatter} />
        <Statistic title={text(`验证均方根误差 (${targetUnit})`, `Verification RMS error (${targetUnit})`)} value={result?.verificationRmse ?? 0} precision={4} formatter={pendingFormatter} />
        <Statistic title={text(`验证最大误差 (${targetUnit})`, `Verification max error (${targetUnit})`)} value={result?.verificationMaxError ?? 0} precision={4} formatter={pendingFormatter} />
      </div>

      <div className="calibration-grid">
        <section className="calibration-editor">
          <div className="panel-title">{text('标定点', 'Calibration points')}</div>
          <Table size="small" pagination={false} rowKey="index" dataSource={points} columns={pointColumns(false)} scroll={{ y: 250 }} />
          <div className="calibration-actions"><Button size="small" onClick={() => addPoint(false)}>{text('+ 添加标定点', '+ Add calibration point')}</Button></div>

          <div className="panel-title calibration-section-title">{text('验证点', 'Verification points')}</div>
          <Table size="small" pagination={false} rowKey="index" dataSource={verificationPoints} columns={pointColumns(true)} scroll={{ y: 160 }} />
          <div className="calibration-actions"><Button size="small" onClick={() => addPoint(true)}>{text('+ 添加验证点', '+ Add verification point')}</Button></div>
        </section>

        <section className="calibration-analysis">
          <div className="panel-title">{text('残差 / 误差热力图', 'Residuals / error heatmap')}</div>
          <Table<CalibrationResidual> size="small" pagination={false} rowKey="index" dataSource={result?.verificationResiduals.length ? result.verificationResiduals : result?.residuals ?? []} columns={residualColumns} scroll={{ y: 210 }} />
          <div className="calibration-heatmap" style={{ gridTemplateColumns: `repeat(${Math.max(1, Math.max(...(result?.heatmap.map((x) => x.column) ?? [0])) + 1)},1fr)` }}>
            {(result?.heatmap ?? []).map((cell) => {
              const ratio = Math.min(1, cell.error / heatMax);
              return <div key={`${cell.column}-${cell.row}`} className="heat-cell" title={`(${cell.x.toFixed(2)}, ${cell.y.toFixed(2)}) · ${cell.error.toFixed(4)} ${targetUnit}`} style={{ background: `color-mix(in srgb, var(--vs-danger) ${Math.round((0.10 + ratio * 0.78) * 100)}%, transparent)` }}><b>{cell.error.toFixed(3)}</b><span>{cell.x.toFixed(0)},{cell.y.toFixed(0)}</span></div>;
            })}
          </div>
          {result && <pre className="calibration-matrix">{[
            [result.transform.h00, result.transform.h01, result.transform.h02],
            [result.transform.h10, result.transform.h11, result.transform.h12],
            [result.transform.h20, result.transform.h21, result.transform.h22]
          ].map((row) => row.map((v) => v.toFixed(7).padStart(12)).join(' ')).join('\n')}</pre>}
        </section>
      </div>

      <div className="calibration-assets">
        <div className="panel-title">{text('标定资产版本', 'Calibration asset versions')}</div>
        <Space wrap className="calibration-asset-form">
          <Space.Compact style={{ width: 270 }}>
            <Space.Addon>ID</Space.Addon>
            <Input value={assetId} onChange={(e) => setAssetId(e.target.value)} />
          </Space.Compact>
          <Space.Compact style={{ width: 300 }}>
            <Space.Addon>{text('名称', 'Name')}</Space.Addon>
            <Input value={assetName} onChange={(e) => setAssetName(e.target.value)} />
          </Space.Compact>
          <Button onClick={saveVersion} disabled={!result} loading={busy}>{text('保存版本', 'Save version')}</Button>
          <Button onClick={refreshAssets}>{text('刷新', 'Refresh')}</Button>
        </Space>
        <Table
          size="small"
          pagination={false}
          rowKey="id"
          dataSource={assets}
          rowClassName={(row) => row.id === selectedAssetId ? 'calibration-selected-row' : ''}
          onRow={(row) => ({ onClick: () => setSelectedAssetId(row.id) })}
          columns={[
            { title: text('资产', 'Asset'), dataIndex: 'name', width: 210, render: (v: string, row: CalibrationAssetDescriptor) => <><b>{v}</b><div className="muted-code">{row.id}</div></> },
            { title: text('最新版本', 'Latest'), dataIndex: 'latestVersion', width: 70, render: (v: number) => `V${v}` },
            { title: text('已发布', 'Published'), dataIndex: 'publishedVersion', width: 90, render: (v?: number) => v ? <Tag color="green">V{v}</Tag> : <Tag>{text('无', 'None')}</Tag> },
            { title: text('版本', 'Versions'), render: (_: unknown, row: CalibrationAssetDescriptor) => <Space wrap>{row.versions.map((v) => <Button key={v.version} size="small" type={v.published ? 'primary' : 'default'} onClick={(e) => { e.stopPropagation(); loadVersion(row.id, v.version); }}>V{v.version}</Button>)}</Space> },
            { title: text('操作', 'Actions'), width: 230, render: (_: unknown, row: CalibrationAssetDescriptor) => <Space>
              {row.latestVersion > 0 && <Popconfirm
                title={text('发布标定版本', 'Publish calibration version')}
                description={text(`V${row.latestVersion} 将立即成为产线生效版本，下游坐标换算会改用新标定。`, `V${row.latestVersion} becomes the live production version immediately; downstream coordinate conversion switches to this calibration.`)}
                okText={text('发布', 'Publish')} cancelText={text('取消', 'Cancel')}
                onConfirm={() => publish(row.id, row.latestVersion)}>
                <Button size="small" onClick={(e) => e.stopPropagation()}>{text('发布最新版本', 'Publish latest')}</Button>
              </Popconfirm>}
              {row.publishedVersion && row.publishedVersion > 1 && <Popconfirm
                title={text('回滚到 V1', 'Roll back to V1')}
                description={text(`当前生效版本为 V${row.publishedVersion}，回滚后产线立即切回 V1 的标定参数。`, `The active version is V${row.publishedVersion}; rolling back switches production to the V1 calibration immediately.`)}
                okText={text('回滚', 'Roll back')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }}
                onConfirm={() => publish(row.id, 1, true)}>
                <Button size="small" danger onClick={(e) => e.stopPropagation()}>{text('回滚到 V1', 'Roll back to V1')}</Button>
              </Popconfirm>}
            </Space> }
          ]}
        />
        {selectedAsset && <div className="calibration-publication-history">{selectedAsset.publicationHistory.map((x, i) => <Tag key={`${x.at}-${i}`}>{x.action} V{x.version}</Tag>)}</div>}
      </div>
    
              </>
            )
          },
          {
            key: 'intrinsics',
            label: text('相机内参向导', 'Camera intrinsics wizard'),
            children: (
              <CalibrationIntrinsicsWizard
                canApplyToSelectedNode={canApplyToSelectedNode && ['calibration.cameraIntrinsics', 'image.undistort'].includes(selectedNodeType ?? '')}
                selectedNodeType={selectedNodeType}
                onApplyToSelectedNode={onApplyToSelectedNode}
              />
            )
          },
          {
            key: 'handeye',
            label: text('手眼向导', 'Hand-eye wizard'),
            children: (
              <CalibrationHandEyeWizard
                canApplyToSelectedNode={canApplyToSelectedNode && selectedNodeType === 'calibration.handEye2D'}
                selectedNodeType={selectedNodeType}
                onApplyToSelectedNode={onApplyToSelectedNode}
              />
            )
          },
          {
            key: 'handeye3d',
            label: text('三维手眼向导', '3D hand-eye wizard'),
            children: (
              <CalibrationHandEye3DWizard
                canApplyToSelectedNode={canApplyToSelectedNode && selectedNodeType === 'calibration.handEye3D'}
                selectedNodeType={selectedNodeType}
                onApplyToSelectedNode={onApplyToSelectedNode}
              />
            )
          }
        ]}
      />
</Modal>
  );
}
