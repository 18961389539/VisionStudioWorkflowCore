import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it, vi, beforeEach } from 'vitest';
import OpticalTuningWorkspace from '../components/OpticalTuningWorkspace';
import { I18nProvider } from '../i18n/provider';

const apiJsonMock = vi.fn();

vi.mock('../services/apiClient', () => ({
  apiJson: (...args: unknown[]) => apiJsonMock(...args),
}));

describe('OpticalTuningWorkspace', () => {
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
});
