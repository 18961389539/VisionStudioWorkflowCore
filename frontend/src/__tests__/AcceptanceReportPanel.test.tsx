import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import AcceptanceReportPanel from '../components/AcceptanceReportPanel';
import { I18nProvider } from '../i18n/provider';

const apiJsonMock = vi.fn();

vi.mock('../services/apiClient', () => ({
  apiJson: (...args: unknown[]) => apiJsonMock(...args),
}));

describe('AcceptanceReportPanel', () => {
  beforeEach(() => {
    apiJsonMock.mockReset();
    apiJsonMock.mockImplementation(async (url: string, init?: RequestInit) => {
      if (url === '/api/jobs') return [{ id: 'job-1', name: 'Job 1' }];
      if (url === '/api/jobs/job-1') {
        return {
          id: 'job-1',
          name: 'Job 1',
          latestVersion: 2,
          publishedVersion: 1,
          versions: [
            { version: 2, published: false },
            { version: 1, published: true },
          ],
        };
      }
      if (url === '/api/validation/datasets') return [{ id: 'ds-1', name: 'Val Set 1' }];
      if (url === '/api/validation/datasets/ds-1/runs') return [{ runId: 'vr-1', status: 'Completed' }];
      if (url === '/api/acceptance-reports') return [];
      if (url === '/api/metrology/studies') {
        return [{ id: 'study-1', name: 'GRR Study', status: 'Completed', qualityGrade: 'Pass' }];
      }
      if (url === '/api/acceptance-reports/generate' && init?.method === 'POST') {
        return {
          project: {
            reportId: 'FAT-20261223-ABC123',
            projectName: '锂电池顶盖焊缝缺陷检测',
            customerName: '客户制造中心',
            equipmentCode: 'VS-AOI-001',
            stationId: 'Station-1',
            lineName: 'Line-1',
            preparedBy: 'engineer',
            generatedAt: '2026-12-23T00:00:00Z',
          },
          hardware: { cameras: [], lights: [], optics: {} },
          versions: { softwareVersion: '0.63.0', jobId: 'job-1', recipeVersion: 3 },
          qualityRates: {
            totalValidated: 5000,
            falsePositiveCount: 5,
            falsePositiveRate: 0.001,
            falseNegativeCount: 0,
            falseNegativeRate: null,
            detectionAccuracy: 0.999,
            confusionMatrix: {
              expectedOkTotal: 4000,
              expectedNgTotal: 0,
              unlabeledTotal: 12,
              trueOk: 3995,
              trueNg: 0,
              falseOk: 0,
              falseNg: 5,
              review: 900,
              error: 3,
              unknown: 2,
              automaticCoverage: 0.8,
              judgedAccuracy: 0.9987,
            },
          },
          repeatability: {
            studyId: 'study-1',
            studyName: 'GRR Study',
            qualityGrade: 'Pass',
            accuracyClaim: 'Assessed',
            unit: 'mm',
            status: 'Completed',
            required: true,
            matched: true,
            valid: true,
            issue: '示例提示',
          },
          takt: { sampleCount: 500, p50Ms: 42, p95Ms: 65, p99Ms: 78, targetTaktMs: 500, meetsTakt: true },
          stability: { totalRuns: 500, successRuns: 500, faultedRuns: 0, uptimePercent: 100, longestSuccessStreak: 500, droppedFrames: 0 },
          failureSamples: [],
          signOff: { conclusion: 'PASS', summary: '各项指标均满足客户验收标准', conditions: [], customerRepresentative: '张三', supplierRepresentative: '李四', acceptanceDate: '2026-12-23' },
          evidence: {
            stationId: 'Station-1',
            traceSource: 'ProductionRuntime',
            traceCount: 500,
            jobId: 'job-1',
            recipeVersion: 1,
            workflowHash: 'wf-hash',
            dependencyManifestHash: 'dep-hash',
            datasetId: 'ds-1',
            validationRunId: 'vr-1',
            metrologyStudyId: 'study-1',
            metrologyRequired: true,
            metrologyMatched: true,
            issues: ['验证运行仅完成部分样本。'],
            blockers: [],
          },
        };
      }
      return {};
    });
  });

  it('generates customer acceptance report and renders Excel/PDF export links', async () => {
    render(
      <I18nProvider>
        <AcceptanceReportPanel open embedded />
      </I18nProvider>
    );

    const genBtn = await screen.findByTestId('generate-acceptance-btn');
    await screen.findByText(/v1/);
    fireEvent.click(genBtn);

    const excelBtn = await screen.findByTestId('export-excel-btn');
    const pdfBtn = await screen.findByTestId('export-pdf-btn');
    await waitFor(() => {
      expect(excelBtn.getAttribute('href')).toBe('/api/acceptance-reports/FAT-20261223-ABC123/export/excel');
      expect(pdfBtn.getAttribute('href')).toBe('/api/acceptance-reports/FAT-20261223-ABC123/export/pdf');
    });
    expect(screen.getByText('PASS')).toBeTruthy();
    expect(screen.getByText('自动判定覆盖率')).toBeTruthy();
    expect(screen.getByText('80.00%')).toBeTruthy();
    expect(screen.getAllByText('无样本').length).toBeGreaterThan(0);
    expect(screen.getByText(/验证运行仅完成部分样本/)).toBeTruthy();
    expect(screen.getByText('示例提示')).toBeTruthy();

    const generateCall = apiJsonMock.mock.calls.find(
      ([url, init]) => url === '/api/acceptance-reports/generate' && (init as RequestInit | undefined)?.method === 'POST'
    );
    expect(generateCall).toBeDefined();
    if (!generateCall) throw new Error('expected generate call');
    const body = JSON.parse(String((generateCall[1] as RequestInit).body));
    expect(body.recipeVersion).toBe(1);
    expect(body.from).toMatch(/Z$/);
    expect(body.to).toMatch(/Z$/);
    expect(body.requireMetrologyStudy).toBe(false);
  });
});
