import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi, beforeEach } from 'vitest';
import OpticalTuningWorkspace from '../components/OpticalTuningWorkspace';
import { I18nProvider } from '../i18n/provider';

const apiJsonMock = vi.fn();

vi.mock('../services/apiClient', () => ({
  apiJson: (...args: unknown[]) => apiJsonMock(...args),
}));

describe('OpticalTuningWorkspace', () => {
  afterEach(cleanup);

  beforeEach(() => {
    apiJsonMock.mockReset();
    apiJsonMock.mockImplementation(async (url: string, init?: RequestInit) => {
      if (url === '/api/cameras') return [{ id: 'cam-1', name: 'Cam 1' }];
      if (url === '/api/lights') return [{ id: 'light-sim-1', name: 'Sim Light' }];
      if (url === '/api/optical/actuators') {
        return {
          focus: [{ id: 'focus-sim-1', name: 'Sim Focus', motorized: true }],
          polarizers: [{ id: 'polarizer-sim-1', name: 'Sim Polarizer', motorized: true }],
        };
      }
      if (url === '/api/optical-tuning/sessions' && init?.method === 'POST') {
        return {
          sessionId: 'sess-12345678',
          actor: 'engineer',
          authorizedDebugMode: true,
          cameraId: 'cam-1',
          lightControllerId: 'light-sim-1',
          focusMotorized: true,
          polarizerMotorized: true,
          baseline: { cameraSettings: { exposureUs: 5000, gainDb: 0 }, lightChannels: [] },
          current: { exposureUs: 5000, gainDb: 0, lightChannels: [] },
          history: [],
          baselineRestored: false,
          status: 'Authorized',
        };
      }
      if (url === '/api/optical-tuning/sessions/sess-12345678/auto-optimize') {
        return {
          trialsExecuted: 3,
          pausedForManualConfirmation: false,
          session: {
            sessionId: 'sess-12345678',
            actor: 'engineer',
            authorizedDebugMode: true,
            cameraId: 'cam-1',
            lightControllerId: 'light-sim-1',
            focusMotorized: true,
            polarizerMotorized: true,
            baseline: { cameraSettings: { exposureUs: 5000, gainDb: 0 }, lightChannels: [] },
            current: { exposureUs: 8000, gainDb: 2, lightChannels: [] },
            bestTrial: {
              trialIndex: 2,
              stage: 'Exposure',
              config: { exposureUs: 8000, gainDb: 2, lightChannels: [] },
              evaluation: {
                metrics: { meanGray: 128, p02Gray: 30, p98Gray: 220, effectiveGrayRange: 190, dynamicRangeUtilization: 0.75, noiseSigma: 1.5, saturationRatio: 0.005, glareRatio: 0.01, edgeSnr: 14.2, sharpness: 1200, defectContrast: 0.35, cycleTimeMs: 42 },
                defectRecall: 0.95,
                falsePositiveRate: 0.03,
                usedProxyMetrics: true,
                compositeScore: 0.89,
                passesConstraints: true,
                summary: 'ok',
              },
              isBest: true,
              requiresManualAction: false,
            },
            history: [],
            baselineRestored: false,
            status: 'Authorized',
          },
        };
      }
      if (url === '/api/optical-tuning/sessions/sess-12345678/restore-baseline') {
        return {
          sessionId: 'sess-12345678',
          actor: 'engineer',
          authorizedDebugMode: true,
          cameraId: 'cam-1',
          baseline: { cameraSettings: { exposureUs: 5000, gainDb: 0 }, lightChannels: [] },
          current: { exposureUs: 5000, gainDb: 0, lightChannels: [] },
          history: [],
          baselineRestored: true,
          status: 'BaselineRestored',
        };
      }
      return {};
    });
  });

  it('enters authorized debug mode, runs auto-optimization, and restores baseline', async () => {
    render(
      <I18nProvider>
        <OpticalTuningWorkspace open embedded />
      </I18nProvider>
    );

    const enterBtn = await screen.findByTestId('enter-debug-btn');
    fireEvent.click(enterBtn);

    const optimizeBtn = await screen.findByTestId('run-optical-optimize-btn');
    await waitFor(() => expect((optimizeBtn as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(optimizeBtn);

    await screen.findByText(/8000\s*us/);
    fireEvent.click(screen.getByTestId('restore-baseline-btn'));

    await waitFor(() => {
      expect(apiJsonMock).toHaveBeenCalledWith(
        '/api/optical-tuning/sessions/sess-12345678/restore-baseline',
        expect.objectContaining({ method: 'POST' })
      );
    });
  });

  it('pauses for manual confirmation and submits exactly one confirm request', async () => {
    const pausedSession = {
      sessionId: 'sess-12345678',
      actor: 'engineer',
      authorizedDebugMode: true,
      cameraId: 'cam-1',
      lightControllerId: 'light-sim-1',
      focusMotorized: false,
      polarizerMotorized: true,
      baseline: { cameraSettings: { exposureUs: 5000, gainDb: 0 }, lightChannels: [] },
      current: { exposureUs: 5000, gainDb: 0, lightChannels: [] },
      pendingConfig: { exposureUs: 5000, gainDb: 0, lightChannels: [], focusPositionMm: 30 },
      pendingManualPrompt: '请手动将镜头对焦位置调节至 30.00 mm 后确认继续。',
      history: [],
      baselineRestored: false,
      status: 'AwaitingManualConfirmation',
    };
    const confirmedSession = {
      ...pausedSession,
      pendingConfig: null,
      pendingManualPrompt: null,
      status: 'Authorized',
      history: [
        {
          trialIndex: 1,
          stage: 'Focus',
          config: { exposureUs: 5000, gainDb: 0, lightChannels: [], focusPositionMm: 30 },
          evaluation: {
            metrics: { meanGray: 128, p02Gray: 30, p98Gray: 220, effectiveGrayRange: 190, dynamicRangeUtilization: 0.75, noiseSigma: 1.5, saturationRatio: 0.005, glareRatio: 0.01, edgeSnr: 14.2, sharpness: 1200, defectContrast: 0.35, cycleTimeMs: 42 },
            defectRecall: 0.95,
            falsePositiveRate: 0.03,
            usedProxyMetrics: true,
            compositeScore: 0.89,
            passesConstraints: true,
            summary: 'ok',
          },
          isBest: true,
          requiresManualAction: false,
        },
      ],
    };
    apiJsonMock.mockImplementation(async (url: string, init?: RequestInit) => {
      if (url === '/api/cameras') return [{ id: 'cam-1', name: 'Cam 1' }];
      if (url === '/api/lights') return [{ id: 'light-sim-1', name: 'Sim Light' }];
      if (url === '/api/optical/actuators') {
        return {
          focus: [{ id: 'focus-sim-1', name: 'Sim Focus', motorized: false }],
          polarizers: [{ id: 'polarizer-sim-1', name: 'Sim Polarizer', motorized: true }],
        };
      }
      if (url === '/api/optical-tuning/sessions' && init?.method === 'POST') return pausedSession;
      if (url === '/api/optical-tuning/sessions/sess-12345678/auto-optimize') {
        return {
          trialsExecuted: 1,
          pausedForManualConfirmation: true,
          manualPrompt: pausedSession.pendingManualPrompt,
          session: pausedSession,
        };
      }
      if (url === '/api/optical-tuning/sessions/sess-12345678/confirm-manual' && init?.method === 'POST') {
        return confirmedSession;
      }
      return {};
    });

    render(
      <I18nProvider>
        <OpticalTuningWorkspace open embedded />
      </I18nProvider>
    );

    fireEvent.click(await screen.findByTestId('enter-debug-btn'));
    const optimizeBtn = await screen.findByTestId('run-optical-optimize-btn');
    await waitFor(() => expect((optimizeBtn as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(optimizeBtn);

    const confirmBtn = await screen.findByTestId('confirm-manual-btn');
    expect(screen.getByText(/30\.00 mm/)).toBeTruthy();
    await waitFor(() => expect((confirmBtn as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(confirmBtn);

    await waitFor(() => {
      const calls = apiJsonMock.mock.calls.filter(
        ([url]) => url === '/api/optical-tuning/sessions/sess-12345678/confirm-manual'
      );
      expect(calls).toHaveLength(1);
    });
    expect(await screen.findByText(/共 1 条/)).toBeTruthy();
    await waitFor(() => expect(screen.queryByTestId('confirm-manual-btn')).toBeNull());
  });

  it('does not show restored success when baseline restore is not verified', async () => {
    apiJsonMock.mockImplementation(async (url: string, init?: RequestInit) => {
      if (url === '/api/cameras') return [{ id: 'cam-1', name: 'Cam 1' }];
      if (url === '/api/lights') return [{ id: 'light-sim-1', name: 'Sim Light' }];
      if (url === '/api/optical/actuators') {
        return {
          focus: [{ id: 'focus-sim-1', name: 'Sim Focus', motorized: true }],
          polarizers: [{ id: 'polarizer-sim-1', name: 'Sim Polarizer', motorized: true }],
        };
      }
      if (url === '/api/optical-tuning/sessions' && init?.method === 'POST') {
        return {
          sessionId: 'sess-12345678',
          actor: 'engineer',
          authorizedDebugMode: true,
          cameraId: 'cam-1',
          lightControllerId: 'light-sim-1',
          focusMotorized: true,
          polarizerMotorized: true,
          baseline: { cameraSettings: { exposureUs: 5000, gainDb: 0 }, lightChannels: [] },
          current: { exposureUs: 5000, gainDb: 0, lightChannels: [] },
          history: [],
          baselineRestored: false,
          status: 'Authorized',
        };
      }
      if (url === '/api/optical-tuning/sessions/sess-12345678/restore-baseline' && init?.method === 'POST') {
        return {
          sessionId: 'sess-12345678',
          actor: 'engineer',
          authorizedDebugMode: true,
          cameraId: 'cam-1',
          baseline: { cameraSettings: { exposureUs: 5000, gainDb: 0 }, lightChannels: [] },
          current: { exposureUs: 5000, gainDb: 0, lightChannels: [] },
          history: [],
          baselineRestored: false,
          status: 'BaselineRestoreFailed',
          lastError: 'Optical baseline restore verification failed: focus readback mismatch',
        };
      }
      return {};
    });

    render(
      <I18nProvider>
        <OpticalTuningWorkspace open embedded />
      </I18nProvider>
    );

    fireEvent.click(await screen.findByTestId('enter-debug-btn'));
    const restoreBtn = await screen.findByTestId('restore-baseline-btn');
    await waitFor(() => expect((restoreBtn as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(restoreBtn);

    expect(await screen.findByText(/focus readback mismatch/)).toBeTruthy();
    expect(screen.queryByText(/已恢复进入调试模式前的原始硬件配置/)).toBeNull();
  });

  it('requests AI initial recommendation, displays matched cases, and fills search bounds without issuing hardware commands', async () => {
    apiJsonMock.mockImplementation(async (url: string, init?: RequestInit) => {
      if (url === '/api/cameras') return [{ id: 'cam-1', name: 'Cam 1' }];
      if (url === '/api/lights') return [{ id: 'light-sim-1', name: 'Sim Light' }];
      if (url === '/api/optical/actuators') {
        return {
          focus: [{ id: 'focus-sim-1', name: 'Sim Focus', motorized: true }],
          polarizers: [{ id: 'polarizer-sim-1', name: 'Sim Polarizer', motorized: true }],
        };
      }
      if (url === '/api/ai/optical/recommend' && init?.method === 'POST') {
        return {
          recommendedConfig: {
            exposureUs: 1200,
            gainDb: 1.5,
            lightChannels: [
              { channel: 1, enabled: true, intensity: 45, strobeDurationUs: 0, triggerSource: 'Software' },
              { channel: 2, enabled: true, intensity: 70, strobeDurationUs: 0, triggerSource: 'Software' },
            ],
            polarizerMode: 'Crossed',
            polarizerAngleDeg: 90,
          },
          autoTuneRequest: {
            optimizeExposure: true,
            optimizeGain: true,
            optimizeLightIntensity: true,
            optimizeLightCombination: true,
            optimizeFocus: true,
            optimizeMultiExposure: false,
            optimizePolarization: true,
            minExposureUs: 300,
            maxExposureUs: 4500,
            minGainDb: 0,
            maxGainDb: 6,
            minFocusMm: 12,
            maxFocusMm: 36,
            focusSteps: 7,
            weights: {
              defectRecallWeight: 0.4,
              falsePositivePenaltyWeight: 0.2,
              saturationPenaltyWeight: 0.2,
              edgeSnrWeight: 0.1,
              cycleTimePenaltyWeight: 0.1,
              maxCycleTimeMs: 180,
            },
          },
          matchedCases: [
            {
              caseId: 'case-metal-01',
              title: '铝合金镜面划痕偏振抑反光案例',
              similarityScore: 0.92,
              resolutionSummary: '采用低曝光与正交偏振组合，饱和比例降至 0.8%。',
              matchedReasons: ['金属高反光', '划痕检测'],
            },
          ],
          summary: '已基于高反光金属特征生成低曝光+正交偏振初始推荐。',
          narrative: '建议缩短曝光上限至 4500us 并启用偏振优化以抑制镜面高光。',
          providerId: 'local-rule',
          modelVersion: 'rule-v1',
          aiUsed: false,
          auditTraceId: 'ai-opt-rec-123',
          createdAt: '2026-12-25T07:00:00Z',
        };
      }
      return {};
    });

    render(
      <I18nProvider>
        <OpticalTuningWorkspace open embedded />
      </I18nProvider>
    );

    fireEvent.change(await screen.findByTestId('ai-scene-input'), {
      target: { value: '铝合金外壳表面划痕检测' },
    });
    fireEvent.change(screen.getByTestId('ai-material-input'), {
      target: { value: '铝合金' },
    });
    fireEvent.change(screen.getByTestId('ai-reflection-input'), {
      target: { value: '高反光' },
    });
    fireEvent.click(screen.getByTestId('ai-recommend-btn'));

    await screen.findByTestId('ai-recommend-result');
    expect(screen.getByText(/已基于高反光金属特征生成低曝光\+正交偏振初始推荐/)).toBeTruthy();
    expect(screen.getByText(/铝合金镜面划痕偏振抑反光案例/)).toBeTruthy();
    expect(screen.getByText(/1200 us/)).toBeTruthy();

    fireEvent.click(screen.getByTestId('ai-apply-bounds-btn'));

    await waitFor(() => {
      const minExpInput = screen.getByTestId('min-exposure-input') as HTMLInputElement;
      const maxExpInput = screen.getByTestId('max-exposure-input') as HTMLInputElement;
      expect(minExpInput.value).toBe('300');
      expect(maxExpInput.value).toBe('4500');
    });

    // Must never trigger hardware session creation or auto-optimize
    const hardwareMutationCalls = apiJsonMock.mock.calls.filter(
      ([url]) => url === '/api/optical-tuning/sessions' || String(url).includes('/auto-optimize')
    );
    expect(hardwareMutationCalls).toHaveLength(0);
  });

  it('diagnoses active optical tuning session and renders bottlenecks and next steps', async () => {
    apiJsonMock.mockImplementation(async (url: string, init?: RequestInit) => {
      if (url === '/api/cameras') return [{ id: 'cam-1', name: 'Cam 1' }];
      if (url === '/api/lights') return [{ id: 'light-sim-1', name: 'Sim Light' }];
      if (url === '/api/optical/actuators') {
        return {
          focus: [{ id: 'focus-sim-1', name: 'Sim Focus', motorized: true }],
          polarizers: [{ id: 'polarizer-sim-1', name: 'Sim Polarizer', motorized: true }],
        };
      }
      if (url === '/api/optical-tuning/sessions' && init?.method === 'POST') {
        return {
          sessionId: 'sess-12345678',
          actor: 'engineer',
          authorizedDebugMode: true,
          cameraId: 'cam-1',
          lightControllerId: 'light-sim-1',
          focusMotorized: true,
          polarizerMotorized: true,
          baseline: { cameraSettings: { exposureUs: 5000, gainDb: 0 }, lightChannels: [] },
          current: { exposureUs: 5000, gainDb: 0, lightChannels: [] },
          history: [],
          baselineRestored: false,
          status: 'Authorized',
        };
      }
      if (url === '/api/ai/optical/sessions/sess-12345678/diagnose' && init?.method === 'POST') {
        return {
          sessionId: 'sess-12345678',
          sessionStatus: 'Authorized',
          totalTrials: 4,
          bottlenecks: [
            {
              category: 'Glare',
              severity: 'High',
              title: '局部高光反光过强',
              detail: 'glareRatio 达到 0.14，建议启用正交偏振或降低正面光亮度。',
            },
            {
              category: 'Overexposure',
              severity: 'Medium',
              title: '存在过曝区域',
              detail: 'saturationRatio 超出 3% 约束阈值。',
            },
          ],
          recommendedNextSteps: [
            '降低主光源通道强度并提高侧向暗场照明比例',
            '将最大曝光上限收紧至 4000 us 后重新优化',
          ],
          hardwareCommandIssued: false,
          summary: '检测到 2 项光学瓶颈（反光/过曝）。',
          narrative: '当前试跑主要受限于镜面高光导致的过曝，建议调整偏振角并降低曝光上限。',
          providerId: 'local-rule',
          modelVersion: 'rule-v1',
          aiUsed: false,
          auditTraceId: 'ai-opt-diag-456',
          createdAt: '2026-12-25T07:05:00Z',
        };
      }
      return {};
    });

    render(
      <I18nProvider>
        <OpticalTuningWorkspace open embedded />
      </I18nProvider>
    );

    // Diagnose card is only shown when a session is active
    expect(screen.queryByTestId('ai-diagnose-btn')).toBeNull();

    fireEvent.click(await screen.findByTestId('enter-debug-btn'));
    const diagnoseBtn = await screen.findByTestId('ai-diagnose-btn');
    fireEvent.click(diagnoseBtn);

    await screen.findByTestId('ai-diagnose-result');
    expect(screen.getByText(/局部高光反光过强/)).toBeTruthy();
    expect(screen.getByText(/存在过曝区域/)).toBeTruthy();
    expect(screen.getByText(/降低主光源通道强度并提高侧向暗场照明比例/)).toBeTruthy();
  });
});
