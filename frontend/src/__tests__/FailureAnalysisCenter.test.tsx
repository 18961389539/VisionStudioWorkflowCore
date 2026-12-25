import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import FailureAnalysisCenter from '../components/FailureAnalysisCenter';
import { I18nProvider } from '../i18n/provider';

const apiJsonMock = vi.fn();

vi.mock('../services/apiClient', () => ({
  apiJson: (...args: unknown[]) => apiJsonMock(...args),
}));

describe('FailureAnalysisCenter', () => {
  afterEach(() => cleanup());
  beforeEach(() => {
    apiJsonMock.mockReset();
    apiJsonMock.mockImplementation(async (url: string, init?: RequestInit) => {
      if (url === '/api/failure-analysis') {
        return [
          {
            jobId: 'job-1',
            jobVersion: 3,
            status: 'AwaitingIndependentValidation',
            createdAt: '2026-12-23T00:00:00Z',
            report: {
              analysisId: 'fa-1',
              runId: 'run-100',
              direction: 'NG_TO_OK',
              firstFailingNode: { nodeId: 'n2', nodeType: 'defect.scratch', nodeName: '划痕检测', executionSequence: 2, reason: '边界误检' },
              suspectParameter: { nodeId: 'n2', parameterName: 'minLength', currentValue: 12, suggestedValue: 16, unit: 'px', explanation: 'minLength 12 -> 16 px' },
              thresholdProximity: { isNearThreshold: true, summary: '接近阈值边界' },
              alignmentShift: { hasShift: false, summary: '定位稳定' },
              brightnessAnomaly: { hasAnomaly: false, summary: '亮度正常' },
              newNormalAppearance: { likelyNewNormalAppearance: false, recentSimilarOverrides: 1, summary: '暂不符合' },
              missesRisk: { riskLevel: 'Low', estimatedIntroducedMisses: 0, summary: '低风险' },
              recommendation: {
                suspectNodeId: 'n2',
                suspectNodeName: '划痕检测',
                parameterName: 'minLength',
                currentValue: 12,
                suggestedValue: 16,
                unit: 'px',
                historicalFalsePositives: 36,
                projectedFalsePositives: null,
                introducedFalseNegatives: null,
                validationSampleCount: null,
                independentValidationRequired: true,
                independentValidationPassed: false,
                candidateRecipeEligible: false,
              },
              analyzedAt: '2026-12-23T00:00:00Z',
            },
          },
        ];
      }
      if (url === '/api/validation/datasets') return [{ id: 'ds-1', name: 'Independent Val Set' }];
      if (url === '/api/validation/datasets/ds-1/runs') return [{ runId: 'val-run-1', status: 'Completed' }];
      if (url === '/api/failure-analysis/fa-1/verify-dataset' && init?.method === 'POST') {
        return {
          jobId: 'job-1',
          jobVersion: 3,
          datasetId: 'ds-1',
          status: 'VerifiedEligibleForCandidate',
          createdAt: '2026-12-23T00:00:00Z',
          report: {
            analysisId: 'fa-1',
            runId: 'run-100',
            direction: 'NG_TO_OK',
            firstFailingNode: { nodeId: 'n2', nodeType: 'defect.scratch', nodeName: '划痕检测', executionSequence: 2, reason: '边界误检' },
            suspectParameter: { nodeId: 'n2', parameterName: 'minLength', currentValue: 12, suggestedValue: 16, unit: 'px', explanation: 'minLength 12 -> 16 px' },
            thresholdProximity: { isNearThreshold: true, summary: '接近阈值边界' },
            alignmentShift: { hasShift: false, summary: '定位稳定' },
            brightnessAnomaly: { hasAnomaly: false, summary: '亮度正常' },
            newNormalAppearance: { likelyNewNormalAppearance: false, recentSimilarOverrides: 1, summary: '暂不符合' },
            missesRisk: { riskLevel: 'Low', estimatedIntroducedMisses: 0, summary: '低风险' },
            recommendation: {
              suspectNodeId: 'n2',
              suspectNodeName: '划痕检测',
              parameterName: 'minLength',
              currentValue: 12,
              suggestedValue: 16,
              unit: 'px',
              historicalFalsePositives: 36,
              projectedFalsePositives: 5,
              introducedFalseNegatives: 0,
              validationSampleCount: 5000,
              independentValidationRequired: true,
              independentValidationPassed: true,
              validationRunId: 'val-run-1',
              candidateRecipeEligible: true,
            },
            analyzedAt: '2026-12-23T00:00:00Z',
          },
        };
      }
      return {};
    });
  });

  it('blocks candidate promotion until independent dataset validation passes', async () => {
    render(
      <I18nProvider>
        <FailureAnalysisCenter open embedded />
      </I18nProvider>
    );

    const promoteBtn = (await screen.findByTestId('promote-candidate-btn')) as HTMLButtonElement;
    expect(promoteBtn.disabled).toBe(true);

    const verifyBtn = await screen.findByTestId('verify-dataset-btn');
    fireEvent.click(verifyBtn);

    await waitFor(() => expect(promoteBtn.disabled).toBe(false));
    expect(screen.getByText('5,000 张')).toBeTruthy();
  });

  it('shows load error with retry, filters cases by search, and renders preview image', async () => {
    let fail = true;
    apiJsonMock.mockImplementation(async (url: string) => {
      if (url === '/api/failure-analysis') {
        if (fail) throw new Error('Network down');
        return [
          {
            jobId: 'job-1',
            jobVersion: 3,
            status: 'Promoted',
            promotedJobVersion: 4,
            createdAt: '2026-12-23T00:00:00Z',
            report: {
              analysisId: 'fa-1',
              runId: 'run-100',
              direction: 'NG_TO_OK',
              firstFailingNode: { nodeId: 'n2', nodeType: 'defect.scratch', nodeName: '划痕检测', executionSequence: 2, reason: '边界误检' },
              thresholdProximity: { isNearThreshold: true, summary: '接近阈值边界' },
              alignmentShift: { hasShift: false, summary: '定位稳定' },
              brightnessAnomaly: { hasAnomaly: false, summary: '亮度正常' },
              newNormalAppearance: { likelyNewNormalAppearance: false, recentSimilarOverrides: 1, summary: '暂不符合' },
              missesRisk: { riskLevel: 'Low', estimatedIntroducedMisses: 0, summary: '低风险' },
              analyzedAt: '2026-12-23T00:00:00Z',
            },
          },
        ];
      }
      if (url === '/api/validation/datasets') return [{ id: 'ds-1', name: 'Independent Val Set' }];
      if (url === '/api/validation/datasets/ds-1/runs') return [];
      return [];
    });

    render(
      <I18nProvider>
        <FailureAnalysisCenter open embedded />
      </I18nProvider>
    );

    expect(await screen.findByText('失败分析记录加载失败')).toBeTruthy();
    expect(screen.getByText('Network down')).toBeTruthy();

    fail = false;
    fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
    expect(await screen.findByText('v4')).toBeTruthy();

    const preview = document.querySelector('img[alt="run-100"]') as HTMLImageElement;
    expect(preview).not.toBeNull();
    expect(preview.getAttribute('src')).toContain('/api/traces/run-100/preview');

    fireEvent.change(screen.getByPlaceholderText('搜索 Run / 节点'), { target: { value: 'nonexistent' } });
    expect(screen.queryByText('v4')).toBeNull();
  });
});
