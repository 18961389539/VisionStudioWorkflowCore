import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Input, InputNumber, Select, Space, Steps, Table, Tag, Typography, message } from 'antd';
import type { HandEye3DCalibrationAssetDescriptor, HandEye3DCalibrationVersionSnapshot, HandEye3DWizardSessionDocument, HandEye3DWizardSessionSummary } from '../domain/types';
import { apiJson } from '../services/apiClient';
import { calibration, handEye3DCalibrations } from '../services/endpoints';
import { download, splitNumericRows } from './handEyeWizardShared';
import { analyzeHandEye3DMotion } from './handEye3DMotion';
import type { MotionCoverage } from './handEye3DMotion';
import { asCoverage, asHoldOut, asTransform, coverageFromMotion, formatAxis, readRejectedIndices, type PoseCoverage } from './handEye3DResultModel';
import { CrossCheckPanel, HoldOutValidationPanel, MotionCoverageTags, RejectionDiagnosticsPanel, TransformDirectionPanel } from './HandEye3DInsightPanels';
import CalibrationAiDiagnosisCard from './CalibrationAiDiagnosisCard';
import { useI18n } from '../i18n/provider';
import type { Lang } from '../i18n/lang';

const text = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

type Props = {
  canApplyToSelectedNode: boolean;
  selectedNodeType?: string;
  onApplyToSelectedNode: (parameters: Record<string, unknown>) => void;
};

type SampleRow = {
  key: string;
  robotToBase: string;
  targetToCamera: string;
};

type Residual = {
  index: number;
  translationError: number;
  rotationErrorDeg: number;
  rejected?: boolean;
  robotTranslation: { x: number; y: number; z: number };
  targetTranslation: { x: number; y: number; z: number };
};

const emptyMotion = analyzeHandEye3DMotion([]);

const identityText = `[
  [1, 0, 0, 0],
  [0, 1, 0, 0],
  [0, 0, 1, 0],
  [0, 0, 0, 1]
]`;

function parseMatrix(content: string, label: string, lang: Lang): number[] {
  let parsed: unknown;
  try { parsed = JSON.parse(content); }
  catch { throw new Error(text(lang, `${label} 不是有效 JSON 矩阵`, `${label} is not a valid JSON matrix`)); }
  const values = Array.isArray(parsed) && parsed.length === 4 && parsed.every(Array.isArray)
    ? parsed.flat()
    : parsed;
  if (!Array.isArray(values) || values.length !== 16 || values.some((x) => typeof x !== 'number' || !Number.isFinite(x)))
    throw new Error(text(lang, `${label} 必须是 4×4 数值矩阵`, `${label} must be a 4×4 numeric matrix`));
  return values as number[];
}

function matrixError(row: SampleRow, field: 'robotToBase' | 'targetToCamera', label: string, lang: Lang): string | undefined {
  try { parseMatrix(row[field], label, lang); return undefined; }
  catch (error) { return error instanceof Error ? error.message : text(lang, `${label} 无效`, `${label} is invalid`); }
}

const toSamplesJson = (samples: SampleRow[], lang: Lang) => JSON.stringify({
  samples: samples.map((row, index) => ({
    robotToBase: parseMatrix(row.robotToBase, text(lang, `样本 ${index + 1} 机器人位姿`, `Sample ${index + 1} robot pose`), lang),
    targetToCamera: parseMatrix(row.targetToCamera, text(lang, `样本 ${index + 1} 标定板位姿`, `Sample ${index + 1} board pose`), lang)
  }))
}, null, 2);

const rowsFromSamplesJson = (json: string, lang: Lang): SampleRow[] => {
  const parsed = JSON.parse(json) as { samples?: Array<{ robotToBase: unknown; targetToCamera: unknown }> };
  if (!Array.isArray(parsed.samples)) throw new Error(text(lang, 'JSON 需包含 samples 数组', 'JSON must contain a samples array'));
  return parsed.samples.map((s, i) => ({
    key: String(i),
    robotToBase: JSON.stringify(s.robotToBase),
    targetToCamera: JSON.stringify(s.targetToCamera)
  }));
};

const rowsFromCsv = (text: string): SampleRow[] => splitNumericRows(text, 32, /robot0/i, '：robot 16 + target 16')
  .map((values, index) => ({
      key: String(index),
      robotToBase: JSON.stringify(values.slice(0, 16)),
      targetToCamera: JSON.stringify(values.slice(16, 32))
    }));

const methodOptions = (lang: Lang) => [
  { value: 'DANIILIDIS', label: text(lang, 'Daniilidis（双四元数）', 'Daniilidis (dual quaternion)') }, { value: 'TSAI', label: 'Tsai' },
  { value: 'PARK', label: 'Park' }, { value: 'HORAUD', label: 'Horaud' }, { value: 'ANDREFF', label: 'Andreff' }
];

const LAST_SESSION_KEY = 'visionstudio.calibration.handeye3d.last-session';

type LastHandEye3DSession = {
  sessionId: string;
  name: string;
  sampleCount: number;
  solved: boolean;
  updatedAt: string;
};

/** 会话本身已落盘；这里只记住"上次做到哪一步"，下次打开向导可一键续做。 */
function readLastHandEye3DSession(): LastHandEye3DSession | undefined {
  try {
    const raw = window.localStorage.getItem(LAST_SESSION_KEY);
    if (!raw) return undefined;
    const parsed = JSON.parse(raw) as Partial<LastHandEye3DSession>;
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

function writeLastHandEye3DSession(value: LastHandEye3DSession): void {
  try { window.localStorage.setItem(LAST_SESSION_KEY, JSON.stringify(value)); } catch { /* 本地存储不可用不影响标定 */ }
}

function clearLastHandEye3DSession(): void {
  try { window.localStorage.removeItem(LAST_SESSION_KEY); } catch { /* 忽略 */ }
}

export default function CalibrationHandEye3DWizard({ canApplyToSelectedNode, selectedNodeType, onApplyToSelectedNode }: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [messageApi, contextHolder] = message.useMessage();
  const [step, setStep] = useState(0);
  const [busy, setBusy] = useState(false);
  const [mode, setMode] = useState('eyeInHand');
  const [method, setMethod] = useState('DANIILIDIS');
  const [sourceFrame, setSourceFrame] = useState('Camera');
  const [targetFrame, setTargetFrame] = useState('');
  const [unit, setUnit] = useState('mm');
  const [rotationWeight, setRotationWeight] = useState(50);
  const [maxTranslationError, setMaxTranslationError] = useState(0);
  const [maxRotationErrorDeg, setMaxRotationErrorDeg] = useState(0);
  const [outlierRejection, setOutlierRejection] = useState('none');
  const [crossCheckMethod, setCrossCheckMethod] = useState('TSAI');
  const [minTranslationSpan, setMinTranslationSpan] = useState(0);
  const [samples, setSamples] = useState<SampleRow[]>([]);
  const [result, setResult] = useState<Record<string, unknown>>();
  const [residuals, setResiduals] = useState<Residual[]>([]);
  const [sessionId, setSessionId] = useState<string>();
  const [sessionName, setSessionName] = useState('');
  const [sessions, setSessions] = useState<HandEye3DWizardSessionSummary[]>([]);
  const [assets, setAssets] = useState<HandEye3DCalibrationAssetDescriptor[]>([]);
  const [assetId, setAssetId] = useState('');
  const [assetName, setAssetName] = useState('');
  const [assetVersions, setAssetVersions] = useState<Record<string, number>>({});
  const [pinnedAssetId, setPinnedAssetId] = useState<string>();
  const [pinnedVersion, setPinnedVersion] = useState(0);
  const [lastSession, setLastSession] = useState<LastHandEye3DSession | undefined>(() => readLastHandEye3DSession());
  const fileInputRef = useRef<HTMLInputElement>(null);

  const sampleErrors = useMemo(() => samples.map((row, index) => ({
    key: row.key,
    robot: matrixError(row, 'robotToBase', text(`样本 ${index + 1} 机器人位姿`, `Sample ${index + 1} robot pose`), lang),
    target: matrixError(row, 'targetToCamera', text(`样本 ${index + 1} 标定板位姿`, `Sample ${index + 1} board pose`), lang)
  })), [samples, text, lang]);
  const firstError = sampleErrors.flatMap((x) => [x.robot, x.target]).find(Boolean);

  const motion = useMemo<MotionCoverage>(() => {
    if (firstError) return emptyMotion;
    try { return analyzeHandEye3DMotion(samples.map((row) => parseMatrix(row.robotToBase, 'robot', lang))); }
    catch { return emptyMotion; }
  }, [samples, firstError, lang]);

  const canSolve = samples.length >= 6 && !firstError && samples.length <= 1000 && motion.valid;
  const canApply3D = canApplyToSelectedNode && selectedNodeType === 'calibration.handEye3D';
  const previewSourceFrame = sourceFrame.trim() || 'Camera';
  const previewTargetFrame = targetFrame.trim() || (mode === 'eyeInHand' ? 'RobotTool' : 'RobotBase');
  const previewDirection = `${previewSourceFrame} → ${previewTargetFrame}`;

  const resetResult = () => { setResult(undefined); setResiduals([]); };

  const updateSample = (key: string, field: 'robotToBase' | 'targetToCamera', value: string) => {
    setSamples((current) => current.map((row) => row.key === key ? { ...row, [field]: value } : row));
    resetResult();
  };

  const addSample = () => {
    setSamples((current) => [...current, { key: `${Date.now()}-${current.length}`, robotToBase: identityText, targetToCamera: identityText }]);
    resetResult();
  };

  const removeSample = (key: string) => {
    setSamples((current) => current.filter((row) => row.key !== key));
    resetResult();
  };

  const refreshSessions = useCallback(async () => {
    try {
      const data = await apiJson<HandEye3DWizardSessionSummary[]>(calibration.wizardHandEye3DSessions, { errorLabel: text('读取三维手眼会话列表失败', 'Failed to load the 3D hand-eye session list') });
      if (Array.isArray(data)) setSessions(data);
    } catch { /* best-effort */ }
  }, [text]);

  const refreshAssets = useCallback(async () => {
    try {
      const data = await apiJson<HandEye3DCalibrationAssetDescriptor[]>(handEye3DCalibrations.list, { errorLabel: text('读取三维手眼资产列表失败', 'Failed to load the 3D hand-eye asset list') });
      if (Array.isArray(data)) setAssets(data);
    } catch { /* best-effort */ }
  }, [text]);

  useEffect(() => { void refreshSessions(); void refreshAssets(); }, [refreshSessions, refreshAssets]);

  const solve = async () => {
    let samplesJson: string;
    try { samplesJson = toSamplesJson(samples, lang); }
    catch (error) { messageApi.error(error instanceof Error ? error.message : text('矩阵格式无效', 'Invalid matrix format')); return; }
    setBusy(true);
    try {
      const data = await apiJson<Record<string, unknown>>(calibration.wizardHandEye3DSolve, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          samplesJson, mode, method, maxTranslationError, maxRotationErrorDeg, rotationWeight,
          sourceFrame, targetFrame, unit, outlierRejection, crossCheckMethod, minTranslationSpan
        }),
        errorLabel: text('三维手眼求解失败', '3D hand-eye solve failed')
      });
      setResult(data);
      try { setResiduals(JSON.parse(String(data.sampleResidualsJson ?? '[]')) as Residual[]); }
      catch { setResiduals([]); }
      setStep(2);
      messageApi.success(text(`求解完成 · 平移 RMS ${Number(data.translationRms ?? 0).toFixed(4)} ${unit} · 旋转 RMS ${Number(data.rotationRmsDeg ?? 0).toFixed(3)}°`, `Solve complete · translation RMS ${Number(data.translationRms ?? 0).toFixed(4)} ${unit} · rotation RMS ${Number(data.rotationRmsDeg ?? 0).toFixed(3)}°`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('三维手眼求解失败', '3D hand-eye solve failed')); }
    finally { setBusy(false); }
  };

  const removeWorst = () => {
    const worstIndex = Number(result?.worstSampleIndex);
    if (!Number.isInteger(worstIndex) || worstIndex < 0 || worstIndex >= samples.length) return;
    const key = samples[worstIndex]?.key;
    if (!key) return;
    removeSample(key);
    setStep(1);
    messageApi.info(text(`已移除综合残差最大的样本 #${worstIndex}，请重新求解`, `Removed sample #${worstIndex} with the worst overall residual; solve again`));
  };

  const saveSession = async (): Promise<string | undefined> => {
    const name = sessionName.trim() || text(`三维手眼会话 ${new Date().toLocaleString()}`, `3D hand-eye session ${new Date().toLocaleString()}`);
    const data = await apiJson<HandEye3DWizardSessionDocument>(calibration.wizardHandEye3DSessions, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        sessionId, name, samplesJson: toSamplesJson(samples, lang), mode, method, rotationWeight,
        outlierRejection, crossCheckMethod, maxTranslationError, maxRotationErrorDeg, minTranslationSpan,
        sourceFrame, targetFrame, unit,
        lastSolveSummaryJson: result?.summary ? JSON.stringify(result.summary) : null
      }),
      errorLabel: text('保存会话失败', 'Failed to save the session')
    });
    setSessionId(data.sessionId);
    setSessionName(data.name);
    writeLastHandEye3DSession({
      sessionId: data.sessionId,
      name: data.name,
      sampleCount: samples.length,
      solved: Boolean(result),
      updatedAt: new Date().toISOString()
    });
    setLastSession(readLastHandEye3DSession());
    await refreshSessions();
    return data.sessionId;
  };

  const handleSaveSession = async () => {
    setBusy(true);
    try { await saveSession(); messageApi.success(text('会话已保存（刷新后可恢复）', 'Session saved (restorable after refresh)')); }
    catch (error) { messageApi.error(error instanceof Error ? error.message : text('保存失败', 'Save failed')); }
    finally { setBusy(false); }
  };

  const applyDocument = (document: HandEye3DWizardSessionDocument) => {
    setSamples(rowsFromSamplesJson(document.samplesJson, lang));
    setMode(document.mode);
    setMethod(document.method);
    setRotationWeight(document.rotationWeight);
    setOutlierRejection(document.outlierRejection);
    setCrossCheckMethod(document.crossCheckMethod);
    setMaxTranslationError(document.maxTranslationError);
    setMaxRotationErrorDeg(document.maxRotationErrorDeg);
    setMinTranslationSpan(document.minTranslationSpan);
    setSourceFrame(document.sourceFrame);
    setTargetFrame(document.targetFrame);
    setUnit(document.unit);
    setSessionId(document.sessionId);
    setSessionName(document.name);
    resetResult();
  };

  const loadSession = async (id: string) => {
    setBusy(true);
    try {
      const data = await apiJson<HandEye3DWizardSessionDocument>(calibration.wizardHandEye3DSession(id), { errorLabel: text('加载会话失败', 'Failed to load the session') });
      applyDocument(data);
      writeLastHandEye3DSession({
        sessionId: data.sessionId,
        name: data.name,
        sampleCount: rowsFromSamplesJson(data.samplesJson, lang).length,
        solved: Boolean(data.lastSolveSummaryJson),
        updatedAt: new Date().toISOString()
      });
      setLastSession(readLastHandEye3DSession());
      setStep(1);
      messageApi.success(text(`已加载会话「${data.name}」`, `Session "${data.name}" loaded`));
    } catch (error) {
      // 指向的会话已被删除或失效：清掉本地续做指针，避免每次打开都提示一个不存在的会话。
      if (lastSession?.sessionId === id) {
        clearLastHandEye3DSession();
        setLastSession(undefined);
        messageApi.error(error instanceof Error
          ? text(`上次三维手眼会话已失效：${error.message}`, `Previous 3D hand-eye session is no longer available: ${error.message}`)
          : text('上次三维手眼会话已失效，请重新创建', 'Previous 3D hand-eye session is no longer available; create a new one'));
      } else {
        messageApi.error(error instanceof Error ? error.message : text('加载失败', 'Load failed'));
      }
    }
    finally { setBusy(false); }
  };

  const resumeLastSession = async () => {
    if (!lastSession || busy) return;
    await loadSession(lastSession.sessionId);
  };

  const dismissLastSession = () => {
    clearLastHandEye3DSession();
    setLastSession(undefined);
  };

  const deleteSession = async (id: string) => {
    setBusy(true);
    try {
      await apiJson<unknown>(calibration.wizardHandEye3DSession(id), { method: 'DELETE', errorLabel: text('删除会话失败', 'Failed to delete the session') });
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
      resetResult();
      messageApi.success(text(`已导入 ${rows.length} 组位姿对`, `${rows.length} pose pair(s) imported`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('导入失败', 'Import failed')); }
  };

  const exportCsv = () => {
    const header = [...Array.from({ length: 16 }, (_, i) => `robot${i}`), ...Array.from({ length: 16 }, (_, i) => `target${i}`)].join(',');
    const lines = samples.map((row) => [...parseMatrix(row.robotToBase, 'robot', lang), ...parseMatrix(row.targetToCamera, 'target', lang)].join(','));
    download('handeye3d-samples.csv', [header, ...lines].join('\n'), 'text/csv');
  };

  const saveAsset = async () => {
    if (!result) return messageApi.warning(text('请先完成三维手眼求解', 'Complete the 3D hand-eye solve first'));
    if (!assetId.trim() || !assetName.trim()) return messageApi.warning(text('请填写资产 ID 和名称', 'Enter an asset ID and name'));
    setBusy(true);
    try {
      const savedSessionId = await saveSession();
      const existing = assets.find((asset) => asset.id === assetId.trim());
      const url = existing ? handEye3DCalibrations.versions(existing.id) : handEye3DCalibrations.list;
      const body = existing
        ? { sessionId: savedSessionId, note: `Wizard save ${new Date().toISOString()}` }
        : { sessionId: savedSessionId, id: assetId.trim(), name: assetName.trim(), description: 'SE(3) hand-eye calibration with pose-pair evidence', note: 'Initial 3D hand-eye calibration' };
      const data = await apiJson<Record<string, unknown>>(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), errorLabel: text('保存三维手眼资产失败', 'Failed to save the 3D hand-eye asset') });
      const version = Number(data.version ?? data.latestVersion ?? 0);
      if (!Number.isInteger(version) || version < 1) throw new Error(text('服务端未返回有效版本号', 'The server did not return a valid version number'));
      setPinnedAssetId(assetId.trim());
      setPinnedVersion(version);
      await refreshAssets();
      messageApi.success(text(`已保存三维手眼资产 ${assetId.trim()} V${version}，导出时将附带版本锁定`, `3D hand-eye asset ${assetId.trim()} V${version} saved; exports are pinned to this version`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('保存失败', 'Save failed')); }
    finally { setBusy(false); }
  };

  const loadAssetVersion = async (id: string, version: number) => {
    setBusy(true);
    try {
      const snapshot = await apiJson<HandEye3DCalibrationVersionSnapshot>(handEye3DCalibrations.version(id, String(version)), { errorLabel: text('加载三维手眼版本失败', 'Failed to load the 3D hand-eye version') });
      const document = JSON.parse(snapshot.sourceDocumentJson) as HandEye3DWizardSessionDocument;
      applyDocument(document);
      setAssetId(id);
      setAssetName(assets.find((asset) => asset.id === id)?.name ?? id);
      setPinnedAssetId(id);
      setPinnedVersion(version);
      setStep(1);
      messageApi.success(text(`已加载三维手眼资产 ${id} V${version} 的样本与设置，请重新求解验证`, `3D hand-eye asset ${id} V${version} samples and settings loaded; solve again to verify`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('加载失败', 'Load failed')); }
    finally { setBusy(false); }
  };

  const publishAssetVersion = async (id: string, version: number, rollback = false) => {
    setBusy(true);
    try {
      const url = rollback ? handEye3DCalibrations.rollback(id, String(version)) : handEye3DCalibrations.publish(id, String(version));
      await apiJson<unknown>(url, { method: 'POST', errorLabel: text('发布三维手眼版本失败', 'Failed to publish the 3D hand-eye version') });
      await refreshAssets();
      messageApi.success(text(`${rollback ? '已回滚' : '已发布'}三维手眼资产 ${id} V${version}`, `3D hand-eye asset ${id} V${version} ${rollback ? 'rolled back' : 'published'}`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('发布失败', 'Publish failed')); }
    finally { setBusy(false); }
  };

  const apply = () => {
    onApplyToSelectedNode({
      samplesJson: toSamplesJson(samples, lang), mode, method, maxTranslationError, maxRotationErrorDeg, rotationWeight,
      sourceFrame, ...(targetFrame ? { targetFrame } : {}), unit, outlierRejection, crossCheckMethod, minTranslationSpan,
      ...(pinnedAssetId && pinnedVersion > 0 ? { handEye3DAssetId: pinnedAssetId, handEye3DAssetVersion: pinnedVersion } : {})
    });
    messageApi.success(text('三维手眼参数已写入 calibration.handEye3D 节点', '3D hand-eye parameters written to the calibration.handEye3D node'));
    setStep(3);
  };

  const matrixEditor = (field: 'robotToBase' | 'targetToCamera', label: string) => (_: unknown, row: SampleRow, index: number) => {
    const error = matrixError(row, field, text(`样本 ${index + 1} ${label}`, `Sample ${index + 1} ${label}`), lang);
    return <Space orientation="vertical" style={{ width: '100%' }} size={4}>
      <Input.TextArea rows={5} value={row[field]} onChange={(event) => updateSample(row.key, field, event.target.value)} spellCheck={false} />
      {error && <Typography.Text type="danger" style={{ fontSize: 11 }}>{error}</Typography.Text>}
    </Space>;
  };

  const transform = asTransform(result?.transform);
  const transformJson = transform ? JSON.stringify(transform, null, 2) : '';
  const rejectedIndices = useMemo(() => readRejectedIndices(result), [result]);
  const remainingCoverage = useMemo<PoseCoverage | undefined>(() => {
    const fromServer = asCoverage(result?.remainingPoseCoverage);
    if (fromServer) return fromServer;
    if (!result) return undefined;
    const rejected = new Set(rejectedIndices);
    try {
      const kept = samples.map((row, index) => ({ index, matrix: parseMatrix(row.robotToBase, 'robot', lang) }))
        .filter((item) => !rejected.has(item.index)).map((item) => item.matrix);
      return coverageFromMotion(analyzeHandEye3DMotion(kept));
    } catch { return undefined; }
  }, [result, rejectedIndices, samples, lang]);
  const resultMode = typeof result?.mode === 'string' ? result.mode : mode;
  const holdOutByIndex = useMemo(() => new Map((asHoldOut(result?.holdOutValidation)?.samples ?? []).map((sample) => [sample.index, sample])), [result]);
  const primaryMethodLabel = String(result?.method ?? method);

  return (
    <div>
      {contextHolder}
      {!sessionId && lastSession && (
        <Alert type="info" showIcon style={{ marginBottom: 12 }}
          title={text(`发现上次未结束的三维手眼标定：${lastSession.sampleCount} 组位姿对${lastSession.solved ? ' · 已求解' : ''}`,
            `Previous 3D hand-eye session found: ${lastSession.sampleCount} pose pair(s)${lastSession.solved ? ' · solved' : ''}`)}
          description={text(`「${lastSession.name}」最后活动 ${new Date(lastSession.updatedAt).toLocaleString()}。会话保存在服务器，可继续录入、求解或应用。`,
            `"${lastSession.name}" last active ${new Date(lastSession.updatedAt).toLocaleString()}. The session is stored on the server; continue editing, solving or applying.`)}
          action={<Space orientation="vertical" size={4}>
            <Button type="primary" size="small" loading={busy} onClick={() => void resumeLastSession()}>{text('继续上次', 'Resume')}</Button>
            <Button size="small" onClick={dismissLastSession}>{text('忽略', 'Dismiss')}</Button>
          </Space>} />
      )}
      <Steps size="small" current={step} items={[text('配置', 'Setup'), text('录入矩阵对', 'Enter matrix pairs'), text('求解与残差', 'Solve & residuals'), text('应用', 'Apply')].map((title) => ({ title }))} style={{ marginBottom: 16 }}
        onChange={setStep} />
      <Alert type="info" showIcon style={{ marginBottom: 12 }} title={text('三维手眼向导（SE(3)）', '3D hand-eye wizard (SE(3))')}
        description={text('逐样本录入机器人基座到工具、标定板到相机的刚性 4×4 变换，或从 JSON/CSV 批量导入。至少六组样本并覆盖两个非平行旋转轴；支持鲁棒剔除、多方法交叉验证、会话持久化与版本化资产，求解后回写 handEye3D 节点。',
          'Enter rigid 4×4 transforms from robot base to tool and from board to camera per sample, or batch-import from JSON/CSV. At least six samples covering two non-parallel rotation axes; robust outlier rejection, multi-method cross-validation, session persistence and versioned assets; results are written back to the handEye3D node after solving.')} />
      <CalibrationAiDiagnosisCard sessionId={sessionId} kind="HandEye3D" />

      {step === 0 && <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
        <Space wrap>
          <Select style={{ width: 210 }} value={mode} onChange={(value) => { setMode(value); resetResult(); }} options={[
            { value: 'eyeInHand', label: text('眼在手上：相机安装于工具', 'Eye-in-hand: camera mounted on the tool') },
            { value: 'eyeToHand', label: text('眼在手外：相机固定、标定板随工具', 'Eye-to-hand: camera fixed, board mounted on the tool') }
          ]} />
          <Select style={{ width: 210 }} value={method} onChange={(value) => { setMethod(value); resetResult(); }} options={methodOptions(lang)} />
          <Space.Compact style={{ width: 220 }}><Space.Addon>sourceFrame</Space.Addon><Input value={sourceFrame} onChange={(event) => { setSourceFrame(event.target.value); resetResult(); }} /></Space.Compact>
          <Space.Compact style={{ width: 250 }}><Space.Addon>targetFrame</Space.Addon><Input placeholder={text('默认 RobotTool/Base', 'Defaults to RobotTool/Base')} value={targetFrame} onChange={(event) => { setTargetFrame(event.target.value); resetResult(); }} /></Space.Compact>
          <Select style={{ width: 130 }} value={unit} onChange={(value) => { setUnit(value); resetResult(); }} options={[
            { value: 'mm', label: text('毫米 mm', 'Millimeter mm') }, { value: 'cm', label: text('厘米 cm', 'Centimeter cm') }, { value: 'm', label: text('米 m', 'Meter m') }
          ]} />
        </Space>
        <Typography.Text type="secondary">{text(`求解输出变换方向：${previewDirection}（${mode === 'eyeInHand' ? '眼在手上：相机 → 工具' : '眼在手外：相机 → 基座'}）。矩阵把点坐标从 ${previewSourceFrame} 变换到 ${previewTargetFrame}。`,
          `Transform direction of the solved matrix: ${previewDirection} (${mode === 'eyeInHand' ? 'eye-in-hand: camera → tool' : 'eye-to-hand: camera → base'}). It maps points from ${previewSourceFrame} to ${previewTargetFrame}.`)}</Typography.Text>
        <Space wrap>
          <Select style={{ width: 240 }} value={outlierRejection} onChange={(value) => { setOutlierRejection(value); resetResult(); }} options={[
            { value: 'none', label: text('鲁棒剔除：无（用全部样本）', 'Robust rejection: none (use all samples)') },
            { value: 'iterative', label: text('鲁棒剔除：迭代剔除坏样本', 'Robust rejection: iteratively drop bad samples') }
          ]} />
          <Select style={{ width: 220 }} value={crossCheckMethod} onChange={(value) => { setCrossCheckMethod(value); resetResult(); }} options={[
            { value: 'NONE', label: text('交叉验证：无', 'Cross-check: none') }, ...methodOptions(lang).map((o) => ({ value: o.value, label: text(`交叉验证：${o.label}`, `Cross-check: ${o.label}`) }))
          ]} />
          <Space.Compact><Space.Addon>{text('旋转权重', 'Rotation weight')}</Space.Addon><InputNumber min={0.001} max={1000000} value={rotationWeight} onChange={(value) => { setRotationWeight(Number(value ?? 50)); resetResult(); }} /></Space.Compact>
        </Space>
        <Space wrap>
          <Space.Compact><Space.Addon>{text(`平移门限 ${unit}`, `Translation threshold ${unit}`)}</Space.Addon><InputNumber min={0} value={maxTranslationError} onChange={(value) => { setMaxTranslationError(Number(value ?? 0)); resetResult(); }} /></Space.Compact>
          <Space.Compact><Space.Addon>{text('旋转门限°', 'Rotation threshold (°)')}</Space.Addon><InputNumber min={0} max={180} value={maxRotationErrorDeg} onChange={(value) => { setMaxRotationErrorDeg(Number(value ?? 0)); resetResult(); }} /></Space.Compact>
          <Space.Compact><Space.Addon>{text(`最小跨度 ${unit}`, `Min span ${unit}`)}</Space.Addon><InputNumber min={0} value={minTranslationSpan} onChange={(value) => { setMinTranslationSpan(Number(value ?? 0)); resetResult(); }} /></Space.Compact>
          <Typography.Text type="secondary">{text('门限填 0 表示关闭。输入矩阵的平移量和所选单位必须一致。', 'A threshold of 0 disables it. The translation in the input matrices must match the selected unit.')}</Typography.Text>
        </Space>
        <Button type="primary" onClick={() => setStep(1)}>{text('下一步：录入样本', 'Next: enter samples')}</Button>
      </Space>}

      {step === 1 && <Space orientation="vertical" style={{ width: '100%' }} size="middle">
        <Alert type={canSolve ? 'success' : 'warning'} showIcon
          title={samples.length < 6 ? text(`当前 ${samples.length} 组，至少需要 6 组`, `${samples.length} pair(s) currently; at least 6 required`)
            : firstError ? firstError
            : motion.motionCount === 0 ? text('旋转轴覆盖不足：未检测到 ≥3° 的相对转动，需至少两个非平行旋转轴', 'Insufficient rotation-axis coverage: no relative rotation ≥3° detected; at least two non-parallel axes required')
            : motion.singleAxis ? (motion.motionCount === 1
              ? text(`旋转轴覆盖不足：仅检测到 1 组 ≥3° 的相对转动（轴 [${formatAxis(motion.axes[0].axis)}]），需要至少两个非平行轴`, `Insufficient rotation-axis coverage: only one relative rotation ≥3° (axis [${formatAxis(motion.axes[0].axis)}]); at least two non-parallel axes required`)
              : text(`多组样本只绕同一轴转动：${motion.motionCount} 组转动都集中在轴 [${formatAxis(motion.axes[0].axis)}]（最大 ${motion.axes[0].maxAngleDeg.toFixed(1)}°），无法唯一确定三维手眼变换；请增加绕非平行轴（如 X 轴或 Y 轴）的转动`, `Samples only rotate about one axis: ${motion.motionCount} rotations concentrate on axis [${formatAxis(motion.axes[0].axis)}] (max ${motion.axes[0].maxAngleDeg.toFixed(1)}°); a 3D hand-eye transform is not unique. Add rotations about non-parallel axes (e.g. X or Y)`))
            : !motion.valid ? text(`旋转轴覆盖不足：检测到 ${motion.axisCount} 个轴方向，但最大轴间夹角仅 ${motion.maxSeparationDeg.toFixed(1)}°（需大于 18.2°）`, `Insufficient rotation-axis coverage: ${motion.axisCount} axis direction(s) but max separation is only ${motion.maxSeparationDeg.toFixed(1)}° (must exceed 18.2°)`)
            : text(`样本数 ${samples.length}，矩阵格式有效，旋转轴覆盖 ${motion.axisCount} 个方向（最大轴间夹角 ${motion.maxSeparationDeg.toFixed(1)}°）`, `${samples.length} samples, valid matrix format, rotation-axis coverage ${motion.axisCount} direction(s) (max separation ${motion.maxSeparationDeg.toFixed(1)}°)`)}
          description={<Space orientation="vertical" size={2}>
            <span>{text('每个矩阵表示坐标从源框架映射到目标框架。可粘贴 4×4 嵌套数组或 16 个行优先数值；机器人矩阵方向为 RobotTool→RobotBase，视觉矩阵方向为 Target→Camera。',
              'Each matrix maps coordinates from the source frame to the target frame. Paste a 4×4 nested array or 16 row-major values; the robot matrix direction is RobotTool→RobotBase and the vision matrix direction is Target→Camera.')}</span>
            <span>{text(`本次求解的机器人与相机变换方向：${previewDirection}（${mode === 'eyeInHand' ? '眼在手上：相机 → 机器人工具' : '眼在手外：相机 → 机器人基座'}）`,
              `Robot–camera transform direction for this solve: ${previewDirection} (${mode === 'eyeInHand' ? 'eye-in-hand: camera → robot tool' : 'eye-to-hand: camera → robot base'})`)}</span>
          </Space>} />
        {samples.length > 0 && !firstError && <MotionCoverageTags motion={motion} />}
        <Space wrap>
          <Button onClick={addSample} disabled={samples.length >= 1000}>{text('添加位姿对', 'Add pose pair')}</Button>
          <Button onClick={() => fileInputRef.current?.click()}>{text('导入 CSV/JSON', 'Import CSV/JSON')}</Button>
          <input ref={fileInputRef} type="file" accept=".json,.csv" style={{ display: 'none' }}
            onChange={(e) => { const file = e.target.files?.[0]; if (file) void importFile(file); e.target.value = ''; }} />
          <Button disabled={!samples.length} onClick={() => download('handeye3d-samples.json', toSamplesJson(samples, lang), 'application/json')}>{text('导出 JSON', 'Export JSON')}</Button>
          <Button disabled={!samples.length} onClick={exportCsv}>{text('导出 CSV', 'Export CSV')}</Button>
        </Space>
        <Table size="small" pagination={false} rowKey="key" dataSource={samples} scroll={{ x: 1250 }}
          columns={[
            { title: '#', width: 48, render: (_: unknown, __: SampleRow, index: number) => index },
            {
              title: text('相对 #0 转动', 'Rotation vs #0'), width: 185, render: (_: unknown, __: SampleRow, index: number) => {
                if (index === 0) return <Tag>{text('参考样本', 'Reference')}</Tag>;
                const reading = motion.readings[index];
                if (!reading || reading.angleDeg < 3 || !reading.axis) return <Typography.Text type="secondary">{text('—（<3°）', '— (<3°)')}</Typography.Text>;
                return `${reading.angleDeg.toFixed(1)}° · [${formatAxis(reading.axis)}]`;
              }
            },
            { title: text('robotToBase · 工具→基座', 'robotToBase · tool→base'), width: 450, render: matrixEditor('robotToBase', text('机器人矩阵', 'Robot matrix')) },
            { title: text('targetToCamera · 标定板→相机', 'targetToCamera · board→camera'), width: 450, render: matrixEditor('targetToCamera', text('视觉矩阵', 'Vision matrix')) },
            { title: '', width: 72, fixed: 'right', render: (_: unknown, row: SampleRow) => <Button size="small" danger onClick={() => removeSample(row.key)}>{text('删除', 'Delete')}</Button> }
          ]} />
        <Space wrap>
          <Space.Compact style={{ width: 260 }}><Space.Addon>{text('会话名', 'Session name')}</Space.Addon><Input placeholder={text('保存会话用', 'Used when saving the session')} value={sessionName} onChange={(e) => setSessionName(e.target.value)} /></Space.Compact>
          <Button loading={busy} disabled={!samples.length} onClick={() => void handleSaveSession()}>{text('保存会话', 'Save session')}</Button>
        </Space>
        {sessions.length > 0 && (
          <Table size="small" pagination={false} rowKey="sessionId" dataSource={sessions}
            columns={[
              { title: text('已保存会话', 'Saved sessions'), dataIndex: 'name' },
              { title: text('样本数', 'Samples'), dataIndex: 'sampleCount', width: 80 },
              { title: text('更新时间', 'Updated at'), dataIndex: 'updatedAt', width: 200, render: (v: string) => v?.replace('T', ' ').slice(0, 19) },
              {
                title: '', width: 150, render: (_: unknown, r: HandEye3DWizardSessionSummary) => (
                  <Space>
                    <Button size="small" onClick={() => void loadSession(r.sessionId)}>{text('加载', 'Load')}</Button>
                    <Button size="small" danger onClick={() => void deleteSession(r.sessionId)}>{text('删除', 'Delete')}</Button>
                  </Space>
                )
              }
            ]} />
        )}
        <Space>
          <Button onClick={() => setStep(0)}>{text('上一步', 'Back')}</Button>
          <Button type="primary" loading={busy} disabled={!canSolve} onClick={() => void solve()}>{text(`求解三维手眼（${samples.length} 组）`, `Solve 3D hand-eye (${samples.length} pairs)`)}</Button>
        </Space>
      </Space>}

      {step === 2 && <Space orientation="vertical" style={{ width: '100%' }} size="middle">
        {result && <Alert type="success" showIcon
          title={text(`平移 RMS ${Number(result.translationRms ?? 0).toFixed(4)} ${unit} · 旋转 RMS ${Number(result.rotationRmsDeg ?? 0).toFixed(3)}° · 使用 ${String(result.usedSampleCount ?? samples.length)}/${samples.length} 组`,
            `Translation RMS ${Number(result.translationRms ?? 0).toFixed(4)} ${unit} · rotation RMS ${Number(result.rotationRmsDeg ?? 0).toFixed(3)}° · using ${String(result.usedSampleCount ?? samples.length)}/${samples.length} pairs`)}
          description={text(`最差样本 #${String(result.worstSampleIndex ?? '-')} · 最大平移 ${Number(result.maxTranslationError ?? 0).toFixed(4)} ${unit} · 最大旋转 ${Number(result.maxRotationErrorDeg ?? 0).toFixed(3)}° · 机器人位移跨度 ${Number(result.robotTranslationSpan ?? 0).toFixed(3)} ${unit}`,
            `Worst sample #${String(result.worstSampleIndex ?? '-')} · max translation ${Number(result.maxTranslationError ?? 0).toFixed(4)} ${unit} · max rotation ${Number(result.maxRotationErrorDeg ?? 0).toFixed(3)}° · robot translation span ${Number(result.robotTranslationSpan ?? 0).toFixed(3)} ${unit}`) +
            (result.outlierSampleIndex != null ? text(` · 疑似坏样本 #${String(result.outlierSampleIndex)}（残差 > 3×中位数）`, ` · Suspected bad sample #${String(result.outlierSampleIndex)} (residual > 3× median)`) : '') +
            (rejectedIndices.length ? text(` · 已剔除 [${rejectedIndices.join(', ')}]`, ` · Rejected [${rejectedIndices.join(', ')}]`) : '')} />}
        <RejectionDiagnosticsPanel result={result} unit={unit} rejectedIndices={rejectedIndices} coverage={remainingCoverage} />
        <CrossCheckPanel result={result} unit={unit} primaryMethod={primaryMethodLabel} fallbackCrossCheckMethod={crossCheckMethod} />
        <HoldOutValidationPanel result={result} unit={unit} />
        {transformJson && <>
          <TransformDirectionPanel transform={transform} resultMode={resultMode} fallbackSourceFrame={previewSourceFrame} fallbackTargetFrame={previewTargetFrame} />
          <Input.TextArea rows={6} value={transformJson} readOnly spellCheck={false} />
        </>}
        <Table size="small" pagination={false} rowKey="index" dataSource={residuals} scroll={{ x: 1100 }}
          rowClassName={(row) => Number(result?.worstSampleIndex) === row.index ? 'calibration-selected-row' : ''}
          columns={[
            { title: '#', dataIndex: 'index', width: 48 },
            { title: text(`平移残差 ${unit}`, `Translation residual ${unit}`), render: (_: unknown, row: Residual) => row.translationError.toFixed(4) },
            { title: text('旋转残差°', 'Rotation residual (°)'), render: (_: unknown, row: Residual) => row.rotationErrorDeg.toFixed(3) },
            {
              title: text(`留出闭环平移 ${unit}`, `Held-out translation ${unit}`), width: 130,
              render: (_: unknown, row: Residual) => { const held = holdOutByIndex.get(row.index); return held ? held.translationError.toFixed(4) : '—'; }
            },
            {
              title: text('留出闭环旋转°', 'Held-out rotation (°)'), width: 120,
              render: (_: unknown, row: Residual) => { const held = holdOutByIndex.get(row.index); return held ? held.rotationErrorDeg.toFixed(3) : '—'; }
            },
            { title: text('Robot 平移', 'Robot translation'), render: (_: unknown, row: Residual) => `${row.robotTranslation.x}, ${row.robotTranslation.y}, ${row.robotTranslation.z}` },
            { title: text('Target 平移', 'Target translation'), render: (_: unknown, row: Residual) => `${row.targetTranslation.x}, ${row.targetTranslation.y}, ${row.targetTranslation.z}` },
            {
              title: '', width: 130, render: (_: unknown, row: Residual) => (
                <Space size={4}>
                  {Number(result?.worstSampleIndex) === row.index && <Tag color="red">{text('最差', 'Worst')}</Tag>}
                  {result?.outlierSampleIndex != null && Number(result.outlierSampleIndex) === row.index && <Tag color="orange">{text('离群', 'Outlier')}</Tag>}
                  {row.rejected && <Tag>{text('已剔除', 'Rejected')}</Tag>}
                </Space>
              )
            }
          ]} />
        <Space wrap>
          <Button danger onClick={removeWorst} disabled={!residuals.length || samples.length <= 6}>{text('剔除综合残差最大样本', 'Remove sample with worst overall residual')}</Button>
          <Button loading={busy} onClick={() => void solve()}>{text('重新求解', 'Re-solve')}</Button>
          <Button type="primary" disabled={!canApply3D || !result} onClick={apply}>{text('应用到 calibration.handEye3D 节点', 'Apply to the calibration.handEye3D node')}</Button>
          <Button onClick={() => setStep(1)}>{text('返回录入', 'Back to entry')}</Button>
        </Space>
        {!canApply3D && <Typography.Text type="secondary">{text('选择一个 calibration.handEye3D 节点后即可回写参数。', 'Select a calibration.handEye3D node to write the parameters back.')}</Typography.Text>}
        <Space wrap>
          <Space.Compact style={{ width: 260 }}><Space.Addon>{text('资产ID', 'Asset ID')}</Space.Addon><Input placeholder={text('如 handeye3d-cell1', 'e.g. handeye3d-cell1')} value={assetId} onChange={(e) => setAssetId(e.target.value)} /></Space.Compact>
          <Space.Compact style={{ width: 240 }}><Space.Addon>{text('资产名', 'Asset name')}</Space.Addon><Input placeholder={text('资产名称', 'Asset name')} value={assetName} onChange={(e) => setAssetName(e.target.value)} /></Space.Compact>
          <Button loading={busy} onClick={() => void saveAsset()}>{text('保存为版本化资产', 'Save as versioned asset')}</Button>
          {pinnedAssetId && <Tag color="blue">{text(`已锁定 ${pinnedAssetId} V${pinnedVersion}`, `Pinned ${pinnedAssetId} V${pinnedVersion}`)}</Tag>}
        </Space>
        {assets.length > 0 && (
          <Table size="small" pagination={false} rowKey="id" dataSource={assets}
            columns={[
              { title: text('资产', 'Asset'), dataIndex: 'id' },
              { title: text('名称', 'Name'), dataIndex: 'name' },
              {
                title: text('版本', 'Version'), width: 110, render: (_: unknown, r: HandEye3DCalibrationAssetDescriptor) => (
                  <Select size="small" style={{ width: 90 }} value={assetVersions[r.id] ?? r.latestVersion}
                    onChange={(v) => setAssetVersions((prev) => ({ ...prev, [r.id]: v }))}
                    options={r.versions.map((v) => ({ value: v.version, label: `V${v.version}${v.published ? text('（已发布）', ' (published)') : ''}` }))} />
                  )
              },
              { title: text('已发布', 'Published'), width: 80, render: (_: unknown, r: HandEye3DCalibrationAssetDescriptor) => r.publishedVersion != null ? `V${r.publishedVersion}` : '-' },
              {
                title: '', width: 220, render: (_: unknown, r: HandEye3DCalibrationAssetDescriptor) => {
                  const version = assetVersions[r.id] ?? r.latestVersion;
                  return (
                    <Space size={4}>
                      <Button size="small" onClick={() => void loadAssetVersion(r.id, version)}>{text('加载', 'Load')}</Button>
                      <Button size="small" onClick={() => void publishAssetVersion(r.id, version)}>{text('发布', 'Publish')}</Button>
                      <Button size="small" danger onClick={() => void publishAssetVersion(r.id, version, true)}>{text('回滚', 'Rollback')}</Button>
                    </Space>
                  );
                }
              }
            ]} />
        )}
      </Space>}

      {step === 3 && <Space orientation="vertical" style={{ width: '100%' }}>
        <Alert type="success" showIcon title={text('三维手眼参数已写入节点', '3D hand-eye parameters written to the node')}
          description={pinnedAssetId
            ? text(`附带资产锁定 ${pinnedAssetId} V${pinnedVersion}：发布/产线校验会复核求解结果与该版本一致。`, `Asset pin ${pinnedAssetId} V${pinnedVersion} attached: release/line checks re-verify that the solve matches that version.`)
            : text('节点保存了本次样本和质量门限，可在工作流运行时重新计算并校验。', 'The node stores these samples and quality thresholds; they can be recomputed and verified when the workflow runs.')} />
        <Input.TextArea rows={12} value={toSamplesJson(samples, lang)} readOnly spellCheck={false} />
        <Button onClick={() => setStep(1)}>{text('继续编辑样本', 'Continue editing samples')}</Button>
      </Space>}
    </div>
  );
}