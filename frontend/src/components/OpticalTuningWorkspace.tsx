import { useCallback, useEffect, useState } from 'react';
import {
  Alert, Button, Card, Checkbox, Col, Divider, Input, InputNumber, Modal, Row, Select,
  Space, Statistic, Table, Tag, Typography, message
} from 'antd';
import { apiJson } from '../services/apiClient';
import { ai as aiApi, cameras as camerasApi, lights as lightsApi, opticalTuning as opticalApi } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type LightChannelState = {
  channel: number;
  enabled: boolean;
  intensity: number;
  strobeDurationUs: number;
  triggerSource: string;
};

type OpticalImageMetrics = {
  meanGray: number;
  p02Gray: number;
  p98Gray: number;
  effectiveGrayRange: number;
  dynamicRangeUtilization: number;
  noiseSigma: number;
  saturationRatio: number;
  glareRatio: number;
  edgeSnr: number;
  sharpness: number;
  defectContrast: number;
  cycleTimeMs: number;
};

type OpticalEvaluationResult = {
  metrics: OpticalImageMetrics;
  defectRecall: number;
  falsePositiveRate: number;
  usedProxyMetrics: boolean;
  compositeScore: number;
  passesConstraints: boolean;
  summary: string;
};

type OpticalCandidateConfig = {
  exposureUs: number;
  gainDb: number;
  lightChannels: LightChannelState[];
  focusPositionMm?: number | null;
  polarizerMode?: string | null;
  polarizerAngleDeg?: number | null;
  exposureMultipliers?: number[] | null;
};

type OpticalTrialRecord = {
  trialIndex: number;
  stage: string;
  config: OpticalCandidateConfig;
  evaluation: OpticalEvaluationResult;
  isBest: boolean;
  requiresManualAction: boolean;
  manualActionPrompt?: string | null;
};

type OpticalDebugSessionInfo = {
  sessionId: string;
  actor: string;
  authorizedDebugMode: boolean;
  cameraId: string;
  lightControllerId?: string | null;
  focusActuatorId?: string | null;
  polarizerId?: string | null;
  focusMotorized: boolean;
  polarizerMotorized: boolean;
  baseline: {
    cameraSettings: { exposureUs: number; gainDb: number };
    lightChannels: LightChannelState[];
    focusPositionMm?: number | null;
    polarizerMode?: string | null;
    polarizerAngleDeg?: number | null;
  };
  current: OpticalCandidateConfig;
  bestTrial?: OpticalTrialRecord | null;
  history: OpticalTrialRecord[];
  baselineRestored: boolean;
  status: string;
  pendingManualPrompt?: string | null;
  pendingConfig?: OpticalCandidateConfig | null;
  hardwareReadback?: {
    cameraSettings: { exposureUs: number; gainDb: number };
    cameraConnected: boolean;
    lightChannels: LightChannelState[];
    lightConnected?: boolean | null;
    focusPositionMm?: number | null;
    focusConnected?: boolean | null;
    polarizerMode?: string | null;
    polarizerAngleDeg?: number | null;
    polarizerConnected?: boolean | null;
    readAt: string;
  } | null;
  lastError?: string | null;
};

type OpticalAiCaseReference = {
  caseId: string;
  title: string;
  similarityScore: number;
  resolutionSummary: string;
  matchedReasons: string[];
};

type OpticalAutoTuneRequest = {
  optimizeExposure?: boolean;
  optimizeGain?: boolean;
  optimizeLightIntensity?: boolean;
  optimizeLightCombination?: boolean;
  optimizeFocus?: boolean;
  optimizeMultiExposure?: boolean;
  optimizePolarization?: boolean;
  minExposureUs?: number;
  maxExposureUs?: number;
  minGainDb?: number;
  maxGainDb?: number;
  minFocusMm?: number;
  maxFocusMm?: number;
  focusSteps?: number;
  weights?: {
    defectRecallWeight?: number;
    falsePositivePenaltyWeight?: number;
    saturationPenaltyWeight?: number;
    edgeSnrWeight?: number;
    cycleTimePenaltyWeight?: number;
    maxCycleTimeMs?: number;
  } | null;
};

type OpticalAiRecommendResponse = {
  recommendedConfig: OpticalCandidateConfig;
  autoTuneRequest: OpticalAutoTuneRequest;
  matchedCases: OpticalAiCaseReference[];
  summary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

type OpticalAiBottleneck = {
  category: string;
  severity: string;
  title: string;
  detail: string;
};

type OpticalAiDiagnoseResponse = {
  sessionId: string;
  sessionStatus: string;
  totalTrials: number;
  bottlenecks: OpticalAiBottleneck[];
  recommendedNextSteps: string[];
  suggestedAutoTuneRequest?: OpticalAutoTuneRequest | null;
  hardwareCommandIssued: boolean;
  summary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

type Props = {
  open?: boolean;
  onClose?: () => void;
  embedded?: boolean;
};

export default function OpticalTuningWorkspace({ open = true, onClose, embedded = false }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, contextHolder] = message.useMessage();

  const [cameraList, setCameraList] = useState<{ id: string; name: string }[]>([]);
  const [lightList, setLightList] = useState<{ id: string; name: string }[]>([]);
  const [focusList, setFocusList] = useState<{ id: string; name: string; motorized: boolean }[]>([]);
  const [polarizerList, setPolarizerList] = useState<{ id: string; name: string; motorized: boolean }[]>([]);

  const [cameraId, setCameraId] = useState<string>('');
  const [lightId, setLightId] = useState<string>('');
  const [focusId, setFocusId] = useState<string>('');
  const [polarizerId, setPolarizerId] = useState<string>('');

  const [session, setSession] = useState<OpticalDebugSessionInfo | null>(null);
  const [busy, setBusy] = useState(false);

  // 7 optimization toggles
  const [optExposure, setOptExposure] = useState(true);
  const [optGain, setOptGain] = useState(true);
  const [optLightIntensity, setOptLightIntensity] = useState(true);
  const [optLightCombo, setOptLightCombo] = useState(true);
  const [optFocus, setOptFocus] = useState(true);
  const [optMultiExposure, setOptMultiExposure] = useState(false);
  const [optPolarization, setOptPolarization] = useState(true);

  // Search bounds
  const [minExposureUs, setMinExposureUs] = useState(500);
  const [maxExposureUs, setMaxExposureUs] = useState(30000);
  const [minGainDb, setMinGainDb] = useState(0);
  const [maxGainDb, setMaxGainDb] = useState(18);
  const [minFocusMm, setMinFocusMm] = useState(10);
  const [maxFocusMm, setMaxFocusMm] = useState(40);
  const [focusSteps, setFocusSteps] = useState(5);

  // Objective weights
  const [wRecall, setWRecall] = useState(0.35);
  const [wFpr, setWFpr] = useState(0.25);
  const [wSat, setWSat] = useState(0.15);
  const [wSnr, setWSnr] = useState(0.15);
  const [wTakt, setWTakt] = useState(0.10);
  const [maxCycleMs, setMaxCycleMs] = useState(500);

  // AI initial recommendation & session diagnosis
  const [sceneDescription, setSceneDescription] = useState('');
  const [material, setMaterial] = useState('');
  const [reflectionCharacteristic, setReflectionCharacteristic] = useState('');
  const [aiMaxCycleMs, setAiMaxCycleMs] = useState<number>(500);
  const [aiBusy, setAiBusy] = useState(false);
  const [aiRecommend, setAiRecommend] = useState<OpticalAiRecommendResponse | null>(null);
  const [aiDiagnosis, setAiDiagnosis] = useState<OpticalAiDiagnoseResponse | null>(null);

  const loadHardware = useCallback(async () => {
    try {
      const [cams, lights, actuators] = await Promise.all([
        apiJson<{ id: string; name: string }[]>(camerasApi.list),
        apiJson<{ id: string; name: string }[]>(lightsApi.list),
        apiJson<{ focus: { id: string; name: string; motorized: boolean }[]; polarizers: { id: string; name: string; motorized: boolean }[] }>(lightsApi.actuators),
      ]);
      setCameraList(cams);
      setLightList(lights);
      setFocusList(actuators.focus);
      setPolarizerList(actuators.polarizers);
      if (!cameraId && cams.length > 0) setCameraId(cams[0].id);
      if (!lightId && lights.length > 0) setLightId(lights[0].id);
      if (!focusId && actuators.focus.length > 0) setFocusId(actuators.focus[0].id);
      if (!polarizerId && actuators.polarizers.length > 0) setPolarizerId(actuators.polarizers[0].id);
    } catch {
      // Hardware endpoints may be unavailable in pure offline preview
    }
  }, [cameraId, lightId, focusId, polarizerId]);

  useEffect(() => {
    if (open) void loadHardware();
  }, [open, loadHardware]);

  const enterDebugMode = async () => {
    if (!cameraId) {
      void messageApi.warning(text('请先选择目标相机', 'Please select a target camera'));
      return;
    }
    setBusy(true);
    try {
      const info = await apiJson<OpticalDebugSessionInfo>(opticalApi.sessions, {
        method: 'POST',
        body: JSON.stringify({
          cameraId,
          lightControllerId: lightId || null,
          focusActuatorId: focusId || null,
          polarizerId: polarizerId || null,
        }),
      });
      setSession(info);
      setAiDiagnosis(null);
      void messageApi.success(text('已进入授权光学调试模式并保存原始配置快照', 'Entered authorized optical debug mode with baseline snapshot'));
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('进入调试模式失败', 'Failed to enter debug mode'));
    } finally {
      setBusy(false);
    }
  };

  const runAutoOptimize = async () => {
    if (!session) return;
    setBusy(true);
    try {
      const result = await apiJson<{ session: OpticalDebugSessionInfo; trialsExecuted: number; pausedForManualConfirmation: boolean; manualPrompt?: string }>(
        opticalApi.autoOptimize(session.sessionId),
        {
          method: 'POST',
          body: JSON.stringify({
            optimizeExposure: optExposure,
            optimizeGain: optGain,
            optimizeLightIntensity: optLightIntensity,
            optimizeLightCombination: optLightCombo,
            optimizeFocus: optFocus,
            optimizeMultiExposure: optMultiExposure,
            optimizePolarization: optPolarization,
            minExposureUs,
            maxExposureUs,
            minGainDb,
            maxGainDb,
            minFocusMm,
            maxFocusMm,
            focusSteps,
            weights: {
              defectRecallWeight: wRecall,
              falsePositivePenaltyWeight: wFpr,
              saturationPenaltyWeight: wSat,
              edgeSnrWeight: wSnr,
              cycleTimePenaltyWeight: wTakt,
              maxCycleTimeMs: maxCycleMs,
            },
          }),
        }
      );
      setSession(result.session);
      if (result.pausedForManualConfirmation) {
        void messageApi.info(result.manualPrompt || text('需要手动确认光学调节步骤', 'Manual optical adjustment required'));
      } else if (!result.session.bestTrial) {
        void messageApi.warning(text('自动优化完成，但没有满足硬约束的候选配置，未推荐或留用任何方案', 'Auto-tuning finished without a feasible candidate; nothing was recommended'));
      } else {
        void messageApi.success(text(`自动优化完成，共评估 ${result.trialsExecuted} 组参数`, `Auto-tuning completed (${result.trialsExecuted} trials)`));
      }
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('自动优化失败', 'Auto-tuning failed'));
    } finally {
      setBusy(false);
    }
  };

  const confirmManualStep = async () => {
    if (!session) return;
    setBusy(true);
    try {
      const info = await apiJson<OpticalDebugSessionInfo>(opticalApi.confirmManual(session.sessionId), {
        method: 'POST',
        body: JSON.stringify({}),
      });
      setSession(info);
      if (info.pendingManualPrompt || info.status === 'AwaitingManualConfirmation') {
        void messageApi.warning(info.lastError || info.pendingManualPrompt || text('手动调节尚未完成确认', 'Manual step is not confirmed yet'));
      } else {
        void messageApi.success(text(`已确认手动调节并完成一次有效试验（共 ${info.history.length} 条）`, `Manual step confirmed with one valid trial (${info.history.length} total)`));
      }
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('确认失败', 'Confirmation failed'));
    } finally {
      setBusy(false);
    }
  };

  const restoreBaseline = async () => {
    if (!session) return;
    setBusy(true);
    try {
      const info = await apiJson<OpticalDebugSessionInfo>(opticalApi.restoreBaseline(session.sessionId), {
        method: 'POST',
      });
      setSession(info);
      if (!info.baselineRestored) {
        void messageApi.error(info.lastError || text('原始配置尚未确认恢复，请检查设备连接与手动步骤', 'Baseline restore was not verified; check device connection and manual steps'));
      } else {
        void messageApi.success(text('已恢复进入调试模式前的原始硬件配置', 'Restored original hardware baseline configuration'));
      }
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('恢复原始配置失败', 'Failed to restore baseline'));
    } finally {
      setBusy(false);
    }
  };

  const closeSession = async (restore: boolean) => {
    if (!session) {
      onClose?.();
      return;
    }
    setBusy(true);
    try {
      await apiJson(opticalApi.session(session.sessionId) + `?restoreBaseline=${restore}`, { method: 'DELETE' });
      setSession(null);
      setAiDiagnosis(null);
      onClose?.();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('关闭调试会话失败', 'Failed to close debug session'));
    } finally {
      setBusy(false);
    }
  };

  const requestAiRecommend = async () => {
    if (!sceneDescription.trim()) {
      void messageApi.warning(text('请先输入场景描述', 'Please enter a scene description'));
      return;
    }
    const selectedFocus = focusList.find(f => f.id === focusId);
    const selectedPolarizer = polarizerList.find(p => p.id === polarizerId);
    setAiBusy(true);
    try {
      const res = await apiJson<OpticalAiRecommendResponse>(aiApi.opticalRecommend, {
        method: 'POST',
        body: JSON.stringify({
          sceneDescription: sceneDescription.trim(),
          material: material.trim() || null,
          reflectionCharacteristic: reflectionCharacteristic.trim() || null,
          maxCycleTimeMs: aiMaxCycleMs,
          lightChannelCount: lightId ? 2 : 1,
          hasMotorizedFocus: Boolean(selectedFocus?.motorized),
          hasMotorizedPolarizer: Boolean(selectedPolarizer?.motorized),
          useAiNarrative: true,
        }),
      });
      setAiRecommend(res);
      void messageApi.success(text('已生成 AI 光学初始推荐（只读建议，未下发硬件）', 'Generated AI optical recommendation (read-only)'));
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('获取 AI 初始推荐失败', 'Failed to get AI optical recommendation'));
    } finally {
      setAiBusy(false);
    }
  };

  const applyAutoTuneBounds = (req: OpticalAutoTuneRequest) => {
    if (req.optimizeExposure !== undefined) setOptExposure(req.optimizeExposure);
    if (req.optimizeGain !== undefined) setOptGain(req.optimizeGain);
    if (req.optimizeLightIntensity !== undefined) setOptLightIntensity(req.optimizeLightIntensity);
    if (req.optimizeLightCombination !== undefined) setOptLightCombo(req.optimizeLightCombination);
    if (req.optimizeFocus !== undefined) setOptFocus(req.optimizeFocus);
    if (req.optimizeMultiExposure !== undefined) setOptMultiExposure(req.optimizeMultiExposure);
    if (req.optimizePolarization !== undefined) setOptPolarization(req.optimizePolarization);
    if (req.minExposureUs !== undefined) setMinExposureUs(req.minExposureUs);
    if (req.maxExposureUs !== undefined) setMaxExposureUs(req.maxExposureUs);
    if (req.minGainDb !== undefined) setMinGainDb(req.minGainDb);
    if (req.maxGainDb !== undefined) setMaxGainDb(req.maxGainDb);
    if (req.minFocusMm !== undefined) setMinFocusMm(req.minFocusMm);
    if (req.maxFocusMm !== undefined) setMaxFocusMm(req.maxFocusMm);
    if (req.focusSteps !== undefined) setFocusSteps(req.focusSteps);
    if (req.weights) {
      if (req.weights.defectRecallWeight !== undefined) setWRecall(req.weights.defectRecallWeight);
      if (req.weights.falsePositivePenaltyWeight !== undefined) setWFpr(req.weights.falsePositivePenaltyWeight);
      if (req.weights.saturationPenaltyWeight !== undefined) setWSat(req.weights.saturationPenaltyWeight);
      if (req.weights.edgeSnrWeight !== undefined) setWSnr(req.weights.edgeSnrWeight);
      if (req.weights.cycleTimePenaltyWeight !== undefined) setWTakt(req.weights.cycleTimePenaltyWeight);
      if (req.weights.maxCycleTimeMs !== undefined) setMaxCycleMs(req.weights.maxCycleTimeMs);
    }
    void messageApi.success(text('已将推荐搜索边界填入自动调优表单（未触发硬件下发）', 'Applied recommended search bounds to auto-tuning form (no hardware command issued)'));
  };

  const runAiDiagnose = async () => {
    if (!session) return;
    setAiBusy(true);
    try {
      const res = await apiJson<OpticalAiDiagnoseResponse>(aiApi.opticalDiagnose(session.sessionId), {
        method: 'POST',
        body: JSON.stringify({}),
      });
      setAiDiagnosis(res);
      void messageApi.success(text('已完成 AI 调优会话诊断', 'Completed AI optical tuning diagnosis'));
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('AI 调优诊断失败', 'AI optical diagnosis failed'));
    } finally {
      setAiBusy(false);
    }
  };

  const best = session?.bestTrial;
  const content = (
    <div data-testid="optical-tuning-workspace" style={{ padding: embedded ? 16 : 0 }}>
      {contextHolder}
      <Alert
        type={session ? 'success' : 'info'}
        showIcon
        style={{ marginBottom: 12 }}
        title={session
          ? text(`授权调试模式已激活（会话 ${session.sessionId.slice(0, 8)}）— 硬件租约锁定中`, `Authorized Debug Mode Active (${session.sessionId.slice(0, 8)}) — Hardware Leases Held`)
          : text('所有硬件参数调整必须在授权调试模式下进行，进入前会自动备份原始配置以支持一键恢复。', 'All hardware adjustments require Authorized Debug Mode. Original configuration is snapshotted before any mutation.')}
        action={
          session ? (
            <Space>
              <Button size="small" onClick={() => void restoreBaseline()} loading={busy} data-testid="restore-baseline-btn">
                {text('恢复原始配置', 'Restore Original Config')}
              </Button>
              <Button size="small" danger onClick={() => void closeSession(false)} loading={busy}>
                {text('退出调试', 'Exit Debug')}
              </Button>
            </Space>
          ) : (
            <Button size="small" type="primary" onClick={() => void enterDebugMode()} loading={busy} data-testid="enter-debug-btn">
              {text('进入授权调试模式', 'Enter Authorized Debug Mode')}
            </Button>
          )
        }
      />

      {session?.pendingManualPrompt && (
        <Alert
          type="warning"
          showIcon
          style={{ marginBottom: 12 }}
          title={session.pendingManualPrompt}
          action={
            <Button size="small" type="primary" onClick={() => void confirmManualStep()} loading={busy} data-testid="confirm-manual-btn">
              {text('已完成手动调节', 'Confirm Manual Step')}
            </Button>
          }
        />
      )}

      <Row gutter={12}>
        <Col xs={24} lg={10}>
          <Card
            size="small"
            title={text('AI 初始推荐（只读建议）', 'AI Initial Recommendation (Read-Only)')}
            style={{ marginBottom: 12 }}
            data-testid="ai-recommend-card"
          >
            <Space orientation="vertical" style={{ width: '100%' }} size={8}>
              <div>
                <Typography.Text style={{ fontSize: 12 }}>{text('场景描述', 'Scene Description')}</Typography.Text>
                <Input
                  size="small"
                  value={sceneDescription}
                  onChange={(e) => setSceneDescription(e.target.value)}
                  placeholder={text('例如：金属冲压件表面划痕与凹坑检测', 'e.g., Metal stamped part surface scratch & dent inspection')}
                  data-testid="ai-scene-input"
                />
              </div>
              <Row gutter={8}>
                <Col span={8}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('材质', 'Material')}</Typography.Text>
                  <Input
                    size="small"
                    value={material}
                    onChange={(e) => setMaterial(e.target.value)}
                    placeholder={text('铝合金/玻璃/PCB', 'Aluminum/Glass/PCB')}
                    data-testid="ai-material-input"
                  />
                </Col>
                <Col span={8}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('反光特征', 'Reflection')}</Typography.Text>
                  <Input
                    size="small"
                    value={reflectionCharacteristic}
                    onChange={(e) => setReflectionCharacteristic(e.target.value)}
                    placeholder={text('高反光/镜面/漫反射', 'Specular/Matte')}
                    data-testid="ai-reflection-input"
                  />
                </Col>
                <Col span={8}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('最大节拍 (ms)', 'Max Cycle (ms)')}</Typography.Text>
                  <InputNumber
                    size="small"
                    style={{ width: '100%' }}
                    min={20}
                    max={10000}
                    step={20}
                    value={aiMaxCycleMs}
                    onChange={(v) => setAiMaxCycleMs(v ?? 500)}
                    data-testid="ai-max-cycle-input"
                  />
                </Col>
              </Row>
              <Button
                size="small"
                type="default"
                block
                loading={aiBusy}
                onClick={() => void requestAiRecommend()}
                data-testid="ai-recommend-btn"
              >
                {text('获取 AI 初始推荐', 'Get AI Initial Recommendation')}
              </Button>

              {aiRecommend && (
                <div data-testid="ai-recommend-result" style={{ background: 'var(--vs-bg-subtle)', padding: 8, borderRadius: 6 }}>
                  <Space orientation="vertical" style={{ width: '100%' }} size={6}>
                    <Typography.Text strong style={{ fontSize: 12 }}>
                      {aiRecommend.summary}
                    </Typography.Text>
                    {aiRecommend.narrative && (
                      <Typography.Paragraph style={{ fontSize: 12, marginBottom: 4, whiteSpace: 'pre-wrap' }}>
                        {aiRecommend.narrative}
                      </Typography.Paragraph>
                    )}
                    <Space wrap size={4}>
                      <Tag color="blue">{text('推荐曝光', 'Rec Exp')}: {aiRecommend.recommendedConfig.exposureUs} us</Tag>
                      <Tag color="blue">{text('推荐增益', 'Rec Gain')}: {aiRecommend.recommendedConfig.gainDb} dB</Tag>
                      {aiRecommend.recommendedConfig.lightChannels?.map((ch) => (
                        <Tag key={ch.channel} color={ch.enabled ? 'cyan' : 'default'}>
                          CH{ch.channel}: {ch.enabled ? `${ch.intensity}%` : text('关', 'Off')}
                        </Tag>
                      ))}
                      {aiRecommend.recommendedConfig.polarizerMode && (
                        <Tag color="purple">
                          {text('偏振', 'Polarizer')}: {aiRecommend.recommendedConfig.polarizerMode}
                          {aiRecommend.recommendedConfig.polarizerAngleDeg != null ? ` (${aiRecommend.recommendedConfig.polarizerAngleDeg}°)` : ''}
                        </Tag>
                      )}
                    </Space>
                    {aiRecommend.autoTuneRequest && (
                      <Typography.Text type="secondary" style={{ fontSize: 11 }}>
                        {text('建议搜索边界', 'Suggested Bounds')}: {text('曝光', 'Exp')} [{aiRecommend.autoTuneRequest.minExposureUs ?? minExposureUs} ~ {aiRecommend.autoTuneRequest.maxExposureUs ?? maxExposureUs}] us,{' '}
                        {text('增益', 'Gain')} [{aiRecommend.autoTuneRequest.minGainDb ?? minGainDb} ~ {aiRecommend.autoTuneRequest.maxGainDb ?? maxGainDb}] dB
                      </Typography.Text>
                    )}
                    {aiRecommend.matchedCases && aiRecommend.matchedCases.length > 0 && (
                      <div data-testid="ai-matched-cases">
                        <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                          {text('相似历史案例', 'Similar Historical Cases')}:
                        </Typography.Text>
                        {aiRecommend.matchedCases.map((c) => (
                          <div key={c.caseId} style={{ fontSize: 12, marginTop: 4, paddingLeft: 6, borderLeft: '2px solid var(--vs-accent)' }}>
                            <div>
                              <Typography.Text strong style={{ fontSize: 12 }}>{c.title}</Typography.Text>{' '}
                              <Tag color="geekblue">{(c.similarityScore * 100).toFixed(0)}%</Tag>
                            </div>
                            <Typography.Text type="secondary" style={{ fontSize: 11 }}>{c.resolutionSummary}</Typography.Text>
                          </div>
                        ))}
                      </div>
                    )}
                    <Button
                      size="small"
                      type="primary"
                      ghost
                      block
                      onClick={() => applyAutoTuneBounds(aiRecommend.autoTuneRequest)}
                      data-testid="ai-apply-bounds-btn"
                    >
                      {text('一键填充搜索边界', 'Fill Search Bounds')}
                    </Button>
                  </Space>
                </div>
              )}
            </Space>
          </Card>

          <Card size="small" title={text('1. 硬件绑定与调试通道', '1. Hardware Binding')} style={{ marginBottom: 12 }}>
            <Space orientation="vertical" style={{ width: '100%' }} size={8}>
              <div>
                <Typography.Text type="secondary">{text('相机', 'Camera')}</Typography.Text>
                <Select
                  style={{ width: '100%' }}
                  disabled={Boolean(session)}
                  value={cameraId || undefined}
                  placeholder={text('选择相机', 'Select camera')}
                  options={cameraList.map(c => ({ value: c.id, label: `${c.name} (${c.id})` }))}
                  onChange={setCameraId}
                />
              </div>
              <div>
                <Typography.Text type="secondary">{text('多通道光源控制器', 'Multi-Channel Light Controller')}</Typography.Text>
                <Select
                  allowClear
                  style={{ width: '100%' }}
                  disabled={Boolean(session)}
                  value={lightId || undefined}
                  placeholder={text('选择光源控制器', 'Select light controller')}
                  options={lightList.map(l => ({ value: l.id, label: `${l.name} (${l.id})` }))}
                  onChange={(v) => setLightId(v ?? '')}
                />
              </div>
              <Row gutter={8}>
                <Col span={12}>
                  <Typography.Text type="secondary">{text('对焦执行器', 'Focus Actuator')}</Typography.Text>
                  <Select
                    allowClear
                    style={{ width: '100%' }}
                    disabled={Boolean(session)}
                    value={focusId || undefined}
                    options={focusList.map(f => ({ value: f.id, label: `${f.name}${f.motorized ? '' : ' (Manual)'}` }))}
                    onChange={(v) => setFocusId(v ?? '')}
                  />
                </Col>
                <Col span={12}>
                  <Typography.Text type="secondary">{text('偏振模块', 'Polarizer')}</Typography.Text>
                  <Select
                    allowClear
                    style={{ width: '100%' }}
                    disabled={Boolean(session)}
                    value={polarizerId || undefined}
                    options={polarizerList.map(p => ({ value: p.id, label: `${p.name}${p.motorized ? '' : ' (Manual)'}` }))}
                    onChange={(v) => setPolarizerId(v ?? '')}
                  />
                </Col>
              </Row>
            </Space>
          </Card>

          <Card size="small" title={text('2. 参数与自动优化目标', '2. Parameters & Optimization Targets')} style={{ marginBottom: 12 }}>
            <Space orientation="vertical" style={{ width: '100%' }} size={6}>
              <Checkbox checked={optExposure} onChange={(e) => setOptExposure(e.target.checked)}>
                {text('曝光时间 → 有效灰度范围', 'Exposure Time → Effective Gray Range')}
              </Checkbox>
              <Checkbox checked={optGain} onChange={(e) => setOptGain(e.target.checked)}>
                {text('增益 → 降低噪声', 'Gain → Reduce Noise')}
              </Checkbox>
              <Checkbox checked={optLightIntensity} onChange={(e) => setOptLightIntensity(e.target.checked)}>
                {text('光源亮度 → 提高缺陷对比度', 'Light Intensity → Improve Defect Contrast')}
              </Checkbox>
              <Checkbox checked={optLightCombo} onChange={(e) => setOptLightCombo(e.target.checked)}>
                {text('多通道光源组合 → 抑制反光', 'Multi-Channel Combination → Suppress Glare')}
              </Checkbox>
              <Checkbox checked={optFocus} onChange={(e) => setOptFocus(e.target.checked)}>
                {text('镜头焦距 / 电动对焦 → 提高清晰度', 'Focus Position → Improve Sharpness')}
              </Checkbox>
              <Checkbox checked={optMultiExposure} onChange={(e) => setOptMultiExposure(e.target.checked)}>
                {text('多次曝光 (HDR) → 提高动态范围', 'Multi-Exposure (HDR) → Dynamic Range')}
              </Checkbox>
              <Checkbox checked={optPolarization} onChange={(e) => setOptPolarization(e.target.checked)}>
                {text('偏振配置 → 减少镜面反射', 'Polarization → Reduce Specular Reflection')}
              </Checkbox>
              <Divider style={{ margin: '6px 0' }} />
              <Row gutter={[8, 6]}>
                <Col span={12}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('最小曝光 (us)', 'Min Exposure (us)')}</Typography.Text>
                  <InputNumber size="small" style={{ width: '100%' }} min={10} max={1000000} value={minExposureUs} onChange={(v) => setMinExposureUs(v ?? 500)} data-testid="min-exposure-input" />
                </Col>
                <Col span={12}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('最大曝光 (us)', 'Max Exposure (us)')}</Typography.Text>
                  <InputNumber size="small" style={{ width: '100%' }} min={10} max={1000000} value={maxExposureUs} onChange={(v) => setMaxExposureUs(v ?? 30000)} data-testid="max-exposure-input" />
                </Col>
                <Col span={12}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('最小增益 (dB)', 'Min Gain (dB)')}</Typography.Text>
                  <InputNumber size="small" style={{ width: '100%' }} min={0} max={48} step={0.5} value={minGainDb} onChange={(v) => setMinGainDb(v ?? 0)} data-testid="min-gain-input" />
                </Col>
                <Col span={12}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('最大增益 (dB)', 'Max Gain (dB)')}</Typography.Text>
                  <InputNumber size="small" style={{ width: '100%' }} min={0} max={48} step={0.5} value={maxGainDb} onChange={(v) => setMaxGainDb(v ?? 18)} data-testid="max-gain-input" />
                </Col>
                <Col span={8}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('最小焦距 (mm)', 'Min Focus')}</Typography.Text>
                  <InputNumber size="small" style={{ width: '100%' }} min={0} max={500} value={minFocusMm} onChange={(v) => setMinFocusMm(v ?? 10)} data-testid="min-focus-input" />
                </Col>
                <Col span={8}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('最大焦距 (mm)', 'Max Focus')}</Typography.Text>
                  <InputNumber size="small" style={{ width: '100%' }} min={0} max={500} value={maxFocusMm} onChange={(v) => setMaxFocusMm(v ?? 40)} data-testid="max-focus-input" />
                </Col>
                <Col span={8}>
                  <Typography.Text style={{ fontSize: 12 }}>{text('对焦步数', 'Focus Steps')}</Typography.Text>
                  <InputNumber size="small" style={{ width: '100%' }} min={2} max={30} value={focusSteps} onChange={(v) => setFocusSteps(v ?? 5)} data-testid="focus-steps-input" />
                </Col>
              </Row>
            </Space>
          </Card>

          <Card size="small" title={text('3. 综合评价函数权重', '3. Objective Function Weights')}>
            <Row gutter={[8, 8]}>
              <Col span={12}>
                <Typography.Text style={{ fontSize: 12 }}>{text('缺陷检出率权重', 'Defect Recall')}</Typography.Text>
                <InputNumber size="small" style={{ width: '100%' }} min={0} max={1} step={0.05} value={wRecall} onChange={(v) => setWRecall(v ?? 0.35)} />
              </Col>
              <Col span={12}>
                <Typography.Text style={{ fontSize: 12 }}>{text('误检率惩罚权重', 'False Positive Penalty')}</Typography.Text>
                <InputNumber size="small" style={{ width: '100%' }} min={0} max={1} step={0.05} value={wFpr} onChange={(v) => setWFpr(v ?? 0.25)} />
              </Col>
              <Col span={12}>
                <Typography.Text style={{ fontSize: 12 }}>{text('饱和比例惩罚权重', 'Saturation Penalty')}</Typography.Text>
                <InputNumber size="small" style={{ width: '100%' }} min={0} max={1} step={0.05} value={wSat} onChange={(v) => setWSat(v ?? 0.15)} />
              </Col>
              <Col span={12}>
                <Typography.Text style={{ fontSize: 12 }}>{text('边缘信噪比权重', 'Edge SNR')}</Typography.Text>
                <InputNumber size="small" style={{ width: '100%' }} min={0} max={1} step={0.05} value={wSnr} onChange={(v) => setWSnr(v ?? 0.15)} />
              </Col>
              <Col span={12}>
                <Typography.Text style={{ fontSize: 12 }}>{text('检测节拍权重', 'Cycle Time Weight')}</Typography.Text>
                <InputNumber size="small" style={{ width: '100%' }} min={0} max={1} step={0.05} value={wTakt} onChange={(v) => setWTakt(v ?? 0.10)} />
              </Col>
              <Col span={12}>
                <Typography.Text style={{ fontSize: 12 }}>{text('最大节拍预算 (ms)', 'Max Cycle Time (ms)')}</Typography.Text>
                <InputNumber size="small" style={{ width: '100%' }} min={20} max={5000} step={20} value={maxCycleMs} onChange={(v) => setMaxCycleMs(v ?? 500)} />
              </Col>
            </Row>
            <Divider style={{ margin: '10px 0' }} />
            <Button
              type="primary"
              block
              disabled={!session}
              loading={busy}
              onClick={() => void runAutoOptimize()}
              data-testid="run-optical-optimize-btn"
            >
              {text('启动多光源协同自动优化', 'Start Multi-Light Auto-Optimization')}
            </Button>
          </Card>
        </Col>

        <Col xs={24} lg={14}>
          <Card size="small" title={text('光学评估与最优解对比', 'Optical Evaluation & Best Candidate')} style={{ marginBottom: 12 }}>
            {best ? (
              <>
                <Row gutter={12} style={{ marginBottom: 12 }}>
                  <Col span={6}><Statistic title={text('综合评分', 'Composite Score')} value={best.evaluation.compositeScore} precision={3} /></Col>
                  <Col span={6}><Statistic title={text('缺陷检出率', 'Defect Recall')} value={best.evaluation.defectRecall * 100} precision={1} suffix="%" /></Col>
                  <Col span={6}><Statistic title={text('误检率', 'False Positive')} value={best.evaluation.falsePositiveRate * 100} precision={1} suffix="%" /></Col>
                  <Col span={6}><Statistic title={text('边缘信噪比', 'Edge SNR')} value={best.evaluation.metrics.edgeSnr} precision={1} /></Col>
                </Row>
                <Space wrap size={6}>
                  <Tag color="blue">{text('曝光', 'Exp')}: {best.config.exposureUs} us</Tag>
                  <Tag color="blue">{text('增益', 'Gain')}: {best.config.gainDb} dB</Tag>
                  <Tag color={best.evaluation.metrics.saturationRatio <= 0.03 ? 'green' : 'red'}>
                    {text('饱和比例', 'Saturation')}: {(best.evaluation.metrics.saturationRatio * 100).toFixed(2)}%
                  </Tag>
                  <Tag color="purple">{text('节拍', 'Takt')}: {best.evaluation.metrics.cycleTimeMs.toFixed(0)} ms</Tag>
                  {best.evaluation.usedProxyMetrics && (
                    <Tag color="gold">{text('无标注：对比度/SNR 代理', 'Proxy: Contrast/SNR')}</Tag>
                  )}
                </Space>
              </>
            ) : (
              <Typography.Text type="secondary">
                {text('进入授权调试模式并运行自动优化后，此处将显示最优光学参数组合与评价指标。', 'Enter Authorized Debug Mode and run auto-optimization to view best optical parameters and metrics.')}
              </Typography.Text>
            )}
          </Card>

          <Card size="small" title={text('调试迭代历史', 'Optimization Trial History')} style={{ marginBottom: session ? 12 : 0 }}>
            <Table
              size="small"
              rowKey="trialIndex"
              pagination={{ pageSize: 6 }}
              dataSource={session?.history ?? []}
              columns={[
                { title: '#', dataIndex: 'trialIndex', width: 45 },
                { title: text('阶段', 'Stage'), dataIndex: 'stage', width: 120 },
                {
                  title: text('评分', 'Score'),
                  width: 85,
                  render: (_, row) => (
                    <Space size={4}>
                      <span>{row.evaluation.compositeScore.toFixed(3)}</span>
                      {row.isBest && <Tag color="green">Best</Tag>}
                    </Space>
                  ),
                },
                { title: text('饱和%', 'Sat%'), width: 75, render: (_, row) => `${(row.evaluation.metrics.saturationRatio * 100).toFixed(2)}%` },
                { title: 'Edge SNR', width: 85, render: (_, row) => row.evaluation.metrics.edgeSnr.toFixed(1) },
                { title: text('节拍(ms)', 'Takt(ms)'), width: 85, render: (_, row) => row.evaluation.metrics.cycleTimeMs.toFixed(0) },
              ]}
            />
          </Card>

          {session && (
            <Card
              size="small"
              title={text('AI 调优诊断（只读分析）', 'AI Tuning Diagnosis (Read-Only)')}
              data-testid="ai-diagnose-card"
              extra={
                <Button
                  size="small"
                  type="primary"
                  ghost
                  loading={aiBusy}
                  onClick={() => void runAiDiagnose()}
                  data-testid="ai-diagnose-btn"
                >
                  {text('AI 调优诊断', 'AI Tuning Diagnosis')}
                </Button>
              }
            >
              {aiDiagnosis ? (
                <Space orientation="vertical" style={{ width: '100%' }} size={8} data-testid="ai-diagnose-result">
                  <Typography.Text strong style={{ fontSize: 12 }}>{aiDiagnosis.summary}</Typography.Text>
                  {aiDiagnosis.narrative && (
                    <Typography.Paragraph style={{ fontSize: 12, marginBottom: 4, whiteSpace: 'pre-wrap' }}>
                      {aiDiagnosis.narrative}
                    </Typography.Paragraph>
                  )}
                  <div>
                    <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                      {text('识别到的瓶颈', 'Detected Bottlenecks')}:
                    </Typography.Text>
                    {aiDiagnosis.bottlenecks.length === 0 ? (
                      <div style={{ marginTop: 4 }}>
                        <Tag color="green">{text('未检测到明显光学瓶颈', 'No significant optical bottleneck detected')}</Tag>
                      </div>
                    ) : (
                      <Space orientation="vertical" style={{ width: '100%', marginTop: 4 }} size={4}>
                        {aiDiagnosis.bottlenecks.map((b, idx) => (
                          <div key={`${b.category}-${idx}`} style={{ padding: '4px 8px', borderRadius: 4, background: 'var(--vs-bg-subtle)' }}>
                            <Space size={6}>
                              <Tag color={b.severity.toLowerCase() === 'high' || b.severity.toLowerCase() === 'critical' ? 'red' : b.severity.toLowerCase() === 'medium' ? 'orange' : 'blue'}>
                                {b.severity}
                              </Tag>
                              <Tag>{b.category}</Tag>
                              <Typography.Text strong style={{ fontSize: 12 }}>{b.title}</Typography.Text>
                            </Space>
                            <div style={{ fontSize: 12, color: 'var(--vs-text-3)', marginTop: 2 }}>{b.detail}</div>
                          </div>
                        ))}
                      </Space>
                    )}
                  </div>
                  {aiDiagnosis.recommendedNextSteps.length > 0 && (
                    <div>
                      <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                        {text('下一步建议', 'Recommended Next Steps')}:
                      </Typography.Text>
                      <ul style={{ margin: '4px 0 0 18px', padding: 0, fontSize: 12 }}>
                        {aiDiagnosis.recommendedNextSteps.map((step, idx) => (
                          <li key={idx}>{step}</li>
                        ))}
                      </ul>
                    </div>
                  )}
                </Space>
              ) : (
                <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                  {text('点击右上角「AI 调优诊断」，分析当前会话的过曝、欠曝、反光或停滞瓶颈并获取下一步建议。', 'Click "AI Tuning Diagnosis" to analyze overexposure, underexposure, glare, or stagnation bottlenecks and get next-step suggestions.')}
                </Typography.Text>
              )}
            </Card>
          )}
        </Col>
      </Row>
    </div>
  );

  if (embedded) return content;

  return (
    <Modal
      open={open}
      onCancel={() => void closeSession(false)}
      footer={null}
      width={1180}
      title={text('多光源自动调试工作区', 'Multi-Light Optical Tuning Workspace')}
      destroyOnHidden
    >
      {content}
    </Modal>
  );
}
