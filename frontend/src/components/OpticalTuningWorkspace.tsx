import { useCallback, useEffect, useState } from 'react';
import {
  Alert, Button, Card, Checkbox, Col, Divider, InputNumber, Modal, Row, Select,
  Space, Statistic, Table, Tag, Typography, message
} from 'antd';
import { apiJson } from '../services/apiClient';
import { cameras as camerasApi, lights as lightsApi, opticalTuning as opticalApi } from '../services/endpoints';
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

  // Objective weights
  const [wRecall, setWRecall] = useState(0.35);
  const [wFpr, setWFpr] = useState(0.25);
  const [wSat, setWSat] = useState(0.15);
  const [wSnr, setWSnr] = useState(0.15);
  const [wTakt, setWTakt] = useState(0.10);
  const [maxCycleMs, setMaxCycleMs] = useState(500);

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
      onClose?.();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('关闭调试会话失败', 'Failed to close debug session'));
    } finally {
      setBusy(false);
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

          <Card size="small" title={text('调试迭代历史', 'Optimization Trial History')}>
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
