import type { ReactNode } from 'react';
import { Alert, Button, Checkbox, InputNumber, Select, Space, Typography } from 'antd';
import type { ProductionRuntimeConfig } from '../domain/types';
import type { ProductionJobItem } from '../hooks/useProductionMonitor';
import type { MessageKey } from '../i18n';
import { maxStopTimeoutMs } from './productionPanelSupport';

export function ProductionConfigTab({
  config,
  jobs,
  initialJobId,
  dirty,
  configLocked,
  changeConfig,
  saveRow,
  t
}: {
  config: ProductionRuntimeConfig;
  jobs: ProductionJobItem[];
  initialJobId?: string;
  dirty: boolean;
  configLocked: boolean;
  changeConfig: (patch: Partial<ProductionRuntimeConfig>) => void;
  saveRow: ReactNode;
  t: (key: MessageKey, params?: Record<string, string | number>) => string;
}) {
  return (
    <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
      {initialJobId && config.jobId === initialJobId && dirty && <Alert type="info" showIcon
        title={t('production.config.publishedCandidateTitle')}
        description={t('production.config.publishedCandidateBody')} />}
      <Space wrap>
        <label htmlFor="prod-cfg-job">{t('production.config.job')}</label>
        <Select
          id="prod-cfg-job"
          style={{ width: 320 }} aria-label={t('production.config.job')}
          disabled={configLocked}
          value={config.jobId ?? undefined}
          placeholder={t('production.config.selectPublished')}
          options={jobs.filter(x => x.publishedVersion != null).map(x => ({ value: x.id, label: `${x.name} · V${x.publishedVersion}` }))}
          onChange={(jobId) => changeConfig({ jobId })}
        />
        <Checkbox disabled={configLocked} checked={config.autoStart} onChange={e => changeConfig({ autoStart: e.target.checked })}>{t('production.config.autoStart')}</Checkbox>
        <Checkbox disabled={configLocked} checked={config.autoRecover} onChange={e => changeConfig({ autoRecover: e.target.checked })}>{t('production.config.autoRecover')}</Checkbox>
      </Space>
      <Space wrap>
        <label htmlFor="prod-cfg-cycle-delay">{t('production.config.cycleDelay')}</label><Space.Compact><InputNumber id="prod-cfg-cycle-delay" aria-label={t('production.config.cycleDelay')} disabled={configLocked} min={0} max={60000} value={config.cycleDelayMs} onChange={v => changeConfig({ cycleDelayMs: Number(v ?? 0) })} /><Space.Addon>{t('production.unit.ms')}</Space.Addon></Space.Compact>
        <label htmlFor="prod-cfg-max-cycle">{t('production.config.watchdogTimeout')}</label><Space.Compact><InputNumber id="prod-cfg-max-cycle" aria-label={t('production.config.watchdogTimeout')} disabled={configLocked} min={100} max={600000} value={config.maxCycleMs} onChange={v => changeConfig({ maxCycleMs: Number(v ?? 15000) })} /><Space.Addon>{t('production.unit.ms')}</Space.Addon></Space.Compact>
        <label htmlFor="prod-cfg-max-failures">{t('production.config.maxConsecutiveFailures')}</label><InputNumber id="prod-cfg-max-failures" disabled={configLocked} min={1} max={1000} value={config.maxConsecutiveFailures} onChange={v => changeConfig({ maxConsecutiveFailures: Number(v ?? 3) })} />
        <label htmlFor="prod-cfg-recovery-delay">{t('production.config.recoveryDelay')}</label><Space.Compact><InputNumber id="prod-cfg-recovery-delay" disabled={configLocked} min={0} max={600000} value={config.recoveryDelayMs} onChange={v => changeConfig({ recoveryDelayMs: Number(v ?? 1000) })} /><Space.Addon>{t('production.unit.ms')}</Space.Addon></Space.Compact>
        <label htmlFor="prod-cfg-stop-timeout">{t('production.config.stopTimeout')}</label><Space.Compact><InputNumber id="prod-cfg-stop-timeout" disabled={configLocked} min={100} max={maxStopTimeoutMs} value={config.stopTimeoutMs} onChange={v => changeConfig({ stopTimeoutMs: Number(v ?? 5000) })} /><Space.Addon>{t('production.unit.ms')}</Space.Addon></Space.Compact>
      </Space>
      {saveRow}
    </Space>
  );
}

export function ProductionPtpTab({
  config,
  configLocked,
  changeConfig,
  saveRow,
  t
}: {
  config: ProductionRuntimeConfig;
  configLocked: boolean;
  changeConfig: (patch: Partial<ProductionRuntimeConfig>) => void;
  saveRow: ReactNode;
  t: (key: MessageKey, params?: Record<string, string | number>) => string;
}) {
  return (
    <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
      <Checkbox disabled={configLocked} checked={config.ptpDriftGuardEnabled} onChange={e => changeConfig({ ptpDriftGuardEnabled: e.target.checked })}>{t('production.ptp.enable')}</Checkbox>
      <Space wrap>
        <label htmlFor="prod-ptp-window">{t('production.ptp.window')}</label><Space.Compact><InputNumber id="prod-ptp-window" disabled={configLocked || !config.ptpDriftGuardEnabled} min={5} max={500} value={config.ptpGuardWindowRuns} onChange={v => changeConfig({ ptpGuardWindowRuns: Number(v ?? 20) })} /><Space.Addon>{t('production.unit.runs')}</Space.Addon></Space.Compact>
        <label htmlFor="prod-ptp-min-evidence">{t('production.ptp.minEvidence')}</label><Space.Compact><InputNumber id="prod-ptp-min-evidence" disabled={configLocked || !config.ptpDriftGuardEnabled} min={1} max={config.ptpGuardWindowRuns} value={config.ptpGuardMinimumEvidenceRuns} onChange={v => changeConfig({ ptpGuardMinimumEvidenceRuns: Number(v ?? 5) })} /><Space.Addon>{t('production.unit.runs')}</Space.Addon></Space.Compact>
        <label htmlFor="prod-ptp-ready-rate">{t('production.ptp.minReadyRate')}</label><Space.Compact><InputNumber id="prod-ptp-ready-rate" disabled={configLocked || !config.ptpDriftGuardEnabled} min={50} max={100} value={Math.round(config.ptpGuardMinimumReadyRate * 1000) / 10} onChange={v => changeConfig({ ptpGuardMinimumReadyRate: Number(v ?? 99) / 100 })} /><Space.Addon>%</Space.Addon></Space.Compact>
        <label htmlFor="prod-ptp-check-cycles">{t('production.ptp.checkCycles')}</label><Space.Compact><InputNumber id="prod-ptp-check-cycles" disabled={configLocked || !config.ptpDriftGuardEnabled} min={1} max={10000} value={config.ptpGuardCheckEveryCycles} onChange={v => changeConfig({ ptpGuardCheckEveryCycles: Number(v ?? 10) })} /><Space.Addon>{t('production.unit.cycles')}</Space.Addon></Space.Compact>
        <Checkbox disabled={configLocked || !config.ptpDriftGuardEnabled} checked={config.ptpGuardFaultOnMasterClockChange} onChange={e => changeConfig({ ptpGuardFaultOnMasterClockChange: e.target.checked })}>{t('production.ptp.faultOnMasterClockChange')}</Checkbox>
      </Space>
      {saveRow}
    </Space>
  );
}

export function ProductionSyncTab({
  config,
  configLocked,
  changeConfig,
  saveRow,
  t
}: {
  config: ProductionRuntimeConfig;
  configLocked: boolean;
  changeConfig: (patch: Partial<ProductionRuntimeConfig>) => void;
  saveRow: ReactNode;
  t: (key: MessageKey, params?: Record<string, string | number>) => string;
}) {
  const applySyncPreset = (preset: 'strict' | 'balanced' | 'relaxed') => {
    if (preset === 'strict') {
      changeConfig({
        synchronizationHealthGuardEnabled: true,
        synchronizationGuardWindowRuns: 30,
        synchronizationGuardMinimumEvidenceRuns: 10,
        synchronizationGuardCheckEveryCycles: 3,
        synchronizationGuardMaximumFailureRate: 0.01,
        synchronizationGuardMaximumFrameTimeoutRate: 0.01,
        synchronizationGuardMaxConsecutiveFailures: 1,
        synchronizationGuardMaximumNativeFrameLossRate: 0.001,
        synchronizationGuardMaximumBufferUnderruns: 0,
        synchronizationGuardMaximumResynchronizations: 0,
        synchronizationGuardMaximumSequenceGapRate: 0.002,
        synchronizationGuardUnhealthyChecksToFault: 1,
        synchronizationGuardHealthyChecksToRecover: 5,
        synchronizationGuardRecoveryTimeoutMs: 30000,
      });
      return;
    }
    if (preset === 'relaxed') {
      changeConfig({
        synchronizationHealthGuardEnabled: true,
        synchronizationGuardWindowRuns: 10,
        synchronizationGuardMinimumEvidenceRuns: 3,
        synchronizationGuardCheckEveryCycles: 10,
        synchronizationGuardMaximumFailureRate: 0.15,
        synchronizationGuardMaximumFrameTimeoutRate: 0.15,
        synchronizationGuardMaxConsecutiveFailures: 4,
        synchronizationGuardMaxConsecutiveSkewViolations: 5,
        synchronizationGuardMaximumNativeFrameLossRate: 0.02,
        synchronizationGuardMaximumBufferUnderruns: 3,
        synchronizationGuardMaximumResynchronizations: 2,
        synchronizationGuardMaximumSequenceGapRate: 0.05,
        synchronizationGuardUnhealthyChecksToFault: 3,
        synchronizationGuardHealthyChecksToRecover: 2,
        synchronizationGuardRecoveryTimeoutMs: 60000,
      });
      return;
    }
    changeConfig({
      synchronizationHealthGuardEnabled: true,
      synchronizationGuardWindowRuns: 20,
      synchronizationGuardMinimumEvidenceRuns: 5,
      synchronizationGuardCheckEveryCycles: 5,
      synchronizationGuardMaximumFailureRate: 0.05,
      synchronizationGuardMaximumFrameTimeoutRate: 0.05,
      synchronizationGuardMaxConsecutiveFailures: 2,
      synchronizationGuardMaxConsecutiveSkewViolations: 3,
      synchronizationGuardMaximumNativeFrameLossRate: 0.005,
      synchronizationGuardMaximumBufferUnderruns: 0,
      synchronizationGuardMaximumResynchronizations: 0,
      synchronizationGuardMaximumSequenceGapRate: 0.01,
      synchronizationGuardUnhealthyChecksToFault: 2,
      synchronizationGuardHealthyChecksToRecover: 3,
      synchronizationGuardRecoveryTimeoutMs: 30000,
    });
  };

  return (
    <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
      <Space wrap align="center">
        <Checkbox disabled={configLocked} checked={config.synchronizationHealthGuardEnabled} onChange={e => changeConfig({ synchronizationHealthGuardEnabled: e.target.checked })}>{t('production.sync.enable')}</Checkbox>
        <Typography.Text type="secondary">{t('production.sync.preset')}</Typography.Text>
        <Button size="small" disabled={configLocked} onClick={() => applySyncPreset('strict')}>{t('production.sync.presetStrict')}</Button>
        <Button size="small" disabled={configLocked} onClick={() => applySyncPreset('balanced')}>{t('production.sync.presetBalanced')}</Button>
        <Button size="small" disabled={configLocked} onClick={() => applySyncPreset('relaxed')}>{t('production.sync.presetRelaxed')}</Button>
      </Space>

      <div>
        <Typography.Text strong style={{ display: 'block', marginBottom: 6 }}>{t('production.sync.sectionWindow')}</Typography.Text>
        <Space wrap>
          <label htmlFor="prod-sync-window">{t('production.ptp.window')}</label><Space.Compact><InputNumber id="prod-sync-window" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={5} max={500} value={config.synchronizationGuardWindowRuns} onChange={v => changeConfig({ synchronizationGuardWindowRuns: Number(v ?? 20) })} /><Space.Addon>{t('production.unit.runs')}</Space.Addon></Space.Compact>
          <label htmlFor="prod-sync-min-evidence">{t('production.ptp.minEvidence')}</label><Space.Compact><InputNumber id="prod-sync-min-evidence" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={1} max={config.synchronizationGuardWindowRuns} value={config.synchronizationGuardMinimumEvidenceRuns} onChange={v => changeConfig({ synchronizationGuardMinimumEvidenceRuns: Number(v ?? 5) })} /><Space.Addon>{t('production.unit.runs')}</Space.Addon></Space.Compact>
          <label htmlFor="prod-sync-check-cycles">{t('production.ptp.checkCycles')}</label><Space.Compact><InputNumber id="prod-sync-check-cycles" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={1} max={10000} value={config.synchronizationGuardCheckEveryCycles} onChange={v => changeConfig({ synchronizationGuardCheckEveryCycles: Number(v ?? 5) })} /><Space.Addon>{t('production.unit.cycles')}</Space.Addon></Space.Compact>
        </Space>
      </div>

      <div>
        <Typography.Text strong style={{ display: 'block', marginBottom: 6 }}>{t('production.sync.sectionThresholds')}</Typography.Text>
        <Space wrap>
          <label htmlFor="prod-sync-max-fail">{t('production.sync.maxFailureRate')}</label><Space.Compact><InputNumber id="prod-sync-max-fail" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={0} max={50} value={config.synchronizationGuardMaximumFailureRate * 100} onChange={v => changeConfig({ synchronizationGuardMaximumFailureRate: Number(v ?? 5) / 100 })} /><Space.Addon>%</Space.Addon></Space.Compact>
          <label htmlFor="prod-sync-max-timeout">{t('production.sync.maxFrameTimeoutRate')}</label><Space.Compact><InputNumber id="prod-sync-max-timeout" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={0} max={50} value={config.synchronizationGuardMaximumFrameTimeoutRate * 100} onChange={v => changeConfig({ synchronizationGuardMaximumFrameTimeoutRate: Number(v ?? 5) / 100 })} /><Space.Addon>%</Space.Addon></Space.Compact>
          <label htmlFor="prod-sync-consec-fail">{t('production.sync.maxConsecutiveFailures')}</label><Space.Compact><InputNumber id="prod-sync-consec-fail" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={1} max={100} value={config.synchronizationGuardMaxConsecutiveFailures} onChange={v => changeConfig({ synchronizationGuardMaxConsecutiveFailures: Number(v ?? 2) })} /><Space.Addon>{t('production.unit.runs')}</Space.Addon></Space.Compact>
          <label htmlFor="prod-sync-consec-skew">{t('production.sync.maxConsecutiveSkew')}</label><Space.Compact><InputNumber id="prod-sync-consec-skew" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={1} max={100} value={config.synchronizationGuardMaxConsecutiveSkewViolations} onChange={v => changeConfig({ synchronizationGuardMaxConsecutiveSkewViolations: Number(v ?? 3) })} /><Space.Addon>{t('production.unit.runs')}</Space.Addon></Space.Compact>
          <label htmlFor="prod-sync-native-loss">{t('production.sync.maxNativeFrameLoss')}</label><Space.Compact><InputNumber id="prod-sync-native-loss" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={0} max={50} step={0.05} value={config.synchronizationGuardMaximumNativeFrameLossRate * 100} onChange={v => changeConfig({ synchronizationGuardMaximumNativeFrameLossRate: Number(v ?? 0.5) / 100 })} /><Space.Addon>%</Space.Addon></Space.Compact>
          <label htmlFor="prod-sync-underruns">{t('production.sync.maxBufferUnderruns')}</label><InputNumber id="prod-sync-underruns" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={0} max={1000000} value={config.synchronizationGuardMaximumBufferUnderruns} onChange={v => changeConfig({ synchronizationGuardMaximumBufferUnderruns: Number(v ?? 0) })} />
          <label htmlFor="prod-sync-resyncs">{t('production.sync.maxResync')}</label><InputNumber id="prod-sync-resyncs" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={0} max={1000000} value={config.synchronizationGuardMaximumResynchronizations} onChange={v => changeConfig({ synchronizationGuardMaximumResynchronizations: Number(v ?? 0) })} />
          <label htmlFor="prod-sync-seq-gap">{t('production.sync.maxSequenceGap')}</label><Space.Compact><InputNumber id="prod-sync-seq-gap" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={0} max={50} step={0.1} value={config.synchronizationGuardMaximumSequenceGapRate * 100} onChange={v => changeConfig({ synchronizationGuardMaximumSequenceGapRate: Number(v ?? 1) / 100 })} /><Space.Addon>%</Space.Addon></Space.Compact>
        </Space>
      </div>

      <div>
        <Typography.Text strong style={{ display: 'block', marginBottom: 6 }}>{t('production.sync.sectionRecovery')}</Typography.Text>
        <Space wrap>
          <label htmlFor="prod-sync-unhealthy-fault">{t('production.sync.unhealthyToFault')}</label><Space.Compact><InputNumber id="prod-sync-unhealthy-fault" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={1} max={100} value={config.synchronizationGuardUnhealthyChecksToFault} onChange={v => changeConfig({ synchronizationGuardUnhealthyChecksToFault: Number(v ?? 2) })} /><Space.Addon>{t('production.unit.runs')}</Space.Addon></Space.Compact>
          <label htmlFor="prod-sync-healthy-recover">{t('production.sync.healthyToRecover')}</label><Space.Compact><InputNumber id="prod-sync-healthy-recover" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={1} max={100} value={config.synchronizationGuardHealthyChecksToRecover} onChange={v => changeConfig({ synchronizationGuardHealthyChecksToRecover: Number(v ?? 3) })} /><Space.Addon>{t('production.unit.runs')}</Space.Addon></Space.Compact>
          <label htmlFor="prod-sync-recover-timeout">{t('production.sync.recoveryTimeout')}</label><Space.Compact><InputNumber id="prod-sync-recover-timeout" disabled={configLocked || !config.synchronizationHealthGuardEnabled} min={1000} max={600000} step={1000} value={config.synchronizationGuardRecoveryTimeoutMs} onChange={v => changeConfig({ synchronizationGuardRecoveryTimeoutMs: Number(v ?? 30000) })} /><Space.Addon>{t('production.unit.ms')}</Space.Addon></Space.Compact>
        </Space>
      </div>
      {saveRow}
    </Space>
  );
}
