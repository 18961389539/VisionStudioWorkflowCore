import { useCallback, useEffect, useMemo, useState } from 'react';
import type { MessageInstance } from 'antd/es/message/interface';
import type {
  HandEyeCalibrationAssetDescriptor,
  HandEyeCalibrationVersionSnapshot,
  HandEyeWizardSessionDocument,
  HandEyeWizardSessionSummary
} from '../domain/types';
import type { Lang } from '../i18n/lang';
import { apiJson } from '../services/apiClient';
import { calibration, handEyeCalibrations } from '../services/endpoints';
import { download, findNearCoincidentPairs, type HandEyeResidualRow } from './handEyeWizardShared';
import {
  computeFrameSummary,
  computeHandEyeClosures,
  computeHandEyePrecheck,
  extractOutlierIndices,
  rowsFromCsv,
  rowsFromSamplesJson,
  toSamplesJson,
  type Pose,
  type SampleRow
} from './handEyeGeometry';

export type LastHandEyeSession = {
  sessionId: string;
  name: string;
  sampleCount: number;
  solved: boolean;
  updatedAt: string;
};

export type SolveSnapshot = {
  result: Record<string, unknown>;
  residuals: HandEyeResidualRow[];
  weights: number[];
  samples: SampleRow[];
  excludedIndices: number[];
};

type SolvePayload = { data: Record<string, unknown>; rows: HandEyeResidualRow[]; weights: number[] };

const LAST_SESSION_KEY = 'visionstudio.calibration.handeye.last-session';

const INITIAL_SAMPLES: SampleRow[] = [
  { key: '0', robotX: 0, robotY: 0, robotThetaDeg: -20, visionX: 0, visionY: 0, visionThetaDeg: 10 },
  { key: '1', robotX: 40, robotY: 10, robotThetaDeg: -5, visionX: 12, visionY: -3, visionThetaDeg: 25 },
  { key: '2', robotX: 80, robotY: -20, robotThetaDeg: 15, visionX: 28, visionY: 8, visionThetaDeg: 45 },
  { key: '3', robotX: -10, robotY: 50, robotThetaDeg: 30, visionX: -5, visionY: 20, visionThetaDeg: 60 }
];

const INITIAL_DRAFT = { robotX: 0, robotY: 0, robotThetaDeg: 0, visionX: 0, visionY: 0, visionThetaDeg: 0 };

function readLastHandEyeSession(): LastHandEyeSession | undefined {
  try {
    const raw = window.localStorage.getItem(LAST_SESSION_KEY);
    if (!raw) return undefined;
    const parsed = JSON.parse(raw) as Partial<LastHandEyeSession>;
    return typeof parsed.sessionId === 'string' && parsed.sessionId.trim()
      && typeof parsed.updatedAt === 'string' && Number.isFinite(Date.parse(parsed.updatedAt))
      ? {
        sessionId: parsed.sessionId,
        name: typeof parsed.name === 'string' ? parsed.name : parsed.sessionId,
        sampleCount: typeof parsed.sampleCount === 'number' ? parsed.sampleCount : 0,
        solved: parsed.solved === true,
        updatedAt: parsed.updatedAt
      }
      : undefined;
  } catch {
    return undefined;
  }
}

function writeLastHandEyeSession(value: LastHandEyeSession): void {
  try { window.localStorage.setItem(LAST_SESSION_KEY, JSON.stringify(value)); } catch { /* 本地存储不可用不影响标定 */ }
}

function clearLastHandEyeSession(): void {
  try { window.localStorage.removeItem(LAST_SESSION_KEY); } catch { /* 忽略 */ }
}

type UseHandEyeWizardSessionParams = {
  lang: Lang;
  text: (zh: string, en: string) => string;
  messageApi: MessageInstance;
  selectedNodeType?: string;
  onApplyToSelectedNode: (parameters: Record<string, unknown>) => void;
};

export function useHandEyeWizardSession({
  lang, text, messageApi, selectedNodeType, onApplyToSelectedNode
}: UseHandEyeWizardSessionParams) {
  const [step, setStep] = useState(0);
  const [busy, setBusy] = useState(false);
  const [mode, setMode] = useState('eyeInHand');
  const [sourceFrame, setSourceFrame] = useState('Camera');
  const [targetFrame, setTargetFrame] = useState('');
  const [unit, setUnit] = useState('mm');
  const [sourceUnit, setSourceUnit] = useState('mm');
  const [maxTranslationError, setMaxTranslationError] = useState(0);
  const [maxAngleErrorDeg, setMaxAngleErrorDeg] = useState(0);
  const [angularWeight, setAngularWeight] = useState(50);
  const [visionScale, setVisionScale] = useState(1);
  const [robustLoss, setRobustLoss] = useState('none');
  const [samples, setSamples] = useState<SampleRow[]>(INITIAL_SAMPLES);
  const [draft, setDraft] = useState(INITIAL_DRAFT);
  const [result, setResult] = useState<Record<string, unknown>>();
  const [residuals, setResiduals] = useState<HandEyeResidualRow[]>([]);
  const [robustWeights, setRobustWeights] = useState<number[]>([]);
  const [selectedForExclusion, setSelectedForExclusion] = useState<number[]>([]);
  const [baseline, setBaseline] = useState<SolveSnapshot | undefined>();
  const [sessionId, setSessionId] = useState<string>();
  const [sessionName, setSessionName] = useState('');
  const [sessions, setSessions] = useState<HandEyeWizardSessionSummary[]>([]);
  const [assets, setAssets] = useState<HandEyeCalibrationAssetDescriptor[]>([]);
  const [assetId, setAssetId] = useState('');
  const [assetName, setAssetName] = useState('');
  const [assetVersions, setAssetVersions] = useState<Record<string, number>>({});
  const [pinnedAssetId, setPinnedAssetId] = useState<string>();
  const [pinnedVersion, setPinnedVersion] = useState(0);
  const [lastSession, setLastSession] = useState<LastHandEyeSession | undefined>(() => readLastHandEyeSession());

  const samplesJson = useMemo(() => toSamplesJson(samples), [samples]);
  const precheck = useMemo(() => computeHandEyePrecheck(samples, visionScale, text), [samples, visionScale, text]);
  const nearCoincidentPairs = useMemo(() => findNearCoincidentPairs(samples, visionScale), [samples, visionScale]);
  const effectiveTargetFrame = targetFrame.trim() || (mode === 'eyeInHand' ? 'RobotTool' : 'RobotBase');
  const frameSummary = useMemo(
    () => computeFrameSummary(samples, visionScale, sourceUnit, unit, text),
    [samples, visionScale, sourceUnit, unit, text]
  );
  const outlierIndices = useMemo(() => extractOutlierIndices(result, residuals), [result, residuals]);
  const heldOutTranslationValue = result?.heldOutTranslationRms;
  const heldOutTranslationRms = typeof heldOutTranslationValue === 'number' && Number.isFinite(heldOutTranslationValue)
    ? heldOutTranslationValue : undefined;
  const heldOutAngleValue = result?.heldOutAngleRmsDeg;
  const heldOutAngleRmsDeg = typeof heldOutAngleValue === 'number' && Number.isFinite(heldOutAngleValue)
    ? heldOutAngleValue : undefined;
  const closures = useMemo(
    () => computeHandEyeClosures(samples, result?.pose as Pose | undefined, mode, visionScale),
    [samples, result, mode, visionScale]
  );

  const refreshSessions = useCallback(async () => {
    try {
      const data = await apiJson<HandEyeWizardSessionSummary[]>(calibration.wizardHandEyeSessions, { errorLabel: text('读取手眼会话列表失败', 'Failed to load the hand-eye session list') });
      if (Array.isArray(data)) setSessions(data);
    } catch { /* session list is best-effort */ }
  }, [text]);

  const refreshAssets = useCallback(async () => {
    try {
      const data = await apiJson<HandEyeCalibrationAssetDescriptor[]>(handEyeCalibrations.list, { errorLabel: text('读取手眼资产列表失败', 'Failed to load the hand-eye asset list') });
      if (Array.isArray(data)) setAssets(data);
    } catch { /* asset list is best-effort */ }
  }, [text]);

  useEffect(() => { void refreshSessions(); void refreshAssets(); }, [refreshSessions, refreshAssets]);

  const clearSolveState = () => {
    setResult(undefined);
    setResiduals([]);
    setRobustWeights([]);
    setSelectedForExclusion([]);
    setBaseline(undefined);
  };

  const addSample = () => {
    setSamples((prev) => [...prev, { key: String(Date.now()), ...draft }]);
    messageApi.success(text('已添加位姿对', 'Pose pair added'));
  };

  const removeSample = (key: string) => setSamples((prev) => prev.filter((s) => s.key !== key));

  const removeWorst = () => {
    if (!residuals.length || !result) return;
    const worstIndex = Number(result.worstSampleIndex);
    if (!Number.isInteger(worstIndex)) return;
    setSamples((prev) => prev.filter((_, i) => i !== worstIndex));
    clearSolveState();
    setStep(1);
    messageApi.info(text(`已移除综合残差最大样本 #${worstIndex}，请重新求解`, `Removed sample #${worstIndex} with the worst overall residual; solve again`));
  };

  const callSolve = useCallback(async (samplesToUse: SampleRow[]): Promise<SolvePayload> => {
    const data = await apiJson<Record<string, unknown>>(calibration.wizardHandEyeSolve, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        samplesJson: toSamplesJson(samplesToUse), mode, maxTranslationError, maxAngleErrorDeg,
        sourceFrame, targetFrame, unit, sourceUnit, angularWeight, visionScale, robustLoss
      }),
      errorLabel: text('手眼求解失败', 'Hand-eye solve failed')
    });
    let rows: HandEyeResidualRow[] = [];
    try { rows = JSON.parse(String(data.sampleResidualsJson ?? '[]')) as HandEyeResidualRow[]; } catch { rows = []; }
    let weights: number[] = [];
    try {
      const parsed = JSON.parse(String(data.robustWeightsJson ?? '[]')) as unknown[];
      if (Array.isArray(parsed)) {
        weights = parsed.map((value) => Number(value)).map((value) => (Number.isFinite(value) ? value : 1));
      }
    } catch { weights = []; }
    if (weights.length === 0) {
      weights = rows.map((row) => (typeof row.robustWeight === 'number' && Number.isFinite(row.robustWeight) ? row.robustWeight : 1));
    }
    return { data, rows, weights };
  }, [mode, maxTranslationError, maxAngleErrorDeg, sourceFrame, targetFrame, unit, sourceUnit, angularWeight, visionScale, robustLoss, text]);

  const solve = async () => {
    setBusy(true);
    try {
      const solved = await callSolve(samples);
      setResult(solved.data);
      setResiduals(solved.rows);
      setRobustWeights(solved.weights);
      setSelectedForExclusion([]);
      setBaseline(undefined);
      setStep(2);
      messageApi.success(text(`求解完成 · 平移 RMS ${Number(solved.data.translationRms ?? 0).toFixed(4)} · 角度 RMS ${Number(solved.data.angleRmsDeg ?? 0).toFixed(3)}°`, `Solve complete · translation RMS ${Number(solved.data.translationRms ?? 0).toFixed(4)} · angle RMS ${Number(solved.data.angleRmsDeg ?? 0).toFixed(3)}°`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('求解失败', 'Solve failed')); }
    finally { setBusy(false); }
  };

  const toggleExclusion = (index: number, checked: boolean) => {
    setSelectedForExclusion((prev) => (checked
      ? [...new Set([...prev, index])].sort((a, b) => a - b)
      : prev.filter((value) => value !== index)));
  };

  const selectOutlierSamples = () => {
    if (!result) return;
    if (outlierIndices.length === 0) {
      messageApi.info(text('未发现异常样本', 'No outlier samples found'));
      return;
    }
    setSelectedForExclusion([...outlierIndices]);
  };

  const excludeSelectedAndCompare = async () => {
    if (!result || residuals.length === 0) return;
    const excluded = [...selectedForExclusion].filter((index) => index >= 0 && index < samples.length).sort((a, b) => a - b);
    if (excluded.length === 0) return void messageApi.warning(text('请先勾选要排除的样本', 'Select samples to exclude first'));
    if (samples.length - excluded.length < 4) return void messageApi.warning(text('至少保留 4 对位姿', 'Keep at least 4 pose pairs'));
    const remaining = samples.filter((_, index) => !excluded.includes(index));
    setBusy(true);
    try {
      const solved = await callSolve(remaining);
      setBaseline({ result, residuals, weights: robustWeights, samples: [...samples], excludedIndices: excluded });
      setSamples(remaining);
      setResult(solved.data);
      setResiduals(solved.rows);
      setRobustWeights(solved.weights);
      setSelectedForExclusion([]);
      messageApi.success(text(`已排除样本 #${excluded.join(', #')} 并重新求解，下方可并排对比两次解`, `Excluded sample(s) #${excluded.join(', #')} and re-solved; compare both solutions below`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('求解失败', 'Solve failed')); }
    finally { setBusy(false); }
  };

  const restoreBaseline = () => {
    if (!baseline) return;
    setSamples(baseline.samples);
    setResult(baseline.result);
    setResiduals(baseline.residuals);
    setRobustWeights(baseline.weights);
    setSelectedForExclusion([]);
    setBaseline(undefined);
    messageApi.info(text('已恢复排除前的样本与解', 'Restored the samples and solution before exclusion'));
  };

  const saveSession = async (): Promise<string | undefined> => {
    const name = sessionName.trim() || text(`手眼会话 ${new Date().toLocaleString()}`, `Hand-eye session ${new Date().toLocaleString()}`);
    const data = await apiJson<HandEyeWizardSessionDocument>(calibration.wizardHandEyeSessions, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        sessionId, name, samplesJson, mode, angularWeight, visionScale, robustLoss,
        maxTranslationError, maxAngleErrorDeg, sourceFrame, targetFrame, unit, sourceUnit,
        lastSolveSummaryJson: result?.summary ? JSON.stringify(result.summary) : null
      }),
      errorLabel: text('保存会话失败', 'Failed to save the session')
    });
    setSessionId(data.sessionId);
    setSessionName(data.name);
    writeLastHandEyeSession({
      sessionId: data.sessionId, name: data.name, sampleCount: samples.length, solved: Boolean(result), updatedAt: new Date().toISOString()
    });
    setLastSession(readLastHandEyeSession());
    await refreshSessions();
    return data.sessionId;
  };

  const handleSaveSession = async () => {
    setBusy(true);
    try { await saveSession(); messageApi.success(text('会话已保存（刷新后可恢复）', 'Session saved (restorable after refresh)')); }
    catch (error) { messageApi.error(error instanceof Error ? error.message : text('保存失败', 'Save failed')); }
    finally { setBusy(false); }
  };

  const applyDocument = (document: HandEyeWizardSessionDocument) => {
    setSamples(rowsFromSamplesJson(document.samplesJson, lang));
    setMode(document.mode);
    setAngularWeight(document.angularWeight);
    setVisionScale(document.visionScale);
    setRobustLoss(document.robustLoss);
    setMaxTranslationError(document.maxTranslationError);
    setMaxAngleErrorDeg(document.maxAngleErrorDeg);
    setSourceFrame(document.sourceFrame);
    setTargetFrame(document.targetFrame);
    setUnit(document.unit);
    setSourceUnit(document.sourceUnit);
    setSessionId(document.sessionId);
    setSessionName(document.name);
    clearSolveState();
  };

  const loadSession = async (id: string) => {
    setBusy(true);
    try {
      const data = await apiJson<HandEyeWizardSessionDocument>(calibration.wizardHandEyeSession(id), { errorLabel: text('加载会话失败', 'Failed to load the session') });
      applyDocument(data);
      const sampleCount = rowsFromSamplesJson(data.samplesJson, lang).length;
      writeLastHandEyeSession({
        sessionId: data.sessionId, name: data.name, sampleCount, solved: Boolean(data.lastSolveSummaryJson), updatedAt: new Date().toISOString()
      });
      setLastSession(readLastHandEyeSession());
      setStep(1);
      messageApi.success(text(`已加载会话「${data.name}」`, `Session "${data.name}" loaded`));
    } catch (error) {
      if (lastSession?.sessionId === id) {
        clearLastHandEyeSession();
        setLastSession(undefined);
        messageApi.error(error instanceof Error
          ? text(`上次手眼会话已失效：${error.message}`, `Previous hand-eye session is no longer available: ${error.message}`)
          : text('上次手眼会话已失效，请重新创建', 'Previous hand-eye session is no longer available; create a new one'));
      } else {
        messageApi.error(error instanceof Error ? error.message : text('加载失败', 'Load failed'));
      }
    } finally { setBusy(false); }
  };

  const resumeLastSession = async () => { if (lastSession && !busy) await loadSession(lastSession.sessionId); };
  const dismissLastSession = () => { clearLastHandEyeSession(); setLastSession(undefined); };

  const deleteSession = async (id: string) => {
    setBusy(true);
    try {
      await apiJson<unknown>(calibration.wizardHandEyeSession(id), { method: 'DELETE', errorLabel: text('删除会话失败', 'Failed to delete the session') });
      if (sessionId === id) { setSessionId(undefined); setSessionName(''); }
      if (lastSession?.sessionId === id) dismissLastSession();
      await refreshSessions();
      messageApi.success(text('会话已删除', 'Session deleted'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('删除失败', 'Delete failed')); }
    finally { setBusy(false); }
  };

  const importFile = async (file: File) => {
    try {
      const content = await file.text();
      const rows = /\.csv$/i.test(file.name) ? rowsFromCsv(content) : rowsFromSamplesJson(content, lang);
      if (rows.length === 0) throw new Error(text('文件中没有样本', 'No samples found in the file'));
      setSamples(rows);
      clearSolveState();
      messageApi.success(text(`已导入 ${rows.length} 对位姿`, `${rows.length} pose pair(s) imported`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('导入失败', 'Import failed')); }
  };

  const exportCsv = () => {
    const header = 'robotX,robotY,robotThetaDeg,visionX,visionY,visionThetaDeg';
    const lines = samples.map((s) => [s.robotX, s.robotY, s.robotThetaDeg, s.visionX, s.visionY, s.visionThetaDeg].join(','));
    download('handeye-samples.csv', [header, ...lines].join('\n'), 'text/csv');
  };

  const saveAsset = async () => {
    if (!result) return messageApi.warning(text('请先完成手眼求解', 'Complete the hand-eye solve first'));
    if (!assetId.trim() || !assetName.trim()) return messageApi.warning(text('请填写资产 ID 和名称', 'Enter an asset ID and name'));
    setBusy(true);
    try {
      const savedSessionId = await saveSession();
      const existing = assets.find((asset) => asset.id === assetId.trim());
      const url = existing ? handEyeCalibrations.versions(existing.id) : handEyeCalibrations.list;
      const body = existing
        ? { sessionId: savedSessionId, note: `Wizard save ${new Date().toISOString()}` }
        : { sessionId: savedSessionId, id: assetId.trim(), name: assetName.trim(), description: 'Planar hand-eye calibration with pose-pair evidence', note: 'Initial hand-eye calibration' };
      const data = await apiJson<Record<string, unknown>>(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), errorLabel: text('保存手眼资产失败', 'Failed to save the hand-eye asset') });
      const version = Number(data.version ?? data.latestVersion ?? 0);
      if (!Number.isInteger(version) || version < 1) throw new Error(text('服务端未返回有效版本号', 'The server did not return a valid version number'));
      setPinnedAssetId(assetId.trim());
      setPinnedVersion(version);
      await refreshAssets();
      messageApi.success(text(`已保存手眼资产 ${assetId.trim()} V${version}，导出时将附带版本锁定`, `Hand-eye asset ${assetId.trim()} V${version} saved; exports are pinned to this version`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('保存失败', 'Save failed')); }
    finally { setBusy(false); }
  };

  const loadAssetVersion = async (id: string, version: number) => {
    setBusy(true);
    try {
      const snapshot = await apiJson<HandEyeCalibrationVersionSnapshot>(handEyeCalibrations.version(id, String(version)), { errorLabel: text('加载手眼版本失败', 'Failed to load the hand-eye version') });
      applyDocument(JSON.parse(snapshot.sourceDocumentJson) as HandEyeWizardSessionDocument);
      setAssetId(id);
      setAssetName(assets.find((asset) => asset.id === id)?.name ?? id);
      setPinnedAssetId(id);
      setPinnedVersion(version);
      setStep(1);
      messageApi.success(text(`已加载手眼资产 ${id} V${version} 的样本与设置，请重新求解验证`, `Hand-eye asset ${id} V${version} samples and settings loaded; solve again to verify`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('加载失败', 'Load failed')); }
    finally { setBusy(false); }
  };

  const publishAssetVersion = async (id: string, version: number, rollback = false) => {
    setBusy(true);
    try {
      const url = rollback ? handEyeCalibrations.rollback(id, String(version)) : handEyeCalibrations.publish(id, String(version));
      await apiJson<unknown>(url, { method: 'POST', errorLabel: text('发布手眼版本失败', 'Failed to publish the hand-eye version') });
      await refreshAssets();
      messageApi.success(text(`${rollback ? '已回滚' : '已发布'}手眼资产 ${id} V${version}`, `Hand-eye asset ${id} V${version} ${rollback ? 'rolled back' : 'published'}`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('发布失败', 'Publish failed')); }
    finally { setBusy(false); }
  };

  const apply = () => {
    onApplyToSelectedNode({
      samplesJson, mode, maxTranslationError, maxAngleErrorDeg,
      sourceFrame, ...(targetFrame ? { targetFrame } : {}),
      unit, sourceUnit, angularWeight, visionScale, robustLoss,
      ...(pinnedAssetId && pinnedVersion > 0 ? { handEyeAssetId: pinnedAssetId, handEyeAssetVersion: pinnedVersion } : {})
    });
    messageApi.success(selectedNodeType === 'calibration.handEye2D'
      ? text('已写入 handEye2D 节点参数', 'Parameters written to the handEye2D node')
      : text('已导出参数（请选中 calibration.handEye2D 节点以精确写入）', 'Parameters exported (select a calibration.handEye2D node for an exact write)'));
    setStep(3);
  };

  return {
    step, setStep, busy, mode, setMode, sourceFrame, setSourceFrame, targetFrame, setTargetFrame,
    unit, setUnit, sourceUnit, setSourceUnit, maxTranslationError, setMaxTranslationError,
    maxAngleErrorDeg, setMaxAngleErrorDeg, angularWeight, setAngularWeight, visionScale, setVisionScale,
    robustLoss, setRobustLoss, samples, draft, setDraft, result, residuals, robustWeights,
    selectedForExclusion, baseline, sessionId, sessionName, setSessionName, sessions, assets,
    assetId, setAssetId, assetName, setAssetName, assetVersions, setAssetVersions,
    pinnedAssetId, pinnedVersion, lastSession, samplesJson, precheck, nearCoincidentPairs,
    effectiveTargetFrame, frameSummary, outlierIndices, heldOutTranslationRms, heldOutAngleRmsDeg,
    closures, addSample, removeSample, removeWorst, solve, toggleExclusion, selectOutlierSamples,
    excludeSelectedAndCompare, restoreBaseline, handleSaveSession, loadSession, resumeLastSession,
    dismissLastSession, deleteSession, importFile, exportCsv, saveAsset, loadAssetVersion,
    publishAssetVersion, apply
  };
}
