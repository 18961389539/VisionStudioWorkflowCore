import { useCallback, useEffect, useMemo, useState } from 'react';
import { Alert, Button, Input, InputNumber, Select, Space, Steps, Table, Tag, Tooltip, Typography, Upload, message } from 'antd';
import type { CameraIntrinsicAssetDescriptor, CameraIntrinsicVersionSnapshot, CalibrationWizardHint, CalibrationWizardSession } from '../domain/types';
import { apiJson, NO_TIMEOUT } from '../services/apiClient';
import { useI18n } from '../i18n/provider';
import DataErrorAlert from './DataErrorAlert';
import { CameraWorkingProfileFields, DEFAULT_INTRINSICS_SOLVE_OPTIONS, IntrinsicsInsightsPanel, IntrinsicsSolveOptionsFields, WorkingProfileSummary, type IntrinsicsSolveOptions } from './CameraIntrinsicsInsightsPanel';
import { normalizeWorkingProfile, pickField, workingProfileComplete, type CameraWorkingProfile } from '../domain/cameraIntrinsicsInsights';
import { calibration, cameraIntrinsics, cameras as cameraEndpoints } from '../services/endpoints';

type Props = {
  canApplyToSelectedNode: boolean;
  selectedNodeType?: string;
  onApplyToSelectedNode: (parameters: Record<string, unknown>) => void;
};

type CameraListItem = { id: string; name?: string; acquisition?: { acquisitionState?: string } };
type QualityIssue = { code: string; verdict: string; label: string; measured: number | null; limit: number | null; unit: string; guidance: string };
type ViewWithIssues = { quality: { issues?: QualityIssue[] } };

function stableJson(value: unknown): string {
  if (Array.isArray(value)) return `[${value.map(stableJson).join(',')}]`;
  if (value && typeof value === 'object') {
    const object = value as Record<string, unknown>;
    return `{${Object.keys(object).sort().map((key) => `${JSON.stringify(key)}:${stableJson(object[key])}`).join(',')}}`;
  }
  return JSON.stringify(value) ?? 'null';
}

const LAST_SESSION_KEY = 'visionstudio.calibration.intrinsics.last-session';

type LastIntrinsicsSession = {
  sessionId: string;
  step: number;
  updatedAt: string;
  cameraId?: string;
  views: number;
  solved: boolean;
};

function readLastIntrinsicsSession(): LastIntrinsicsSession | undefined {
  try {
    const raw = window.localStorage.getItem(LAST_SESSION_KEY);
    if (!raw) return undefined;
    const parsed = JSON.parse(raw) as Partial<LastIntrinsicsSession>;
    return typeof parsed.sessionId === 'string' && parsed.sessionId.trim()
      && typeof parsed.step === 'number' && typeof parsed.updatedAt === 'string'
      && Number.isFinite(Date.parse(parsed.updatedAt))
      ? {
        sessionId: parsed.sessionId,
        step: parsed.step,
        updatedAt: parsed.updatedAt,
        cameraId: typeof parsed.cameraId === 'string' ? parsed.cameraId : undefined,
        views: typeof parsed.views === 'number' ? parsed.views : 0,
        solved: parsed.solved === true
      }
      : undefined;
  } catch {
    return undefined;
  }
}

function writeLastIntrinsicsSession(value: LastIntrinsicsSession): void {
  try { window.localStorage.setItem(LAST_SESSION_KEY, JSON.stringify(value)); } catch { /* 本地存储不可用不影响标定 */ }
}

function clearLastIntrinsicsSession(): void {
  try { window.localStorage.removeItem(LAST_SESSION_KEY); } catch { /* 忽略 */ }
}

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

  useEffect(() => () => {
    if (previewUrl) URL.revokeObjectURL(previewUrl);
  }, [previewUrl]);

  const applySessionState = (next: CalibrationWizardSession, keepProfileIfMissing = false) => {
    setSession(next);
    setCameraModel(next.cameraModel === 'fisheye' || next.cameraModel === 'telecentric' ? next.cameraModel : 'pinhole');
    setTelecentricMagnification(next.telecentricMagnification ?? 0.2);
    setTelecentricPixelSizeUm(next.telecentricPixelSizeUm ?? 3.45);
    const restoredProfile = normalizeWorkingProfile(pickField(next, 'workingProfile', 'WorkingProfile'));
    if (restoredProfile || !keepProfileIfMissing) setWorkingProfile(restoredProfile);
  };

  // 会话本身已落盘；这里只记住"上次做到哪一步"，下次打开向导可一键续做。
  useEffect(() => {
    if (!session) return;
    const record: LastIntrinsicsSession = {
      sessionId: session.sessionId,
      step,
      updatedAt: new Date().toISOString(),
      cameraId,
      views: session.views.length,
      solved: Boolean(session.model)
    };
    writeLastIntrinsicsSession(record);
    setLastSession(record);
  }, [session, step, cameraId]);

  const refresh = async (next: CalibrationWizardSession) => {
    setSession(next);
  };

  const changeCameraModel = (next: 'pinhole' | 'fisheye' | 'telecentric') => {
    if (next === cameraModel) return;
    setCameraModel(next);
    setSession((current) => current ? { ...current, cameraModel: next, model: undefined, lastSolveSummary: null } : current);
    setWorkingProfile((current) => current ? { ...current, lensType: next } : current);
    if (next === 'telecentric') setMaxPoseViewRms(0);
    setSolveSummary(undefined);
    setViewStatsRows([]);
    setPinnedAssetId(undefined);
    setPinnedVersion(0);
    setPinnedModel(undefined);
  };

  const changeTelecentricParameters = (magnification: number, pixelSizeUm: number) => {
    setTelecentricMagnification(magnification);
    setTelecentricPixelSizeUm(pixelSizeUm);
    setSession((current) => current ? {
      ...current,
      telecentricMagnification: magnification,
      telecentricPixelSizeUm: pixelSizeUm,
      model: undefined,
      lastSolveSummary: null
    } : current);
    setSolveSummary(undefined);
    setViewStatsRows([]);
    setPinnedAssetId(undefined);
    setPinnedVersion(0);
    setPinnedModel(undefined);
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
        const data = await apiJson<CalibrationWizardSession>(calibration.wizardSessionViewFromImage(session.sessionId), {
          method: 'POST', body: form, errorLabel: text(`图像 ${file.name} 检测失败`, `Detection failed for image ${file.name}`)
        });
        current = data;
      }
      await refresh(current);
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
      await refresh(data);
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
        body: JSON.stringify({ documentJson }),
        // 会话文档带全部视图的图像数据，可能几十 MB。
        timeoutMs: NO_TIMEOUT,
        errorLabel: text('会话文档导入失败', 'Failed to import the session document')
      });
      applySessionState(data);
      setSolveSummary((data.lastSolveSummary as Record<string, unknown> | null) ?? undefined);
      setStep(data.views?.length ? 2 : 1);
      await loadHints(data.sessionId);
      messageApi.success(text('已从会话文档恢复（含视图与结果）', 'Restored from the session document (views and results included)'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('导入失败', 'Import failed')); }
    finally { setBusy(false); }
  };

  const loadHints = async (sessionId: string) => {
    try {
      const data = await apiJson<{ hints?: CalibrationWizardHint[] }>(calibration.wizardSessionHints(sessionId), { errorLabel: text('读取标定建议失败', 'Failed to load calibration hints') });
      setHints(Array.isArray(data.hints) ? data.hints : []);
    } catch { /* ignore */ }
  };

  const resumeLastSession = async () => {
    if (!lastSession) return;
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWizardSession>(calibration.wizardSession(lastSession.sessionId), { errorLabel: text('恢复上次标定失败', 'Failed to restore the previous calibration session') });
      applySessionState(data);
      setSolveSummary((data.lastSolveSummary as Record<string, unknown> | null) ?? undefined);
      setViewStatsRows([]);
      setPinnedAssetId(undefined);
      setPinnedVersion(0);
      setPinnedModel(undefined);
      if (lastSession.cameraId) setCameraId(lastSession.cameraId);
      await loadHints(data.sessionId);
      // 有模型直接回到导出；有视图回到审核/求解；空会话回到采集。
      const nextStep = data.model ? 4 : data.views.length ? Math.min(Math.max(lastSession.step || 2, 2), 3) : 1;
      setStep(nextStep);
      messageApi.success(text('已恢复上次标定会话', 'Previous calibration session restored'));
    } catch (error) {
      clearLastIntrinsicsSession();
      setLastSession(undefined);
      messageApi.warning(error instanceof Error
        ? text(`上次标定会话已失效：${error.message}`, `Previous calibration session is no longer available: ${error.message}`)
        : text('上次标定会话已失效，请重新创建', 'Previous calibration session is no longer available; create a new one'));
    } finally {
      setBusy(false);
    }
  };

  const previewCamera = async (addIfAccepted: boolean) => {
    if (!session) return messageApi.warning(text('请先创建会话', 'Create a session first'));
    if (!cameraId) return messageApi.warning(text('请选择相机', 'Select a camera'));
    setBusy(true);
    try {
      const data = await apiJson<{
        previewJpegBase64?: string;
        quality?: { verdict?: string; reason?: string };
        session?: CalibrationWizardSession;
        hints?: CalibrationWizardHint[];
        found?: boolean;
      }>(calibration.wizardSessionPreview(session.sessionId), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ cameraId, addIfAccepted, label: `cam-${cameraId}` }), errorLabel: text('相机预览检测失败', 'Camera preview detection failed')
      });
      if (previewUrl) URL.revokeObjectURL(previewUrl);
      if (typeof data.previewJpegBase64 === 'string') {
        const bytes = Uint8Array.from(atob(data.previewJpegBase64), (c) => c.charCodeAt(0));
        const url = URL.createObjectURL(new Blob([bytes], { type: 'image/jpeg' }));
        setPreviewUrl(url);
      }
      setPreviewQuality(`${data.quality?.verdict ?? '?'}: ${data.quality?.reason ?? ''}`);
      if (data.session) await refresh(data.session);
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
      await refresh(data);
      await loadHints(data.sessionId);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('更新失败', 'Update failed')); }
    finally { setBusy(false); }
  };

  const removeView = async (index: number) => {
    if (!session) return;
    setBusy(true);
    try {
      const data = await apiJson<CalibrationWizardSession>(calibration.wizardSessionView(session.sessionId, index), { method: 'DELETE', errorLabel: text('删除失败', 'Delete failed') });
      await refresh(data);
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
      await refresh(data);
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
        session: CalibrationWizardSession;
        result: { viewStats?: unknown; rms?: unknown };
        hints?: CalibrationWizardHint[];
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
      setPinnedAssetId(undefined);
      setPinnedVersion(0);
      setPinnedModel(undefined);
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
      // 导出要回传全部视图图像（可能几十 MB）。
      const data = await apiJson<{ document?: unknown; hints?: CalibrationWizardHint[] }>(calibration.wizardSessionExport(session.sessionId), { timeoutMs: NO_TIMEOUT, errorLabel: text('导出失败', 'Export failed') });
      const sourceDocument = data.document && typeof data.document === 'object' ? data.document as Record<string, unknown> : {};
      const exportedDocument = {
        ...sourceDocument,
        cameraModel,
        telecentricMagnification,
        telecentricPixelSizeUm,
        model: session.model ?? null,
        lastSolveSummary: session.model ? sourceDocument.lastSolveSummary ?? null : null
      };
      const documentText = JSON.stringify(exportedDocument, null, 2);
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
      const url = rollback
        ? cameraIntrinsics.rollback(id, String(version))
        : cameraIntrinsics.publish(id, String(version));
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
      // 导出要回传全部视图图像（可能几十 MB）。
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
          calibrationDataJson: data.calibrationDataJson ?? '',
          cameraModel,
          telecentricMagnification,
          telecentricPixelSizeUm,
          calibrationJson: session.model ? data.calibrationJson ?? '' : ''
        });
        messageApi.success(text('已导出标定结果（请选择内参或去畸变节点以精确写入）', 'Calibration result exported (select an intrinsics or undistort node for an exact write)'));
      }
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('导出失败', 'Export failed')); }
    finally { setBusy(false); }
  };

  const verdictColor = (v: string) => v === 'Pass' ? 'green' : v === 'Warn' ? 'gold' : 'red';

  return (
    <div>
      {contextHolder}
      <DataErrorAlert scope={text('标定基础数据', 'Calibration base data')} error={loadError} onRetry={() => void refreshIntrinsicAssets()} />
      {!session && lastSession && <Alert type="info" showIcon style={{ marginBottom: 12 }}
        title={text(`发现上次未结束的标定：${lastSession.views} 张视图${lastSession.solved ? ' · 已求解' : ''}`, `Previous calibration found: ${lastSession.views} view(s)${lastSession.solved ? ' · solved' : ''}`)}
        description={text(`最后活动 ${new Date(lastSession.updatedAt).toLocaleString()}${lastSession.cameraId ? ` · 相机 ${lastSession.cameraId}` : ''}。会话保存在服务器，可继续采集、审核或求解。`, `Last activity ${new Date(lastSession.updatedAt).toLocaleString()}${lastSession.cameraId ? ` · camera ${lastSession.cameraId}` : ''}. The session is stored on the server; continue capture, review or solve.`)}
        action={<Space>
          <Button size="small" type="primary" loading={busy} onClick={() => void resumeLastSession()}>{text('继续上次', 'Resume')}</Button>
          <Button size="small" onClick={() => { clearLastIntrinsicsSession(); setLastSession(undefined); }}>{text('忽略', 'Dismiss')}</Button>
        </Space>} />}
      <Steps size="small" current={step} items={stepTitles.map((title) => ({ title }))} style={{ marginBottom: 16 }}
        onChange={(value) => setStep(value)} />
      <Alert type="info" showIcon style={{ marginBottom: 12 }}
        title={text('相机内参向导（Batch F）', 'Camera intrinsics wizard (Batch F)')}
        description={text('会话落盘 · 质量审核与离群处理 · JLVision 多项式针孔 / 物方远心模型、OpenCV 鱼眼模型 · SQLite 不可变内参版本、发布/回滚 · 可绑定到去畸变节点。远心倍率和像元尺寸请按镜头与相机数据表填写。',
          'Sessions saved to disk · quality review and outlier handling · JLVision polynomial pinhole / object-space telecentric models, OpenCV fisheye model · immutable intrinsic versions in SQLite with publish/rollback · bindable to undistort nodes. Take the telecentric magnification and pixel size from the lens and camera datasheets.')} />
      <Typography.Paragraph type="secondary">{guidance}</Typography.Paragraph>
      {hints.length > 0 && (
        <Alert type="warning" showIcon style={{ marginBottom: 12 }}
          title={text('建议下一姿态（规则提示，非自动规划）', 'Suggested next pose (rule-based hint, not automatic planning)')}
          description={<ul style={{ margin: 0, paddingLeft: 18 }}>{hints.map((h) => <li key={h.code}>{h.message}</li>)}</ul>} />
      )}

      {step === 0 && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          <Space wrap>
            <Select value={pattern} onChange={setPattern} style={{ width: 160 }} options={[
              { value: 'chessboard', label: text('棋盘格', 'Chessboard') }, { value: 'circles', label: text('对称圆点阵', 'Symmetric dot grid') }
            ]} />
            <Space.Compact><Space.Addon>{text('列', 'Cols')}</Space.Addon><InputNumber min={2} max={30} value={columns} onChange={(v) => setColumns(Number(v ?? 7))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('行', 'Rows')}</Space.Addon><InputNumber min={2} max={30} value={rows} onChange={(v) => setRows(Number(v ?? 6))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('间距 mm', 'Spacing mm')}</Space.Addon><InputNumber min={0.001} max={10000} step={0.1} value={spacingMm} onChange={(v) => setSpacingMm(Number(v ?? 10))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('最小清晰度', 'Min sharpness')}</Space.Addon><InputNumber min={0} value={minBlurVariance} onChange={(v) => setMinBlurVariance(Number(v ?? 0))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('最小覆盖', 'Min coverage')}</Space.Addon><InputNumber min={0} max={1} step={0.01} value={minCoverage} onChange={(v) => setMinCoverage(Number(v ?? 0))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('宽', 'Width')}</Space.Addon><InputNumber min={16} value={imageWidth ?? undefined} onChange={(v) => setImageWidth(v == null ? null : Number(v))} placeholder={text('可选', 'Optional')} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('高', 'Height')}</Space.Addon><InputNumber min={16} value={imageHeight ?? undefined} onChange={(v) => setImageHeight(v == null ? null : Number(v))} placeholder={text('可选', 'Optional')} /></Space.Compact>
          </Space>
          <Button type="primary" loading={busy} onClick={createSession}>{text('创建向导会话', 'Create wizard session')}</Button>
          <Input.TextArea rows={4} value={documentJson} onChange={(e) => setDocumentJson(e.target.value)}
            placeholder={text('或粘贴完整会话 documentJson（intrinsics-wizard-v1）以恢复上次进度', 'Or paste a full session documentJson (intrinsics-wizard-v1) to restore previous progress')} />
          <Button loading={busy} disabled={!documentJson.trim()} onClick={() => void importDocument()}>{text('从会话文档恢复', 'Restore from session document')}</Button>
        </Space>
      )}

      {step === 1 && session && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          <Typography.Text code>session {session.sessionId}</Typography.Text>
          <Space wrap>
            <Select
              style={{ minWidth: 220 }}
              placeholder={text('选择相机', 'Select a camera')}
              value={cameraId}
              onChange={setCameraId}
              options={cameras.map((c) => ({ value: c.id, label: `${c.id}${c.acquisition?.acquisitionState ? ` (${c.acquisition.acquisitionState})` : ''}` }))}
            />
            <Button loading={busy} onClick={() => void previewCamera(false)}>{text('刷新检测预览', 'Refresh detection preview')}</Button>
            <Button type="primary" loading={busy} onClick={() => void previewCamera(true)}>{text('检测并接受当前帧', 'Detect and accept current frame')}</Button>
          </Space>
          {previewUrl && (
            <div>
              <Typography.Text type="secondary">{previewQuality}</Typography.Text>
              <div><img src={previewUrl} alt="board preview" style={{ maxWidth: '100%', maxHeight: 320, border: '1px solid var(--vs-border-panel)' }} /></div>
            </div>
          )}
          <Upload.Dragger multiple accept="image/*" disabled={busy} beforeUpload={() => false}
            onChange={(info) => {
              const files = info.fileList.map((f) => f.originFileObj).filter(Boolean) as File[];
              if (files.length) void uploadImages(files);
            }}>
            <p>{text('拖拽或点击上传标定板图像（将调用 detectBoard + 质量门控）', 'Drag or click to upload calibration board images (runs detectBoard with quality gating)')}</p>
          </Upload.Dragger>
          <Input.TextArea rows={6} value={importJson} onChange={(e) => setImportJson(e.target.value)}
            placeholder={text('或粘贴 calibrationDataJson：{"imageWidth":...,"imageHeight":...,"views":[...]}', 'Or paste calibrationDataJson: {"imageWidth":...,"imageHeight":...,"views":[...]}')} />
          <Space>
            <Button loading={busy} onClick={importCalibrationJson} disabled={!importJson.trim()}>{text('导入 JSON 视图', 'Import JSON views')}</Button>
            <Button onClick={() => setStep(2)} disabled={!session.views.length}>{text('去审核', 'Go to review')}</Button>
          </Space>
        </Space>
      )}

      {step === 2 && session && (
        <Space orientation="vertical" style={{ width: '100%' }}>
          <Table size="small" rowKey="index" pagination={false} dataSource={session.views} scroll={{ y: 320 }}
            columns={[
              { title: '#', dataIndex: 'index', width: 48 },
              { title: text('标签', 'Label'), dataIndex: 'label', width: 140 },
              { title: text('启用', 'Enabled'), width: 70, render: (_: unknown, row) => (
                <Button size="small" type={row.enabled ? 'primary' : 'default'} onClick={() => void setEnabled(row.index, !row.enabled)}>
                  {row.enabled ? text('开', 'On') : text('关', 'Off')}
                </Button>
              ) },
              { title: text('质量', 'Quality'), width: 90, render: (_: unknown, row) => <Tag color={verdictColor(row.quality.verdict)}>{row.quality.verdict}</Tag> },
              { title: text('角点', 'Corners'), width: 80, render: (_: unknown, row) => `${row.quality.cornerCount}/${row.quality.expectedCorners}` },
              { title: text('覆盖', 'Coverage'), width: 110, render: (_: unknown, row) => `${(row.quality.coverageX * 100).toFixed(0)}%×${(row.quality.coverageY * 100).toFixed(0)}%` },
              { title: text('清晰度', 'Sharpness'), width: 90, render: (_: unknown, row) => row.quality.blurVariance.toFixed(1) },
              { title: text('未通过项', 'Failed checks'), width: 180, render: (_: unknown, row) => {
                const issues = (row as unknown as ViewWithIssues).quality.issues ?? [];
                return issues.length
                  ? <Space size={4} wrap>{issues.map((issue, i) => <Tooltip key={`${issue.code}-${i}`} title={`${issue.label}: ${issue.measured ?? '—'} / ${issue.limit ?? '—'} ${issue.unit} · ${issue.guidance}`}>
                      <Tag color={issue.verdict === 'Fail' ? 'error' : 'warning'}>{issue.code}</Tag>
                    </Tooltip>)}</Space>
                  : <span>—</span>;
              } },
              { title: text('说明', 'Notes'), render: (_: unknown, row) => <span title={row.quality.guidance}>{row.quality.reason}</span> },
              { title: '', width: 64, render: (_: unknown, row) => <Button size="small" danger onClick={() => void removeView(row.index)}>{text('删除', 'Delete')}</Button> }
            ]} />
          <Space>
            <Button onClick={() => setStep(1)}>{text('继续采集', 'Continue capture')}</Button>
            <Button type="primary" disabled={enabledCount < 3} onClick={() => setStep(3)}>{text(`去求解（已启用 ${enabledCount}）`, `Go to solve (${enabledCount} enabled)`)}</Button>
          </Space>
        </Space>
      )}

      {step === 3 && session && (
        <Space orientation="vertical" size="middle">
          <Space>
            <Select value={cameraModel} onChange={changeCameraModel} style={{ width: 220 }} options={[
              { value: 'pinhole', label: text('针孔（JLVision 多项式）', 'Pinhole (JLVision polynomial)') },
              { value: 'fisheye', label: text('鱼眼（OpenCV 四系数）', 'Fisheye (OpenCV 4-coefficient)') },
              { value: 'telecentric', label: text('物方远心（JLVision 多项式）', 'Object-space telecentric (JLVision polynomial)') }
            ]} />
            {cameraModel === 'telecentric' && <>
              <Space.Compact><Space.Addon>{text('镜头倍率', 'Lens magnification')}</Space.Addon><InputNumber min={0.001} max={10} step={0.01} value={telecentricMagnification} onChange={(value) => changeTelecentricParameters(Number(value ?? 0.2), telecentricPixelSizeUm)} /></Space.Compact>
              <Space.Compact><Space.Addon>{text('像元尺寸 μm', 'Pixel size μm')}</Space.Addon><InputNumber min={0.1} max={100} step={0.01} value={telecentricPixelSizeUm} onChange={(value) => changeTelecentricParameters(telecentricMagnification, Number(value ?? 3.45))} /></Space.Compact>
            </>}
            <Space.Compact><Space.Addon>{text('单视图 RMS 上限', 'Max per-view RMS')}</Space.Addon><InputNumber min={0} max={100} step={0.1} value={maxViewRms} onChange={(v) => setMaxViewRms(Number(v ?? 0))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('拟合模型单视图 RMS 上限', 'Max fitted-model per-view RMS')}</Space.Addon><InputNumber min={0} max={100} step={0.1} value={maxPoseViewRms} disabled={cameraModel === 'telecentric'} onChange={(v) => setMaxPoseViewRms(Number(v ?? 0))} /></Space.Compact>
            <Space.Compact><Space.Addon>{text('模型 RMS 上限', 'Max model RMS')}</Space.Addon><InputNumber min={0} max={1000} step={0.1} value={maxRms} onChange={(v) => setMaxRms(Number(v ?? 0))} /></Space.Compact>
            <Button type="primary" loading={busy} disabled={enabledCount < 3} onClick={calibrate}>{text('运行内参标定', 'Run intrinsic calibration')}</Button>
          </Space>
          <IntrinsicsSolveOptionsFields value={insightsOptions} onChange={setInsightsOptions} viewCount={enabledCount} />
          <CameraWorkingProfileFields value={workingProfile} onChange={setWorkingProfile} lensType={cameraModel}
            defaultWidth={session.imageWidth ?? imageWidth} defaultHeight={session.imageHeight ?? imageHeight}
            telecentricMagnification={telecentricMagnification} telecentricPixelSizeUm={telecentricPixelSizeUm} />
          <Typography.Text type="secondary">{text('0 = 关闭门控。针孔与远心单视图门限采用平面预检；鱼眼采用拟合模型逐视图重投影。远心倍率和像元尺寸初值应来自数据表；远心投影不提供针孔位姿 RMS。',
            '0 disables the gate. Pinhole and telecentric per-view limits use the planar pre-check; fisheye uses per-view reprojection of the fitted model. Initial telecentric magnification and pixel size should come from the datasheets; telecentric projection has no pinhole pose RMS.')}</Typography.Text>
        </Space>
      )}

      {step === 4 && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          {solveSummary && (
            <Alert type="success" showIcon title={text(`RMS ${Number(solveSummary.rms ?? 0).toFixed(4)} px · 启用视图 ${String(solveSummary.enabledViews ?? enabledCount)}`, `RMS ${Number(solveSummary.rms ?? 0).toFixed(4)} px · ${String(solveSummary.enabledViews ?? enabledCount)} view(s) enabled`)}
              description={text(`最差视图索引 ${String(solveSummary.worstViewIndex ?? '无')} · 离群: ${String((solveSummary.nodeSummary as Record<string, unknown> | undefined)?.outlierViewIndex ?? '无')}`, `Worst view index ${String(solveSummary.worstViewIndex ?? 'none')} · outlier: ${String((solveSummary.nodeSummary as Record<string, unknown> | undefined)?.outlierViewIndex ?? 'none')}`)} />
          )}
          {viewStatsRows.length > 0 && (
            <Table size="small" pagination={false} rowKey={(r) => String(r.index)} dataSource={viewStatsRows}
              columns={[
                { title: 'view', dataIndex: 'index', width: 60 },
                { title: 'covX', render: (_: unknown, r) => Number(r.coverageX ?? 0).toFixed(2) },
                { title: 'covY', render: (_: unknown, r) => Number(r.coverageY ?? 0).toFixed(2) },
                { title: 'H-RMS', render: (_: unknown, r) => r.homographyRms == null ? '-' : Number(r.homographyRms).toFixed(3) },
                { title: 'Model-RMS', render: (_: unknown, r) => r.poseReprojectionRms == null ? '-' : Number(r.poseReprojectionRms).toFixed(3) },
                { title: text('留出', 'Held-out'), width: 80, render: (_: unknown, r) => r.heldOut ? <Tag color="purple">{text('留出', 'Held-out')}</Tag> : null }
              ]} />
          )}
          <WorkingProfileSummary profile={workingProfile}
            solvedProfile={normalizeWorkingProfile(pickField(session?.model, 'workingProfile', 'WorkingProfile'))}
            onEdit={() => setStep(3)} />
          <IntrinsicsInsightsPanel summary={solveSummary} />
          <Space wrap>
            <Space.Compact style={{ width: 300 }}><Space.Addon>{text('资产 ID', 'Asset ID')}</Space.Addon><Input value={intrinsicAssetId} onChange={(event) => setIntrinsicAssetId(event.target.value)} /></Space.Compact>
            <Space.Compact style={{ width: 330 }}><Space.Addon>{text('名称', 'Name')}</Space.Addon><Input value={intrinsicAssetName} onChange={(event) => setIntrinsicAssetName(event.target.value)} /></Space.Compact>
            <Button type="primary" loading={busy} disabled={!session?.model} onClick={() => void saveIntrinsicAsset()}>
              {intrinsicAssets.some((asset) => asset.id === intrinsicAssetId.trim()) ? text('保存新版本', 'Save new version') : text('创建版本资产', 'Create versioned asset')}
            </Button>
            <Button loading={busy} onClick={() => void refreshIntrinsicAssets()}>{text('刷新资产', 'Refresh assets')}</Button>
            {pinMatchesSession && pinnedAssetId && <Tag color="green">{text(`绑定 ${pinnedAssetId} V${pinnedVersion}`, `Pinned ${pinnedAssetId} V${pinnedVersion}`)}</Tag>}
          </Space>
          {selectedNodeType === 'image.undistort' && cameraModel === 'fisheye' && (
            <Space>
              <Space.Compact><Space.Addon>{text('鱼眼视场平衡', 'Fisheye balance')}</Space.Addon><InputNumber min={0} max={1} step={0.01} value={fisheyeBalance} onChange={(value) => setFisheyeBalance(Number(value ?? 0))} /></Space.Compact>
              <Typography.Text type="secondary">{text('0 收紧校正视场，1 保留更多视场并允许边缘留黑。', '0 tightens the rectified field of view; 1 keeps more of the field and allows black edges.')}</Typography.Text>
            </Space>
          )}
          <Table size="small" rowKey="id" pagination={false} dataSource={intrinsicAssets} scroll={{ x: 900, y: 220 }}
            columns={[
              { title: text('资产', 'Asset'), width: 240, render: (_: unknown, row: CameraIntrinsicAssetDescriptor) => <><b>{row.name}</b><div><Typography.Text type="secondary" code>{row.id}</Typography.Text></div></> },
              { title: text('已发布', 'Published'), width: 90, render: (_: unknown, row: CameraIntrinsicAssetDescriptor) => row.publishedVersion ? <Tag color="green">V{row.publishedVersion}</Tag> : <Tag>{text('无', 'None')}</Tag> },
              { title: text('版本 / 加载 / 发布', 'Version / load / publish'), render: (_: unknown, row: CameraIntrinsicAssetDescriptor) => <Space wrap>{row.versions.map((version) => <Space key={version.version} size={4}><Button size="small" loading={busy} type={version.published ? 'primary' : 'default'} onClick={() => void loadIntrinsicVersion(row.id, version.version)}>{text('加载', 'Load')} V{version.version}</Button>{version.published ? <Tag color="green">{text('生效', 'Active')}</Tag> : <Button size="small" loading={busy} onClick={() => void publishIntrinsicVersion(row.id, version.version, Boolean(row.publishedVersion && version.version < row.latestVersion))}>{row.publishedVersion && version.version < row.latestVersion ? text(`回滚到 V${version.version}`, `Roll back to V${version.version}`) : text(`发布 V${version.version}`, `Publish V${version.version}`)}</Button>}</Space>)}</Space> }
            ]} />
          <Space wrap>
            <Button danger loading={busy} onClick={() => void disableOutliers()}>{text('禁用离群/最差视图', 'Disable outlier/worst views')}</Button>
            <Button loading={busy} onClick={() => void exportDocument()}>{text('导出完整会话文档', 'Export full session document')}</Button>
            <Button type="primary" loading={busy} disabled={!canApplyToSelectedNode} onClick={applyModel}>
              {text('应用到所选节点', 'Apply to selected node')}{selectedNodeType ? `（${selectedNodeType}）` : ''}
            </Button>
            <Button onClick={() => setStep(2)}>{text('返回审核', 'Back to review')}</Button>
          </Space>
          {documentJson && <Input.TextArea rows={5} value={documentJson} readOnly />}
        </Space>
      )}
    </div>
  );
}
