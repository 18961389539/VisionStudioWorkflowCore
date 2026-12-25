import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import AlgorithmGovernancePanel from '../components/AlgorithmGovernancePanel';
import { I18nProvider } from '../i18n/provider';

const apiJsonMock = vi.fn();
const apiTextMock = vi.fn();

if (typeof globalThis.ResizeObserver === 'undefined') {
  globalThis.ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
}

vi.mock('../services/apiClient', () => ({
  apiJson: (...args: unknown[]) => apiJsonMock(...args),
  apiText: (...args: unknown[]) => apiTextMock(...args),
}));

describe('AlgorithmGovernancePanel AI assistive views', () => {
  afterEach(() => {
    cleanup();
  });

  beforeEach(() => {
    apiJsonMock.mockReset();
    apiTextMock.mockReset();

    apiJsonMock.mockImplementation(async (url: string, init?: RequestInit) => {
      if (url.startsWith('/api/defect/thresholds/audits')) return [];
      if (url.startsWith('/api/defect/thresholds')) return [];
      if (url.startsWith('/api/defect/reviews')) {
        return [
          {
            id: 'rev-1',
            sampleRef: 'IMG-001',
            datasetName: 'battery-weld',
            confidence: 0.51,
            predictedLabel: 'Scratch',
            reviewStatus: 'Pending',
            fedBackToDataset: false,
            createdAt: '2026-12-25T00:00:00Z',
          },
        ];
      }
      if (url.startsWith('/api/ocr/templates')) return [];
      if (url.startsWith('/api/model-packages/versions')) {
        return [
          {
            id: 'model-v1',
            packageId: 'pkg-defect',
            modelName: 'WeldDetector',
            version: '1.0.0',
            expectedSha256: 'aaa111',
            actualSha256: 'aaa111',
            isActive: true,
            isTampered: false,
            author: 'engineer',
            createdAt: '2026-12-24T00:00:00Z',
          },
          {
            id: 'model-v2',
            packageId: 'pkg-defect',
            modelName: 'WeldDetector',
            version: '2.0.0',
            expectedSha256: 'bbb222',
            actualSha256: 'bbb222',
            isActive: false,
            isTampered: false,
            author: 'engineer',
            createdAt: '2026-12-25T00:00:00Z',
          },
        ];
      }
      if (url.startsWith('/api/onnx/shadow-comparisons')) return [];
      if (url.startsWith('/api/metrology/studies')) return [];

      if (url === '/api/ai/defect/review-prioritize' && init?.method === 'POST') {
        return {
          evaluationId: 'gov-def-001',
          totalPendingCount: 3,
          items: [
            {
              reviewId: 'rev-1',
              sampleRef: 'IMG-001',
              imagePath: null,
              datasetName: 'battery-weld',
              confidence: 0.51,
              predictedLabel: 'Scratch',
              priorityScore: 0.94,
              priorityReason: '置信度接近阈值边界 (0.51)，同数据集 Scratch 疑似误判聚集',
              createdAt: '2026-12-25T00:00:00Z',
            },
          ],
          clusters: [
            {
              datasetName: 'battery-weld',
              predictedLabel: 'Scratch',
              pendingCount: 3,
              borderlineCount: 2,
              averageConfidence: 0.52,
              maxPriorityScore: 0.94,
            },
          ],
          clusterSummary: 'battery-weld 数据集 Scratch 类别存在 3 条待复核（2 条边界样本）',
          narrative: '建议优先复核 battery-weld / Scratch 边界样本 IMG-001。',
          providerId: 'local-rules',
          modelVersion: 'governance-defect-v1',
          aiUsed: false,
          auditTraceId: 'ai-gov-001',
          createdAt: '2026-12-25T00:00:00Z',
        };
      }

      if (url === '/api/ai/models/shadow-evaluate' && init?.method === 'POST') {
        return {
          evaluationId: 'gov-shd-001',
          primaryModelId: 'model-v1',
          shadowModelId: 'model-v2',
          primaryModelName: 'WeldDetector',
          primaryModelVersion: '1.0.0',
          shadowModelName: 'WeldDetector',
          shadowModelVersion: '2.0.0',
          shadowIsTampered: false,
          sampleCount: 120,
          agreedCount: 110,
          disagreedCount: 10,
          agreementRate: 0.9167,
          meanConfidenceDelta: -0.032,
          meanAbsoluteConfidenceDelta: 0.085,
          primaryMeanLatencyMs: 18.4,
          shadowMeanLatencyMs: 24.6,
          meanLatencyDeltaMs: 6.2,
          primaryP95LatencyMs: 25.0,
          shadowP95LatencyMs: 37.5,
          p95LatencyDeltaMs: 12.5,
          riskLevel: 'Medium',
          recommendedAction: 'HoldAndCollectSamples',
          riskReasons: ['预测一致率未达到灰度放量标准（91.7% < 95.0%）', 'P95 延迟有所上升（+12.5ms > 10.0ms）'],
          report: '模型 WeldDetector v2.0.0 影子评估：一致率 91.7%，建议继续补采样本后再灰度。',
          providerId: 'local-rules',
          modelVersion: 'governance-shadow-v1',
          aiUsed: false,
          auditTraceId: 'ai-gov-002',
          createdAt: '2026-12-25T00:00:00Z',
        };
      }

      return {};
    });
  });

  it('prioritizes defect reviews in read-only mode without auto-deciding', async () => {
    render(
      <I18nProvider>
        <AlgorithmGovernancePanel open onClose={vi.fn()} />
      </I18nProvider>
    );

    const reviewTab = await screen.findByText('误报复核回流');
    fireEvent.click(reviewTab);

    const aiBtn = await screen.findByTestId('ai-defect-prioritize-btn');
    fireEvent.click(aiBtn);

    await waitFor(() => {
      expect(screen.getByTestId('ai-defect-prioritize-result')).toBeTruthy();
      expect(screen.getByText('battery-weld 数据集 Scratch 类别存在 3 条待复核（2 条边界样本）')).toBeTruthy();
      expect(screen.getByText('置信度接近阈值边界 (0.51)，同数据集 Scratch 疑似误判聚集')).toBeTruthy();
    });

    const decideCalls = apiJsonMock.mock.calls.filter(([url]) => String(url).includes('/decide'));
    expect(decideCalls).toHaveLength(0);
  });

  it('evaluates ONNX shadow model rollout risk in read-only mode without auto-activating', async () => {
    render(
      <I18nProvider>
        <AlgorithmGovernancePanel open onClose={vi.fn()} />
      </I18nProvider>
    );

    const onnxTab = await screen.findByText('ONNX 模型回滚与影子对比');
    fireEvent.click(onnxTab);

    const evalBtn = await screen.findByTestId('ai-shadow-evaluate-btn');
    await waitFor(() => {
      expect(evalBtn.hasAttribute('disabled')).toBe(false);
    });
    fireEvent.click(evalBtn);

    await waitFor(() => {
      expect(screen.getByTestId('ai-shadow-evaluate-result')).toBeTruthy();
      expect(screen.getByText('91.7% (110/120)')).toBeTruthy();
      expect(screen.getByTestId('ai-shadow-risk-level').textContent).toContain('Medium');
      expect(screen.getByTestId('ai-shadow-recommended-action').textContent).toContain('HoldAndCollectSamples');
      expect(screen.getByTestId('ai-shadow-report-text').textContent).toContain('建议继续补采样本后再灰度');
    });

    const shadowCalls = apiJsonMock.mock.calls.filter(([url]) => url === '/api/ai/models/shadow-evaluate');
    expect(shadowCalls).toHaveLength(1);
    const body = JSON.parse(String((shadowCalls[0][1] as RequestInit).body));
    expect(body.primaryModelId).toBe('model-v1');
    expect(body.shadowModelId).toBe('model-v2');

    const rollbackCalls = apiJsonMock.mock.calls.filter(([url]) => String(url).includes('/rollback'));
    expect(rollbackCalls).toHaveLength(0);
  });
});
