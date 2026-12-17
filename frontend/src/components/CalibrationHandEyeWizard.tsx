import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Input, InputNumber, Select, Space, Steps, Table, Tag, Typography, message } from 'antd';
import type { HandEyeCalibrationAssetDescriptor, HandEyeCalibrationVersionSnapshot, HandEyeWizardSessionDocument, HandEyeWizardSessionSummary } from '../domain/types';
import { apiJson } from '../services/apiClient';
import { calibration, handEyeCalibrations } from '../services/endpoints';
import { angularCoverage, download, findNearCoincidentPairs, splitNumericRows, translationSpan, type HandEyeResidualRow } from './handEyeWizardShared';
import { HandEyeCoordinateFramesPanel, HandEyeNearCoincidentAlert, HandEyeResidualTable, HandEyeSamplePreview, HandEyeSolveMetrics, HandEyeSolutionComparison } from './CalibrationHandEyePanels';
import { useI18n } from '../i18n/provider';
import type { Lang } from '../i18n/lang';

type Props = {
  canApplyToSelectedNode: boolean;
  selectedNodeType?: string;
  onApplyToSelectedNode: (parameters: Record<string, unknown>) => void;
};

type SampleRow = {
  key: string;
  robotX: number;
  robotY: number;
  robotThetaDeg: number;
  visionX: number;
  visionY: number;
  visionThetaDeg: number;
};

type Pose = { x: number; y: number; thetaDeg: number };

type SolvePayload = { data: Record<string, unknown>; rows: HandEyeResidualRow[]; weights: number[] };

type SolveSnapshot = {
  result: Record<string, unknown>;
  residuals: HandEyeResidualRow[];
  weights: number[];
  samples: SampleRow[];
  excludedIndices: number[];
};

const formatRange = (values: number[]) => values.length === 0
  ? '-'
  : `${Math.min(...values).toFixed(3)} ~ ${Math.max(...values).toFixed(3)}`;

const text = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

const steps = (lang: Lang) => [
  text(lang, '配置', 'Setup'),
  text(lang, '录入位姿对', 'Enter pose pairs'),
  text(lang, '求解与残差', 'Solve & residuals'),
  text(lang, '导出', 'Export')
];

const toSamplesJson = (samples: SampleRow[]) => JSON.stringify({
  samples: samples.map((s) => ({
    robot: { x: s.robotX, y: s.robotY, thetaDeg: s.robotThetaDeg },
    vision: { x: s.visionX, y: s.visionY, thetaDeg: s.visionThetaDeg }
  }))
}, null, 2);

const rowsFromSamplesJson = (json: string, lang: Lang): SampleRow[] => {
  const parsed = JSON.parse(json) as { samples?: Array<{ robot: Pose; vision: Pose }> };
  if (!Array.isArray(parsed.samples)) throw new Error(text(lang, 'JSON 需包含 samples 数组', 'JSON must contain a samples array'));
  return parsed.samples.map((s, i) => {
    const values = [s.robot?.x, s.robot?.y, s.robot?.thetaDeg, s.vision?.x, s.vision?.y, s.vision?.thetaDeg];
    if (values.some((v) => typeof v !== 'number' || !Number.isFinite(v))) throw new Error(text(lang, `样本 ${i} 含非有限数值`, `Sample ${i} contains a non-finite value`));
    return { key: String(i), robotX: s.robot.x, robotY: s.robot.y, robotThetaDeg: s.robot.thetaDeg, visionX: s.vision.x, visionY: s.vision.y, visionThetaDeg: s.vision.thetaDeg };
  });
};

const rowsFromCsv = (text: string): SampleRow[] => splitNumericRows(text, 6, /robotx/i)
  .map(([robotX, robotY, robotThetaDeg, visionX, visionY, visionThetaDeg], index) => ({
      key: String(index), robotX, robotY, robotThetaDeg, visionX, visionY, visionThetaDeg
    }));

const LAST_SESSION_KEY = 'visionstudio.calibration.handeye.last-session';

type LastHandEyeSession = {
  sessionId: string;
  name: string;
  sampleCount: number;
  solved: boolean;
  updatedAt: string;
};

/** 会话本身已落盘；这里只记住"上次做到哪一步"，下次打开向导可一键续做。 */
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

export default function CalibrationHandEyeWizard({ canApplyToSelectedNode, selectedNodeType, onApplyToSelectedNode }: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [messageApi, contextHolder] = message.useMessage();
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
  const [samples, setSamples] = useState<SampleRow[]>([
    { key: '0', robotX: 0, robotY: 0, robotThetaDeg: -20, visionX: 0, visionY: 0, visionThetaDeg: 10 },
    { key: '1', robotX: 40, robotY: 10, robotThetaDeg: -5, visionX: 12, visionY: -3, visionThetaDeg: 25 },
    { key: '2', robotX: 80, robotY: -20, robotThetaDeg: 15, visionX: 28, visionY: 8, visionThetaDeg: 45 },
    { key: '3', robotX: -10, robotY: 50, robotThetaDeg: 30, visionX: -5, visionY: 20, visionThetaDeg: 60 }
  ]);
  const [draft, setDraft] = useState({ robotX: 0, robotY: 0, robotThetaDeg: 0, visionX: 0, visionY: 0, visionThetaDeg: 0 });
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
  const fileInputRef = useRef<HTMLInputElement>(null);

  const samplesJson = useMemo(() => toSamplesJson(samples), [samples]);

  const precheck = useMemo(() => {
    const robotCoverage = angularCoverage(samples.map((s) => s.robotThetaDeg));
    const visionCoverage = angularCoverage(samples.map((s) => s.visionThetaDeg));
    const robotSpan = translationSpan(samples.map((s) => ({ x: s.robotX, y: s.robotY })));
    const visionSpan = translationSpan(samples.map((s) => ({ x: s.visionX * visionScale, y: s.visionY * visionScale })));
    let duplicate: [number, number] | null = null;
    for (let i = 0; i < samples.length && !duplicate; i += 1) {
      for (let j = i + 1; j < samples.length; j += 1) {
        const a = samples[i];
        const b = samples[j];
        const sameTheta = Math.abs((((a.robotThetaDeg - b.robotThetaDeg) % 360) + 540) % 360 - 180) < 1e-6;
        if (Math.abs(a.robotX - b.robotX) < 1e-9 && Math.abs(a.robotY - b.robotY) < 1e-9 && sameTheta) { duplicate = [i, j]; break; }
      }
    }
    const issues: string[] = [];
    if (samples.length < 4) issues.push(text(`至少 4 对位姿（当前 ${samples.length}）`, `At least 4 pose pairs required (currently ${samples.length})`));
    if (robotCoverage < 8) issues.push(text(`机器人角度覆盖 ${robotCoverage.toFixed(1)}° < 8°`, `Robot angular coverage ${robotCoverage.toFixed(1)}° < 8°`));
    if (visionCoverage < 8) issues.push(text(`视觉角度覆盖 ${visionCoverage.toFixed(1)}° < 8°`, `Vision angular coverage ${visionCoverage.toFixed(1)}° < 8°`));
    if (robotSpan < 1e-3) issues.push(text('机器人平移跨度不足 0.001', 'Robot translation span below 0.001'));
    if (visionSpan < 1e-3) issues.push(text('视觉平移跨度不足 0.001（检查 visionScale）', 'Vision translation span below 0.001 (check visionScale)'));
    if (duplicate) issues.push(text(`样本 #${duplicate[0]} 与 #${duplicate[1]} 机器人位姿重复`, `Samples #${duplicate[0]} and #${duplicate[1]} have duplicate robot poses`));
    return { robotCoverage, visionCoverage, robotSpan, visionSpan, issues, ok: issues.length === 0, duplicate };
  }, [samples, visionScale, text]);

  const nearCoincidentPairs = useMemo(() => findNearCoincidentPairs(samples, visionScale), [samples, visionScale]);
  const effectiveTargetFrame = targetFrame.trim() || (mode === 'eyeInHand' ? 'RobotTool' : 'RobotBase');
  const frameSummary = useMemo(() => {
    const robotXs = samples.map((s) => s.robotX);
    const robotYs = samples.map((s) => s.robotY);
    const visionRawXs = samples.map((s) => s.visionX);
    const visionRawYs = samples.map((s) => s.visionY);
    const visionScaledXs = visionRawXs.map((value) => value * visionScale);
    const visionScaledYs = visionRawYs.map((value) => value * visionScale);
    const sameUnit = sourceUnit.trim().toLowerCase() === unit.trim().toLowerCase();
    return {
      robotRangeX: formatRange(robotXs),
      robotRangeY: formatRange(robotYs),
      visionRawRangeX: formatRange(visionRawXs),
      visionRawRangeY: formatRange(visionRawYs),
      visionScaledRangeX: formatRange(visionScaledXs),
      visionScaledRangeY: formatRange(visionScaledYs),
      scaleLabel: sameUnit && visionScale === 1
        ? text('1:1（同单位，无需换算）', '1:1 (same unit, no conversion)')
        : `1 ${sourceUnit} → ${visionScale} ${unit}`,
      unitMismatchUnscaled: !sameUnit && visionScale === 1
    };
  }, [samples, visionScale, sourceUnit, unit, text]);

  const outlierIndices = useMemo(() => {
    const indices = new Set<number>();
    if (result) {
      if (result.outlierSampleIndex != null) {
        const value = Number(result.outlierSampleIndex);
        if (Number.isInteger(value)) indices.add(value);
      }
      try {
        const parsed = JSON.parse(String(result.outlierSampleIndicesJson ?? '[]')) as unknown[];
        if (Array.isArray(parsed)) parsed.forEach((value) => {
          const index = Number(value);
          if (Number.isInteger(index)) indices.add(index);
        });
      } catch { /* fall back to outlierSampleIndex */ }
      residuals.forEach((row) => {
        if ((typeof row.robustWeight === 'number' && row.robustWeight <= 1e-12) || row.excluded) indices.add(row.index);
      });
    }
    return [...indices].sort((a, b) => a - b);
  }, [result, residuals]);

  const heldOutTranslationValue = result?.heldOutTranslationRms;
  const heldOutTranslationRms = typeof heldOutTranslationValue === 'number' && Number.isFinite(heldOutTranslationValue)
    ? heldOutTranslationValue : undefined;
  const heldOutAngleValue = result?.heldOutAngleRmsDeg;
  const heldOutAngleRmsDeg = typeof heldOutAngleValue === 'number' && Number.isFinite(heldOutAngleValue)
    ? heldOutAngleValue : undefined;

  const closures = useMemo(() => {
    const pose = result?.pose as Pose | undefined;
    if (!pose || typeof pose.x !== 'number') return [];
    const rad = (deg: number) => deg * Math.PI / 180;
    const mul = (a: { x: number; y: number; theta: number }, b: { x: number; y: number; theta: number }) => ({
      x: a.x + Math.cos(a.theta) * b.x - Math.sin(a.theta) * b.y,
      y: a.y + Math.sin(a.theta) * b.x + Math.cos(a.theta) * b.y,
      theta: a.theta + b.theta
    });
    const inv = (p: { x: number; y: number; theta: number }) => ({
      x: -Math.cos(p.theta) * p.x - Math.sin(p.theta) * p.y,
      y: Math.sin(p.theta) * p.x - Math.cos(p.theta) * p.y,
      theta: -p.theta
    });
    const handEye = { x: pose.x, y: pose.y, theta: rad(pose.thetaDeg) };
    return samples.map((s) => {
      const robot = { x: s.robotX, y: s.robotY, theta: rad(s.robotThetaDeg) };
      const vision = { x: s.visionX * visionScale, y: s.visionY * visionScale, theta: rad(s.visionThetaDeg) };
      const closure = mode === 'eyeToHand' ? mul(mul(inv(robot), handEye), vision) : mul(mul(robot, handEye), vision);
      return { x: closure.x, y: closure.y };
    });
  }, [samples, result, mode, visionScale]);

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
    setResiduals([]);
    setResult(undefined);
    setRobustWeights([]);
    setSelectedForExclusion([]);
    setBaseline(undefined);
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
    try {
      rows = JSON.parse(String(data.sampleResidualsJson ?? '[]')) as HandEyeResidualRow[];
    } catch { rows = []; }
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
    const indices = new Set<number>(outlierIndices);
    if (indices.size === 0) {
      messageApi.info(text('未发现异常样本', 'No outlier samples found'));
      return;
    }
    setSelectedForExclusion([...indices].sort((a, b) => a - b));
  };

  const excludeSelectedAndCompare = async () => {
    if (!result || residuals.length === 0) return;
    const excluded = [...selectedForExclusion].filter((index) => index >= 0 && index < samples.length).sort((a, b) => a - b);
    if (excluded.length === 0) {
      messageApi.warning(text('请先勾选要排除的样本', 'Select samples to exclude first'));
      return;
    }
    if (samples.length - excluded.length < 4) {
      messageApi.warning(text('至少保留 4 对位姿', 'Keep at least 4 pose pairs'));
      return;
    }
    const remaining = samples.filter((_, index) => !excluded.includes(index));
    setBusy(true);
    try {
      const solved = await callSolve(remaining);
      const snapshot: SolveSnapshot = { result, residuals, weights: robustWeights, samples: [...samples], excludedIndices: excluded };
      setBaseline(snapshot);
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
      sessionId: data.sessionId,
      name: data.name,
      sampleCount: samples.length,
      solved: Boolean(result),
      updatedAt: new Date().toISOString()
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
    setResult(undefined);
    setResiduals([]);
    setRobustWeights([]);
    setSelectedForExclusion([]);
    setBaseline(undefined);
  };

  const loadSession = async (id: string) => {
    setBusy(true);
    try {
      const data = await apiJson<HandEyeWizardSessionDocument>(calibration.wizardHandEyeSession(id), { errorLabel: text('加载会话失败', 'Failed to load the session') });
      applyDocument(data);
      const sampleCount = rowsFromSamplesJson(data.samplesJson, lang).length;
      writeLastHandEyeSession({
        sessionId: data.sessionId,
        name: data.name,
        sampleCount,
        solved: Boolean(data.lastSolveSummaryJson),
        updatedAt: new Date().toISOString()
      });
      setLastSession(readLastHandEyeSession());
      setStep(1);
      messageApi.success(text(`已加载会话「${data.name}」`, `Session "${data.name}" loaded`));
    } catch (error) {
      // 指向的会话已被删除或失效：清掉本地续做指针，避免每次打开都提示一个不存在的会话。
      if (lastSession?.sessionId === id) {
        clearLastHandEyeSession();
        setLastSession(undefined);
        messageApi.error(error instanceof Error
          ? text(`上次手眼会话已失效：${error.message}`, `Previous hand-eye session is no longer available: ${error.message}`)
          : text('上次手眼会话已失效，请重新创建', 'Previous hand-eye session is no longer available; create a new one'));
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
    clearLastHandEyeSession();
    setLastSession(undefined);
  };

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
      setResult(undefined);
      setResiduals([]);
      setRobustWeights([]);
      setSelectedForExclusion([]);
      setBaseline(undefined);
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
      const document = JSON.parse(snapshot.sourceDocumentJson) as HandEyeWizardSessionDocument;
      applyDocument(document);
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
      sourceFrame,
      ...(targetFrame ? { targetFrame } : {}),
      unit, sourceUnit, angularWeight, visionScale, robustLoss,
      ...(pinnedAssetId && pinnedVersion > 0 ? { handEyeAssetId: pinnedAssetId, handEyeAssetVersion: pinnedVersion } : {})
    });
    messageApi.success(selectedNodeType === 'calibration.handEye2D'
      ? text('已写入 handEye2D 节点参数', 'Parameters written to the handEye2D node')
      : text('已导出参数（请选中 calibration.handEye2D 节点以精确写入）', 'Parameters exported (select a calibration.handEye2D node for an exact write)'));
    setStep(3);
  };

  const closureScatter = (() => {
    if (closures.length === 0) return null;
    const xs = closures.map((p) => p.x);
    const ys = closures.map((p) => p.y);
    const minX = Math.min(...xs); const maxX = Math.max(...xs);
    const minY = Math.min(...ys); const maxY = Math.max(...ys);
    const pad = Math.max(maxX - minX, maxY - minY, 1e-6) * 0.15 + 1e-6;
    const width = 320; const height = 220;
    const sx = (x: number) => ((x - (minX - pad)) / (maxX - minX + 2 * pad)) * width;
    const sy = (y: number) => height - ((y - (minY - pad)) / (maxY - minY + 2 * pad)) * height;
    const meanX = xs.reduce((a, b) => a + b, 0) / xs.length;
    const meanY = ys.reduce((a, b) => a + b, 0) / ys.length;
    const spread = Math.max(...closures.map((p) => Math.hypot(p.x - meanX, p.y - meanY)));
    return (
      <div>
        <Typography.Text type="secondary">{text('闭合散点（求解后各样本的 Robot∘X∘Vision 应聚于一点；散布即残差）', 'Closure scatter (after solving, Robot∘X∘Vision per sample should converge to one point; the spread is the residual)')}</Typography.Text>
        <svg width={width} height={height} style={{ display: 'block', background: 'var(--vs-bg-deep)', border: '1px solid var(--vs-border-panel)', borderRadius: 4 }} role="img" aria-label={text('闭合散点图', 'Closure scatter plot')}>
          {closures.map((p, i) => (
            <circle key={i} cx={sx(p.x)} cy={sy(p.y)} r={3} fill={Number(result?.worstSampleIndex) === i ? 'var(--vs-text-danger)' : 'var(--vs-text-brand)'} />
          ))}
          <line x1={sx(meanX) - 6} y1={sy(meanY)} x2={sx(meanX) + 6} y2={sy(meanY)} stroke="var(--vs-status-success)" strokeWidth={1.5} />
          <line x1={sx(meanX)} y1={sy(meanY) - 6} x2={sx(meanX)} y2={sy(meanY) + 6} stroke="var(--vs-status-success)" strokeWidth={1.5} />
        </svg>
        <Typography.Text type="secondary">{text(`最大散布 ${spread.toFixed(4)} ${unit} · 均值 (${meanX.toFixed(3)}, ${meanY.toFixed(3)})`, `Max spread ${spread.toFixed(4)} ${unit} · mean (${meanX.toFixed(3)}, ${meanY.toFixed(3)})`)}</Typography.Text>
      </div>
    );
  })();

  return (
    <div>
      {contextHolder}
      {!sessionId && lastSession && (
        <Alert type="info" showIcon style={{ marginBottom: 12 }}
          title={text(`发现上次未结束的手眼标定：${lastSession.sampleCount} 对位姿${lastSession.solved ? ' · 已求解' : ''}`,
            `Previous hand-eye session found: ${lastSession.sampleCount} pose pair(s)${lastSession.solved ? ' · solved' : ''}`)}
          description={text(`「${lastSession.name}」最后活动 ${new Date(lastSession.updatedAt).toLocaleString()}。会话保存在服务器，可继续录入、求解或导出。`,
            `"${lastSession.name}" last active ${new Date(lastSession.updatedAt).toLocaleString()}. The session is stored on the server; continue editing, solving or exporting.`)}
          action={<Space orientation="vertical" size={4}>
            <Button type="primary" size="small" loading={busy} onClick={() => void resumeLastSession()}>{text('继续上次', 'Resume')}</Button>
            <Button size="small" onClick={dismissLastSession}>{text('忽略', 'Dismiss')}</Button>
          </Space>} />
      )}
      <Steps size="small" current={step} items={steps(lang).map((title) => ({ title }))} style={{ marginBottom: 16 }}
        onChange={setStep} />
      <Alert type="info" showIcon style={{ marginBottom: 12 }}
        title={text('二维手眼向导（平面 SE(2)）', '2D hand-eye wizard (planar SE(2))')}
        description={text('录入机器人位姿 + 视觉位姿对，求解前预览样本平面分布、角度跨度与近重合姿态，并排核对源/目标坐标系与换算比例；求解后区分拟合误差与留出样本误差，查看鲁棒权重与异常样本编号，可排除异常样本后并排对比两次解；支持会话持久化、CSV/JSON 导入导出、版本化资产保存，并导出到 calibration.handEye2D。仅平面手眼，非 3D。',
          'Enter robot pose + vision pose pairs; preview the planar distribution, angular span and near-coincident poses before solving, and verify the source/target frames and conversion scale side by side. After solving, distinguish fit error from held-out error, inspect robust weights and outlier sample IDs, exclude bad samples and compare both solutions side by side; supports session persistence, CSV/JSON import/export, versioned asset saving, and export to calibration.handEye2D. Planar hand-eye only, not 3D.')} />

      {step === 0 && (
        <Space orientation="vertical" size="middle">
          <Space wrap>
            <Select style={{ width: 180 }} value={mode} onChange={setMode} options={[
              { value: 'eyeInHand', label: text('眼在手上 eyeInHand', 'Eye-in-hand (eyeInHand)') },
              { value: 'eyeToHand', label: text('眼在手外 eyeToHand', 'Eye-to-hand (eyeToHand)') }
            ]} />
            <Space.Compact style={{ width: 200 }}><Space.Addon>sourceFrame</Space.Addon><Input value={sourceFrame} onChange={(e) => setSourceFrame(e.target.value)} /></Space.Compact>
            <Space.Compact style={{ width: 240 }}><Space.Addon>targetFrame</Space.Addon><Input placeholder={text('默认 RobotTool/Base', 'Defaults to RobotTool/Base')} value={targetFrame} onChange={(e) => setTargetFrame(e.target.value)} /></Space.Compact>
            <Space.Compact style={{ width: 140 }}><Space.Addon>unit</Space.Addon><Input value={unit} onChange={(e) => setUnit(e.target.value)} /></Space.Compact>
            <Space.Compact style={{ width: 160 }}><Space.Addon>sourceUnit</Space.Addon><Input value={sourceUnit} onChange={(e) => setSourceUnit(e.target.value)} /></Space.Compact>
          </Space>
          <Space wrap>
            <Space.Compact style={{ width: 200 }}><Space.Addon>visionScale</Space.Addon><InputNumber min={1e-6} max={1e6} step={0.001} value={visionScale} onChange={(v) => setVisionScale(Number(v ?? 1))} /></Space.Compact>
            <Space.Compact style={{ width: 220 }}><Space.Addon>angularWeight</Space.Addon><InputNumber min={0.001} max={1e6} value={angularWeight} onChange={(v) => setAngularWeight(Number(v ?? 50))} /></Space.Compact>
            <Select style={{ width: 220 }} value={robustLoss} onChange={setRobustLoss} options={[
              { value: 'none', label: text('鲁棒加权：无（最小二乘）', 'Robust weighting: none (least squares)') },
              { value: 'tukey', label: text('鲁棒加权：Tukey（剔除坏样本）', 'Robust weighting: Tukey (rejects bad samples)') }
            ]} />
            <Space.Compact><Space.Addon>maxTrans</Space.Addon><InputNumber min={0} value={maxTranslationError} onChange={(v) => setMaxTranslationError(Number(v ?? 0))} /></Space.Compact>
            <Space.Compact><Space.Addon>maxAngle°</Space.Addon><InputNumber min={0} value={maxAngleErrorDeg} onChange={(v) => setMaxAngleErrorDeg(Number(v ?? 0))} /></Space.Compact>
          </Space>
          {sourceUnit !== unit && visionScale === 1 && (
            <Alert type="warning" showIcon title={text('单位不一致', 'Unit mismatch')} description={text(`sourceUnit=${sourceUnit} 与 unit=${unit} 不同且 visionScale=1：视觉坐标将按原值参与求解。请设置 visionScale（目标单位/视觉单位，如 mm/px）或预先换算样本。`, `sourceUnit=${sourceUnit} differs from unit=${unit} while visionScale=1: vision coordinates will take part in the solve at their raw values. Set visionScale (target unit / vision unit, e.g. mm/px) or pre-convert the samples.`)} />
          )}
          <HandEyeCoordinateFramesPanel sourceFrame={sourceFrame} sourceUnit={sourceUnit} targetFrame={effectiveTargetFrame} unit={unit} visionScale={visionScale} frameSummary={frameSummary} robotCoverage={precheck.robotCoverage} />
          <Button type="primary" onClick={() => setStep(1)}>{text('下一步：录入样本', 'Next: enter samples')}</Button>
        </Space>
      )}

      {step === 1 && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          <Alert type={precheck.ok ? 'success' : 'warning'} showIcon
            title={text(`样本预检：机器人角度覆盖 ${precheck.robotCoverage.toFixed(1)}° · 视觉角度覆盖 ${precheck.visionCoverage.toFixed(1)}° · 机器人跨度 ${precheck.robotSpan.toFixed(3)} · 视觉跨度 ${precheck.visionSpan.toFixed(3)}`,
              `Sample pre-check: robot angular coverage ${precheck.robotCoverage.toFixed(1)}° · vision angular coverage ${precheck.visionCoverage.toFixed(1)}° · robot span ${precheck.robotSpan.toFixed(3)} · vision span ${precheck.visionSpan.toFixed(3)}`)}
            description={precheck.ok
              ? text('满足求解条件（≥4 对互异位姿，角度覆盖 ≥8°，平移跨度 ≥0.001）。', 'Solving conditions met (≥4 distinct pose pairs, angular coverage ≥8°, translation span ≥0.001).')
              : precheck.issues.join(text('；', '; '))} />
          <HandEyeNearCoincidentAlert pairs={nearCoincidentPairs} />
          <HandEyeCoordinateFramesPanel sourceFrame={sourceFrame} sourceUnit={sourceUnit} targetFrame={effectiveTargetFrame} unit={unit} visionScale={visionScale} frameSummary={frameSummary} robotCoverage={precheck.robotCoverage} />
          <HandEyeSamplePreview samples={samples} visionScale={visionScale} unit={unit} nearPairs={nearCoincidentPairs} duplicate={precheck.duplicate} robotCoverage={precheck.robotCoverage} visionCoverage={precheck.visionCoverage} />
          <Space wrap>
            <Space.Compact><Space.Addon>Rx</Space.Addon><InputNumber value={draft.robotX} onChange={(v) => setDraft((d) => ({ ...d, robotX: Number(v ?? 0) }))} /></Space.Compact>
            <Space.Compact><Space.Addon>Ry</Space.Addon><InputNumber value={draft.robotY} onChange={(v) => setDraft((d) => ({ ...d, robotY: Number(v ?? 0) }))} /></Space.Compact>
            <Space.Compact><Space.Addon>Rθ°</Space.Addon><InputNumber value={draft.robotThetaDeg} onChange={(v) => setDraft((d) => ({ ...d, robotThetaDeg: Number(v ?? 0) }))} /></Space.Compact>
            <Space.Compact><Space.Addon>Vx</Space.Addon><InputNumber value={draft.visionX} onChange={(v) => setDraft((d) => ({ ...d, visionX: Number(v ?? 0) }))} /></Space.Compact>
            <Space.Compact><Space.Addon>Vy</Space.Addon><InputNumber value={draft.visionY} onChange={(v) => setDraft((d) => ({ ...d, visionY: Number(v ?? 0) }))} /></Space.Compact>
            <Space.Compact><Space.Addon>Vθ°</Space.Addon><InputNumber value={draft.visionThetaDeg} onChange={(v) => setDraft((d) => ({ ...d, visionThetaDeg: Number(v ?? 0) }))} /></Space.Compact>
            <Button onClick={addSample}>{text('添加位姿对', 'Add pose pair')}</Button>
          </Space>
          <Table size="small" pagination={false} rowKey="key" dataSource={samples}
            columns={[
              { title: '#', width: 48, render: (_: unknown, __: SampleRow, i: number) => i },
              { title: 'Robot X/Y/θ', render: (_: unknown, r: SampleRow) => `${r.robotX}, ${r.robotY}, ${r.robotThetaDeg}` },
              { title: 'Vision X/Y/θ', render: (_: unknown, r: SampleRow) => `${r.visionX}, ${r.visionY}, ${r.visionThetaDeg}` },
              { title: '', width: 72, render: (_: unknown, r: SampleRow) => <Button size="small" danger onClick={() => removeSample(r.key)}>{text('删除', 'Delete')}</Button> }
            ]} />
          <Space wrap>
            <Space.Compact style={{ width: 260 }}><Space.Addon>{text('会话名', 'Session name')}</Space.Addon><Input placeholder={text('保存会话用', 'Used when saving the session')} value={sessionName} onChange={(e) => setSessionName(e.target.value)} /></Space.Compact>
            <Button loading={busy} onClick={() => void handleSaveSession()}>{text('保存会话', 'Save session')}</Button>
            <Button onClick={() => fileInputRef.current?.click()}>{text('导入 CSV/JSON', 'Import CSV/JSON')}</Button>
            <input ref={fileInputRef} type="file" accept=".json,.csv" style={{ display: 'none' }}
              onChange={(e) => { const file = e.target.files?.[0]; if (file) void importFile(file); e.target.value = ''; }} />
            <Button onClick={() => download('handeye-samples.json', samplesJson, 'application/json')}>{text('导出 JSON', 'Export JSON')}</Button>
            <Button onClick={exportCsv}>{text('导出 CSV', 'Export CSV')}</Button>
          </Space>
          {sessions.length > 0 && (
            <Table size="small" pagination={false} rowKey="sessionId" dataSource={sessions}
              columns={[
                { title: text('已保存会话', 'Saved sessions'), dataIndex: 'name' },
                { title: text('样本数', 'Samples'), dataIndex: 'sampleCount', width: 80 },
                { title: text('更新时间', 'Updated at'), dataIndex: 'updatedAt', width: 200, render: (v: string) => v?.replace('T', ' ').slice(0, 19) },
                {
                  title: '', width: 150, render: (_: unknown, r: HandEyeWizardSessionSummary) => (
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
            <Button type="primary" loading={busy} disabled={!precheck.ok} onClick={() => void solve()}>{text(`求解手眼（${samples.length} 对）`, `Solve hand-eye (${samples.length} pairs)`)}</Button>
          </Space>
        </Space>
      )}

      {step === 2 && (
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          {result && (
            <Alert type="success" showIcon
              title={text(`平移 RMS ${Number(result.translationRms ?? 0).toFixed(4)} · 角度 RMS ${Number(result.angleRmsDeg ?? 0).toFixed(3)}° · ${result.converged ? '已收敛' : '未收敛（迭代上限）'}（${String(result.iterations ?? '-')} 次）`,
                `Translation RMS ${Number(result.translationRms ?? 0).toFixed(4)} · angle RMS ${Number(result.angleRmsDeg ?? 0).toFixed(3)}° · ${result.converged ? 'converged' : 'not converged (iteration limit)'} (${String(result.iterations ?? '-')} iterations)`)}
              description={text(`最差样本 #${String(result.worstSampleIndex ?? '-')} · maxTrans ${Number(result.maxTranslationError ?? 0).toFixed(4)} · maxAngle ${Number(result.maxAngleErrorDeg ?? 0).toFixed(3)}° · 条件数 ${result.conditionNumber != null ? Number(result.conditionNumber).toExponential(2) : '-'} · σ(x,y,θ) = ${Number(result.stdDevX ?? 0).toFixed(4)}, ${Number(result.stdDevY ?? 0).toFixed(4)}, ${Number(result.angleStdDevDeg ?? 0).toFixed(4)}°`,
                `Worst sample #${String(result.worstSampleIndex ?? '-')} · maxTrans ${Number(result.maxTranslationError ?? 0).toFixed(4)} · maxAngle ${Number(result.maxAngleErrorDeg ?? 0).toFixed(3)}° · condition number ${result.conditionNumber != null ? Number(result.conditionNumber).toExponential(2) : '-'} · σ(x,y,θ) = ${Number(result.stdDevX ?? 0).toFixed(4)}, ${Number(result.stdDevY ?? 0).toFixed(4)}, ${Number(result.angleStdDevDeg ?? 0).toFixed(4)}°`) +
                (result.outlierSampleIndex != null ? text(` · 疑似坏样本 #${String(result.outlierSampleIndex)}（残差 > 3×中位数）`, ` · Suspected bad sample #${String(result.outlierSampleIndex)} (residual > 3× median)`) : '') +
                (result.crossCheckTranslationDelta != null ? text(` · 代数交叉验证 Δ平移 ${Number(result.crossCheckTranslationDelta).toFixed(4)} / Δ角度 ${Number(result.crossCheckAngleDeltaDeg ?? 0).toFixed(3)}°`, ` · Algebraic cross-check Δtranslation ${Number(result.crossCheckTranslationDelta).toFixed(4)} / Δangle ${Number(result.crossCheckAngleDeltaDeg ?? 0).toFixed(3)}°`) : '')} />
          )}
          {result?.unitWarning != null && <Alert type="warning" showIcon title={text('单位警告', 'Unit warning')} description={String(result.unitWarning)} />}
          {result && (
            <HandEyeSolveMetrics result={result} unit={unit} sampleCount={samples.length}
              heldOutTranslationRms={heldOutTranslationRms} heldOutAngleRmsDeg={heldOutAngleRmsDeg} outlierIndices={outlierIndices} />
          )}
          {baseline && result && (
            <HandEyeSolutionComparison
              baseline={{ result: baseline.result, samplesCount: baseline.samples.length, excludedIndices: baseline.excludedIndices }}
              result={result} samplesCount={samples.length} onRestore={restoreBaseline} />
          )}
          <HandEyeResidualTable residuals={residuals} worstSampleIndex={result && typeof result.worstSampleIndex === 'number' ? Number(result.worstSampleIndex) : undefined} outlierIndices={outlierIndices} selectedForExclusion={selectedForExclusion} robustWeights={robustWeights} onToggleExclusion={toggleExclusion} />
          {closureScatter}
          <Space wrap>
            <Button onClick={selectOutlierSamples} disabled={!residuals.length}>{text('勾选异常样本', 'Select outlier samples')}</Button>
            <Button loading={busy} disabled={selectedForExclusion.length === 0} onClick={() => void excludeSelectedAndCompare()}>
              {text(`排除所选（${selectedForExclusion.length}）并重算对比`, `Exclude selected (${selectedForExclusion.length}) & compare`)}
            </Button>
            <Button danger onClick={removeWorst} disabled={!residuals.length}>{text('剔除最差样本', 'Remove worst sample')}</Button>
            <Button loading={busy} onClick={() => void solve()}>{text('重新求解', 'Re-solve')}</Button>
            <Button type="primary" disabled={!canApplyToSelectedNode} onClick={apply}>
              {text('导出到节点', 'Export to node')}{selectedNodeType ? `（${selectedNodeType}）` : ''}
            </Button>
            <Button onClick={() => setStep(1)}>{text('返回录入', 'Back to entry')}</Button>
          </Space>
          <Space wrap>
            <Space.Compact style={{ width: 240 }}><Space.Addon>{text('资产ID', 'Asset ID')}</Space.Addon><Input placeholder={text('如 handeye-cell1', 'e.g. handeye-cell1')} value={assetId} onChange={(e) => setAssetId(e.target.value)} /></Space.Compact>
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
                  title: text('版本', 'Version'), width: 110, render: (_: unknown, r: HandEyeCalibrationAssetDescriptor) => (
                    <Select size="small" style={{ width: 90 }} value={assetVersions[r.id] ?? r.latestVersion}
                      onChange={(v) => setAssetVersions((prev) => ({ ...prev, [r.id]: v }))}
                      options={r.versions.map((v) => ({ value: v.version, label: `V${v.version}${v.published ? text('（已发布）', ' (published)') : ''}` }))} />
                  )
                },
                { title: text('已发布', 'Published'), width: 80, render: (_: unknown, r: HandEyeCalibrationAssetDescriptor) => r.publishedVersion != null ? `V${r.publishedVersion}` : '-' },
                {
                  title: '', width: 220, render: (_: unknown, r: HandEyeCalibrationAssetDescriptor) => {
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
        </Space>
      )}

      {step === 3 && (
        <Space orientation="vertical" style={{ width: '100%' }}>
          <Alert type="info" showIcon title={text('参数已导出', 'Parameters exported')}
            description={pinnedAssetId
              ? text(`附带资产锁定 ${pinnedAssetId} V${pinnedVersion}：发布/产线校验会复核求解结果与该版本一致。可在手眼节点中再次运行验证。`, `Asset pin ${pinnedAssetId} V${pinnedVersion} attached: release/line checks re-verify that the solve matches that version. You can run verification again in the hand-eye node.`)
              : text('可在手眼节点中再次运行验证。下方为当前 samplesJson。', 'You can run verification again in the hand-eye node. The current samplesJson is shown below.')} />
          <Input.TextArea rows={10} value={samplesJson} readOnly />
          <Button onClick={() => setStep(1)}>{text('继续编辑样本', 'Continue editing samples')}</Button>
        </Space>
      )}
    </div>
  );
}