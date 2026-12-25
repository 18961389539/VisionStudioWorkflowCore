import { useCallback, useEffect, useMemo, useState } from 'react';
import type { MessageInstance } from 'antd/es/message/interface';
import type {
  CameraIntrinsicAssetDescriptor,
  CameraIntrinsicVersionSnapshot,
  CalibrationWizardHint,
  CalibrationWizardSession
} from '../domain/types';
import { apiJson, NO_TIMEOUT } from '../services/apiClient';
import {
  DEFAULT_INTRINSICS_SOLVE_OPTIONS,
  type IntrinsicsSolveOptions
} from './CameraIntrinsicsInsightsPanel';
import {
  normalizeWorkingProfile,
  pickField,
  workingProfileComplete,
  type CameraWorkingProfile
} from '../domain/cameraIntrinsicsInsights';
import { calibration, cameraIntrinsics, cameras as cameraEndpoints } from '../services/endpoints';
import {
  clearLastIntrinsicsSession,
  readLastIntrinsicsSession,
  stableJson,
  writeLastIntrinsicsSession,
  type CameraListItem,
  type LastIntrinsicsSession
} from './intrinsicsWizardStorage';

type Params = {
  text: (zh: string, en: string) => string;
  messageApi: MessageInstance;
  selectedNodeType?: string;
  onApplyToSelectedNode: (parameters: Record<string, unknown>) => void;
};

export function useIntrinsicsWizardSession({ text, messageApi, selectedNodeType, onApplyToSelectedNode }: Params) {
  const [step, setStep] = useState(0);
  const [busy, setBusy] = useState(false);
  const [loadError, setLoadError] = useState<string>();
  const [session, setSession] = useState<CalibrationWizardSession>();
  const [pattern, setPattern] = useState('chessboard');
  const [columns, setColumns] = useState(7);
  const [rows, setRows] = useState(6);
  const [spacingMm, setSpacingMm] = useState(10);
  const [minBlurVariance, setMinBlurVariance] = useState(40);
  const [minCoverage, setMinCoverage] = useState(0.25);
  const [imageWidth, setImageWidth] = useState<number | null>(null);
  const [imageHeight, setImageHeight] = useState<number | null>(null);
  const [importJson, setImportJson] = useState('');
  const [documentJson, setDocumentJson] = useState('');
  const [solveSummary, setSolveSummary] = useState<Record<string, unknown>>();
  const [maxViewRms, setMaxViewRms] = useState(0);
  const [maxRms, setMaxRms] = useState(0);
  const [maxPoseViewRms, setMaxPoseViewRms] = useState(0);
  const [cameraModel, setCameraModel] = useState<'pinhole' | 'fisheye' | 'telecentric'>('pinhole');
  const [telecentricMagnification, setTelecentricMagnification] = useState(0.2);
  const [telecentricPixelSizeUm, setTelecentricPixelSizeUm] = useState(3.45);
  const [fisheyeBalance, setFisheyeBalance] = useState(0);
  const [hints, setHints] = useState<CalibrationWizardHint[]>([]);
  const [cameras, setCameras] = useState<CameraListItem[]>([]);
  const [cameraId, setCameraId] = useState<string>();
  const [previewUrl, setPreviewUrl] = useState<string>();
  const [previewQuality, setPreviewQuality] = useState<string>();
  const [viewStatsRows, setViewStatsRows] = useState<Record<string, unknown>[]>([]);
  const [insightsOptions, setInsightsOptions] = useState<IntrinsicsSolveOptions>(DEFAULT_INTRINSICS_SOLVE_OPTIONS);
  const [workingProfile, setWorkingProfile] = useState<CameraWorkingProfile>();
  const [intrinsicAssets, setIntrinsicAssets] = useState<CameraIntrinsicAssetDescriptor[]>([]);
  const [intrinsicAssetId, setIntrinsicAssetId] = useState('camera-intrinsics-1');
  const [intrinsicAssetName, setIntrinsicAssetName] = useState('Camera Intrinsic Calibration');
  const [pinnedAssetId, setPinnedAssetId] = useState<string>();
  const [pinnedVersion, setPinnedVersion] = useState(0);
  const [pinnedModel, setPinnedModel] = useState<unknown>();
  const [lastSession, setLastSession] = useState<LastIntrinsicsSession | undefined>(() => readLastIntrinsicsSession());

  const enabledCount = session?.enabledCount ?? 0;
  const guidance = useMemo(() => {
    if (!session?.views.length) return text('上传标定板图像、从相机刷新检测，或粘贴 detectBoard 累积的 calibrationDataJson。目标：8–20 张、覆盖视场边缘并带倾角变化。',
      'Upload board images, refresh detection from the camera, or paste the calibrationDataJson accumulated by detectBoard. Target: 8–20 views covering the field edges with varying tilt.');
    const fails = session.views.filter((v) => v.quality.verdict === 'Fail').length;
    const warns = session.views.filter((v) => v.quality.verdict === 'Warn').length;
    return text(`已收集 ${session.views.length} 张（启用 ${enabledCount}）。失败 ${fails} · 警告 ${warns}。启用满 3 张即可求解。会话会持久化到服务器 data/calibration-wizard。`,
      `${session.views.length} view(s) collected (${enabledCount} enabled). ${fails} failed · ${warns} warning(s). Three enabled views are enough to solve. Sessions are persisted under data/calibration-wizard on the server.`);
  }, [session, enabledCount, text]);

  useEffect(() => {
    void (async () => {
      try {
        const list = await apiJson<CameraListItem[]>(cameraEndpoints.list, { errorLabel: text('读取相机列表失败', 'Failed to load the camera list') });
        setCameras(list);
        setLoadError(undefined);
        if (list[0]) setCameraId((current) => current || list[0].id);
      } catch (error) {
        setLoadError(error instanceof Error
          ? text(`读取相机列表失败：${error.message}`, `Failed to load the camera list: ${error.message}`)
          : text('读取相机列表失败：网络请求未完成', 'Failed to load the camera list: the request did not complete'));
      }
    })();
  }, [text]);

  const refreshIntrinsicAssets = useCallback(async () => {
    try {
      setIntrinsicAssets(await apiJson<CameraIntrinsicAssetDescriptor[]>(cameraIntrinsics.list, { errorLabel: text('读取内参资产失败', 'Failed to load intrinsic assets') }));
      setLoadError(undefined);
    } catch (error) {
      setLoadError(error instanceof Error
        ? text(`读取内参资产失败：${error.message}`, `Failed to load intrinsic assets: ${error.message}`)
        : text('读取内参资产失败：网络请求未完成', 'Failed to load intrinsic assets: the request did not complete'));
    }
  }, [text]);

  useEffect(() => { void refreshIntrinsicAssets(); }, [refreshIntrinsicAssets]);

  const pinMatchesSession = Boolean(pinnedAssetId && pinnedVersion > 0 && session?.model && stableJson(session.model) === stableJson(pinnedModel));

  useEffect(() => () => { if (previewUrl) URL.revokeObjectURL(previewUrl); }, [previewUrl]);

  const applySessionState = (next: CalibrationWizardSession, keepProfileIfMissing = false) => {
    setSession(next);
    setCameraModel(next.cameraModel === 'fisheye' || next.cameraModel === 'telecentric' ? next.cameraModel : 'pinhole');
    setTelecentricMagnification(next.telecentricMagnification ?? 0.2);
    setTelecentricPixelSizeUm(next.telecentricPixelSizeUm ?? 3.45);
    const restoredProfile = normalizeWorkingProfile(pickField(next, 'workingProfile', 'WorkingProfile'));
    if (restoredProfile || !keepProfileIfMissing) setWorkingProfile(restoredProfile);
  };

  useEffect(() => {
    if (!session) return;
    const record: LastIntrinsicsSession = {
      sessionId: session.sessionId, step, updatedAt: new Date().toISOString(),
      cameraId, views: session.views.length, solved: Boolean(session.model)
    };
    writeLastIntrinsicsSession(record);
    setLastSession(record);
  }, [session, step, cameraId]);

  const clearPinned = () => {
    setPinnedAssetId(undefined);
    setPinnedVersion(0);
    setPinnedModel(undefined);
  };

  const changeCameraModel = (next: 'pinhole' | 'fisheye' | 'telecentric') => {
    if (next === cameraModel) return;
    setCameraModel(next);
    setSession((current) => current ? { ...current, cameraModel: next, model: undefined, lastSolveSummary: null } : current);
    setWorkingProfile((current) => current ? { ...current, lensType: next } : current);
    if (next === 'telecentric') setMaxPoseViewRms(0);
    setSolveSummary(undefined);
    setViewStatsRows([]);
    clearPinned();
  };

  const changeTelecentricParameters = (magnification: number, pixelSizeUm: number) => {
    setTelecentricMagnification(magnification);
    setTelecentricPixelSizeUm(pixelSizeUm);
    setSession((current) => current ? {
      ...current, telecentricMagnification: magnification, telecentricPixelSizeUm: pixelSizeUm, model: undefined, lastSolveSummary: null
    } : current);
    setSolveSummary(undefined);
    setViewStatsRows([]);
    clearPinned();
  };

  const loadHints = async (sessionId: string) => {
    try {
      const data = await apiJson<{ hints?: CalibrationWizardHint[] }>(calibration.wizardSessionHints(sessionId), { errorLabel: text('读取标定建议失败', 'Failed to load calibration hints') });
      setHints(Array.isArray(data.hints) ? data.hints : []);
    } catch { /* ignore */ }
  };

  const createSession = async () => {
    setBusy(true);
    try {
      const body: Record<string, unknown> = { pattern, columns, rows, spacingMm, minBlurVariance, minCoverage };
      if (imageWidth && imageHeight) { body.imageWidth = imageWidth; body.imageHeight = imageHeight; }
      const data = await apiJson<CalibrationWizardSession>(calibration.wizardSessions, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), errorLabel: text('创建向导会话失败', 'Failed to create the wizard session')
      });
      applySessionState(data);
      setSolveSummary(undefined);
      setViewStatsRows([]);
      setHints([]);
      setStep(1);
      messageApi.success(text('内参标定向导会话已创建（已落盘）', 'Intrinsics wizard session created and saved'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('创建失败', 'Creation failed')); }
    finally { setBusy(false); }
  };

  const uploadImages = async (files: File[]) => {
    if (!session) return messageApi.warning(text('请先创建会话', 'Create a session first'));
    setBusy(true);
    try {
      let current = session;
      for (const file of files) {
        const form = new FormData();
        form.append('image', file);
        form.append('label', file.name);
        current = await apiJson<CalibrationWizardSession>(calibration.wizardSessionViewFromImage(session.sessionId), {
          method: 'POST', body: form, errorLabel: text(`图像 ${file.name} 检测失败`, `Detection failed for image ${file.name}`)
        });
      }
      setSession(current);
      await loadHints(current.sessionId);
      setStep(2);
      messageApi.success(text(`已处理 ${files.length} 张图像`, `${files.length} image(s) processed`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('上传失败', 'Upload failed')); }
    finally { setBusy(false); }
  };

  const importCalibrationJson = async () => {
    if (!session) return messageApi.warning(text('请先创建会话', 'Create a session first'));
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWizardSession>(calibration.wizardSessionViews(session.sessionId), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ calibrationDataJson: importJson, label: 'import' }), errorLabel: text('导入失败', 'Import failed')
      });
      setSession(data);
      await loadHints(data.sessionId);
      setStep(2);
      messageApi.success(text('已导入标定视图 JSON', 'Calibration view JSON imported'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('导入失败', 'Import failed')); }
    finally { setBusy(false); }
  };

  const importDocument = async () => {
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWizardSession>(calibration.wizardSessionImport, {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ documentJson }), timeoutMs: NO_TIMEOUT, errorLabel: text('会话文档导入失败', 'Failed to import the session document')
      });
      applySessionState(data);
      setSolveSummary((data.lastSolveSummary as Record<string, unknown> | null) ?? undefined);
      setStep(data.views?.length ? 2 : 1);
      await loadHints(data.sessionId);
      messageApi.success(text('已从会话文档恢复（含视图与结果）', 'Restored from the session document (views and results included)'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('导入失败', 'Import failed')); }
    finally { setBusy(false); }
  };

  const resumeLastSession = async () => {
    if (!lastSession) return;
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWizardSession>(calibration.wizardSession(lastSession.sessionId), { errorLabel: text('恢复上次标定失败', 'Failed to restore the previous calibration session') });
      applySessionState(data);
      setSolveSummary((data.lastSolveSummary as Record<string, unknown> | null) ?? undefined);
      setViewStatsRows([]);
      clearPinned();
      if (lastSession.cameraId) setCameraId(lastSession.cameraId);
      await loadHints(data.sessionId);
      const nextStep = data.model ? 4 : data.views.length ? Math.min(Math.max(lastSession.step || 2, 2), 3) : 1;
      setStep(nextStep);
      messageApi.success(text('已恢复上次标定会话', 'Previous calibration session restored'));
    } catch (error) {
      clearLastIntrinsicsSession();
      setLastSession(undefined);
      messageApi.warning(error instanceof Error
        ? text(`上次标定会话已失效：${error.message}`, `Previous calibration session is no longer available: ${error.message}`)
        : text('上次标定会话已失效，请重新创建', 'Previous calibration session is no longer available; create a new one'));
    } finally { setBusy(false); }
  };

  const dismissLastSession = () => { clearLastIntrinsicsSession(); setLastSession(undefined); };

  const previewCamera = async (addIfAccepted: boolean) => {
    if (!session) return messageApi.warning(text('请先创建会话', 'Create a session first'));
    if (!cameraId) return messageApi.warning(text('请选择相机', 'Select a camera'));
    setBusy(true);
    try {
      const data = await apiJson<{
        previewJpegBase64?: string; quality?: { verdict?: string; reason?: string };
        session?: CalibrationWizardSession; hints?: CalibrationWizardHint[]; found?: boolean;
      }>(calibration.wizardSessionPreview(session.sessionId), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ cameraId, addIfAccepted, label: `cam-${cameraId}` }), errorLabel: text('相机预览检测失败', 'Camera preview detection failed')
      });
      if (previewUrl) URL.revokeObjectURL(previewUrl);
      if (typeof data.previewJpegBase64 === 'string') {
        const bytes = Uint8Array.from(atob(data.previewJpegBase64), (c) => c.charCodeAt(0));
        setPreviewUrl(URL.createObjectURL(new Blob([bytes], { type: 'image/jpeg' })));
      }
      setPreviewQuality(`${data.quality?.verdict ?? '?'}: ${data.quality?.reason ?? ''}`);
      if (data.session) setSession(data.session);
      if (Array.isArray(data.hints)) setHints(data.hints);
      messageApi.success(addIfAccepted && data.found
        ? text('已检测并接受当前帧', 'Current frame detected and accepted')
        : (data.found ? text('检测成功（未写入会话）', 'Detection succeeded (frame not added to the session)') : text('未检测到标定板', 'No calibration board detected')));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('预览失败', 'Preview failed')); }
    finally { setBusy(false); }
  };

  const setEnabled = async (index: number, enabled: boolean) => {
    if (!session) return;
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWizardSession>(calibration.wizardSessionViewEnabled(session.sessionId, index), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ enabled }), errorLabel: text('更新失败', 'Update failed')
      });
      setSession(data);
      await loadHints(data.sessionId);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('更新失败', 'Update failed')); }
    finally { setBusy(false); }
  };

  const removeView = async (index: number) => {
    if (!session) return;
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWizardSession>(calibration.wizardSessionView(session.sessionId, index), { method: 'DELETE', errorLabel: text('删除失败', 'Delete failed') });
      setSession(data);
      await loadHints(data.sessionId);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('删除失败', 'Delete failed')); }
    finally { setBusy(false); }
  };

  const disableOutliers = async () => {
    if (!session) return;
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWizardSession>(calibration.wizardSessionDisableOutliers(session.sessionId), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ useSolveOutlier: true }), errorLabel: text('禁用离群失败', 'Failed to disable outliers')
      });
      setSession(data);
      messageApi.success(text('已禁用求解标记的离群/最差视图，请重新求解', 'Outlier/worst views flagged by the solver are now disabled; solve again'));
      setStep(3);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('操作失败', 'Operation failed')); }
    finally { setBusy(false); }
  };

  const calibrate = async () => {
    if (!session) return;
    setBusy(true);
    try {
      const data = await apiJson<{
        session: CalibrationWizardSession; result: { viewStats?: unknown; rms?: unknown }; hints?: CalibrationWizardHint[];
      }>(calibration.wizardSessionCalibrate(session.sessionId), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          maxViewRms, maxRms, maxPoseViewRms: cameraModel === 'telecentric' ? 0 : maxPoseViewRms, cameraModel,
          telecentricMagnification, telecentricPixelSizeUm, ...insightsOptions,
          workingProfile: workingProfileComplete(workingProfile) ? workingProfile : null
        }),
        errorLabel: text('标定求解失败', 'Calibration solve failed')
      });
      applySessionState(data.session, true);
      setSolveSummary(data.result);
      clearPinned();
      if (Array.isArray(data.hints)) setHints(data.hints);
      const statsRaw = data.result?.viewStats;
      if (typeof statsRaw === 'string') {
        try { setViewStatsRows(JSON.parse(statsRaw)); } catch { setViewStatsRows([]); }
      } else { setViewStatsRows([]); }
      setStep(4);
      messageApi.success(text(`求解完成 · RMS ${Number(data.result?.rms ?? 0).toFixed(4)} px`, `Solve complete · RMS ${Number(data.result?.rms ?? 0).toFixed(4)} px`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('求解失败', 'Solve failed')); }
    finally { setBusy(false); }
  };

  const exportDocument = async () => {
    if (!session) return;
    setBusy(true);
    try {
      const data = await apiJson<{ document?: unknown; hints?: CalibrationWizardHint[] }>(calibration.wizardSessionExport(session.sessionId), { timeoutMs: NO_TIMEOUT, errorLabel: text('导出失败', 'Export failed') });
      const sourceDocument = data.document && typeof data.document === 'object' ? data.document as Record<string, unknown> : {};
      const documentText = JSON.stringify({
        ...sourceDocument, cameraModel, telecentricMagnification, telecentricPixelSizeUm,
        model: session.model ?? null, lastSolveSummary: session.model ? sourceDocument.lastSolveSummary ?? null : null
      }, null, 2);
      setDocumentJson(documentText);
      if (Array.isArray(data.hints)) setHints(data.hints);
      await navigator.clipboard?.writeText(documentText).catch(() => undefined);
      messageApi.success(text('已导出完整会话文档（含视图点与结果），可复制保存', 'Full session document exported (views and results included); copy it to keep it'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('导出失败', 'Export failed')); }
    finally { setBusy(false); }
  };

  const saveIntrinsicAsset = async () => {
    if (!session?.model) return messageApi.warning(text('请先完成内参求解', 'Solve the intrinsics first'));
    if (!intrinsicAssetId.trim() || !intrinsicAssetName.trim()) return messageApi.warning(text('请填写资产 ID 和名称', 'Enter an asset ID and name'));
    setBusy(true);
    try {
      const existing = intrinsicAssets.find((asset) => asset.id === intrinsicAssetId.trim());
      const url = existing ? cameraIntrinsics.versions(existing.id) : cameraIntrinsics.list;
      const body = existing
        ? { sessionId: session.sessionId, note: `Wizard save ${new Date().toISOString()}` }
        : { sessionId: session.sessionId, id: intrinsicAssetId.trim(), name: intrinsicAssetName.trim(), description: 'Camera intrinsic model with source wizard views', note: 'Initial intrinsic calibration' };
      const data = await apiJson<Record<string, unknown>>(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), errorLabel: text('保存相机内参资产失败', 'Failed to save the camera intrinsic asset') });
      const version = Number(data.version ?? data.latestVersion ?? 0);
      if (!Number.isInteger(version) || version < 1) throw new Error(text('服务端未返回有效版本号', 'The server did not return a valid version number'));
      setPinnedAssetId(intrinsicAssetId.trim());
      setPinnedVersion(version);
      setPinnedModel(session.model);
      await refreshIntrinsicAssets();
      messageApi.success(text(`已保存相机内参资产 ${intrinsicAssetId.trim()} V${version}`, `Camera intrinsic asset ${intrinsicAssetId.trim()} V${version} saved`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('保存失败', 'Save failed')); }
    finally { setBusy(false); }
  };

  const loadIntrinsicVersion = async (id: string, version: number) => {
    setBusy(true);
    try {
      const snapshot = await apiJson<CameraIntrinsicVersionSnapshot>(cameraIntrinsics.version(id, String(version)), { errorLabel: text('加载相机内参版本失败', 'Failed to load the camera intrinsic version') });
      const restored = await apiJson<CalibrationWizardSession>(calibration.wizardSessionImport, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ documentJson: snapshot.sourceDocumentJson }), errorLabel: text('恢复标定源视图失败', 'Failed to restore the calibration source views')
      });
      let summary: Record<string, unknown> = {};
      try { summary = JSON.parse(snapshot.summaryJson) as Record<string, unknown>; } catch { /* checksum validation already rejects invalid saved JSON */ }
      applySessionState(restored);
      setSolveSummary(summary);
      const stats = summary.viewStats;
      if (typeof stats === 'string') { try { setViewStatsRows(JSON.parse(stats) as Record<string, unknown>[]); } catch { setViewStatsRows([]); } }
      else setViewStatsRows([]);
      setIntrinsicAssetId(id);
      setIntrinsicAssetName(intrinsicAssets.find((asset) => asset.id === id)?.name ?? id);
      setPinnedAssetId(id);
      setPinnedVersion(version);
      setPinnedModel(snapshot.model);
      setStep(4);
      messageApi.success(text(`已加载相机内参资产 ${id} V${version}`, `Camera intrinsic asset ${id} V${version} loaded`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('加载失败', 'Load failed')); }
    finally { setBusy(false); }
  };

  const publishIntrinsicVersion = async (id: string, version: number, rollback = false) => {
    setBusy(true);
    try {
      const url = rollback ? cameraIntrinsics.rollback(id, String(version)) : cameraIntrinsics.publish(id, String(version));
      await apiJson<unknown>(url, { method: 'POST', errorLabel: text('发布相机内参版本失败', 'Failed to publish the camera intrinsic version') });
      await refreshIntrinsicAssets();
      messageApi.success(rollback
        ? text(`已回滚相机内参资产 ${id} V${version}`, `Camera intrinsic asset ${id} V${version} rolled back`)
        : text(`已发布相机内参资产 ${id} V${version}`, `Camera intrinsic asset ${id} V${version} published`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('发布失败', 'Publish failed')); }
    finally { setBusy(false); }
  };

  const applyModel = async () => {
    if (!session) return;
    setBusy(true);
    try {
      const data = await apiJson<{ calibrationDataJson?: string; calibrationJson?: string }>(calibration.wizardSessionExport(session.sessionId), { timeoutMs: NO_TIMEOUT, errorLabel: text('导出失败', 'Export failed') });
      if (selectedNodeType === 'calibration.cameraIntrinsics') {
        onApplyToSelectedNode({ calibrationDataJson: data.calibrationDataJson ?? '', cameraModel, maxViewRms, maxRms, maxPoseViewRms: cameraModel === 'telecentric' ? 0 : maxPoseViewRms, telecentricMagnification, telecentricPixelSizeUm });
        messageApi.success(text('已将视图 JSON 应用到相机内参节点', 'View JSON applied to the camera intrinsics node'));
      } else if (selectedNodeType === 'image.undistort') {
        if (!session.model) throw new Error(text('相机模型已失效或尚未求解，请先重新运行标定。', 'The camera model is stale or not solved yet; run the calibration again first.'));
        const bound = pinMatchesSession && pinnedAssetId
          ? { intrinsicsAssetId: pinnedAssetId, intrinsicsAssetVersion: pinnedVersion }
          : { intrinsicsAssetId: '', intrinsicsAssetVersion: 0 };
        onApplyToSelectedNode({ calibrationJson: data.calibrationJson ?? '', fisheyeBalance, ...bound });
        messageApi.success(pinMatchesSession
          ? text(`已应用并绑定内参资产 ${pinnedAssetId} V${pinnedVersion}`, `Applied and pinned to intrinsic asset ${pinnedAssetId} V${pinnedVersion}`)
          : text('已将内参模型应用到去畸变节点（未绑定资产版本）', 'Intrinsic model applied to the undistort node (no asset version pinned)'));
      } else {
        onApplyToSelectedNode({
          calibrationDataJson: data.calibrationDataJson ?? '', cameraModel, telecentricMagnification, telecentricPixelSizeUm,
          calibrationJson: session.model ? data.calibrationJson ?? '' : ''
        });
        messageApi.success(text('已导出标定结果（请选择内参或去畸变节点以精确写入）', 'Calibration result exported (select an intrinsics or undistort node for an exact write)'));
      }
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('导出失败', 'Export failed')); }
    finally { setBusy(false); }
  };

  return {
    step, setStep, busy, loadError, session, pattern, setPattern, columns, setColumns, rows, setRows,
    spacingMm, setSpacingMm, minBlurVariance, setMinBlurVariance, minCoverage, setMinCoverage,
    imageWidth, setImageWidth, imageHeight, setImageHeight, importJson, setImportJson,
    documentJson, setDocumentJson, solveSummary, maxViewRms, setMaxViewRms, maxRms, setMaxRms,
    maxPoseViewRms, setMaxPoseViewRms, cameraModel, telecentricMagnification, telecentricPixelSizeUm,
    fisheyeBalance, setFisheyeBalance, hints, cameras, cameraId, setCameraId, previewUrl, previewQuality,
    viewStatsRows, insightsOptions, setInsightsOptions, workingProfile, setWorkingProfile,
    intrinsicAssets, intrinsicAssetId, setIntrinsicAssetId, intrinsicAssetName, setIntrinsicAssetName,
    pinnedAssetId, pinnedVersion, pinMatchesSession, lastSession, enabledCount, guidance,
    refreshIntrinsicAssets, changeCameraModel, changeTelecentricParameters, createSession, uploadImages,
    importCalibrationJson, importDocument, resumeLastSession, dismissLastSession, previewCamera,
    setEnabled, removeView, disableOutliers, calibrate, exportDocument, saveIntrinsicAsset,
    loadIntrinsicVersion, publishIntrinsicVersion, applyModel
  };
}
