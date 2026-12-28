import '@testing-library/jest-dom/vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  computeWorkflowDiffSummary, extractCircleTelemetry, extractGenericNodeMetrics, pollUntilDone
} from '../components/aiAssistantSupport';
import AiInvestigationTab from '../components/AiInvestigationTab';
import AiCircleDiagnosisTab from '../components/AiCircleDiagnosisTab';
import { I18nProvider } from '../i18n/provider';
import type { NodeRunReport, WorkflowPayload } from '../domain/types';

const flush = async () => {
  await act(async () => {
    for (let i = 0; i < 20; i += 1) await Promise.resolve();
  });
};

function stubBrowserApis() {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false, media: query, onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom */ }
    unobserve() { /* jsdom */ }
    disconnect() { /* jsdom */ }
  });
}

beforeEach(stubBrowserApis);
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

describe('AI assistant support helpers', () => {
  it('extracts circle and generic node telemetry from NodeRunReport', () => {
    const report: NodeRunReport = {
      nodeId: 'circle-1',
      nodeType: 'measure.caliperCircle',
      success: false,
      durationMs: 14.5,
      error: 'fit-error-exceeds-tolerance',
      summary: {
        validCaliperCount: 42,
        fitError: 1.85,
        meanEdgeContrast: 11.2,
        coverageDeg: 210
      }
    };
    const circle = extractCircleTelemetry(report, { caliperCount: 72, minContrast: 8, radius: 100 });
    expect(circle).toMatchObject({
      found: false,
      validCaliperCount: 42,
      fitError: 1.85,
      meanEdgeContrast: 11.2,
      coverageDeg: 210,
      failureReason: 'fit-error-exceeds-tolerance'
    });

    const generic = extractGenericNodeMetrics(report, ['durationMs', 'validCaliperCount', 'missingMetric']);
    expect(generic).toEqual({ durationMs: 14.5, validCaliperCount: 42 });
  });

  it('extracts occluded caliperCircle report accurately without confusing maxAngularGapDeg limit or defaulting missing fields to 0', () => {
    const report: NodeRunReport = {
      nodeId: 'circle-occluded',
      nodeType: 'measure.caliperCircle',
      success: true,
      durationMs: 12.1,
      summary: {
        found: false,
        maxGapDeg: 165,
        maxAngularGapDeg: 90,
        sampleCount: 51,
        caliperCount: 72
      }
    };
    const telemetry = extractCircleTelemetry(report, {
      caliperCount: 72,
      maxAngularGapDeg: 90,
      minContrast: 8
    });
    expect(telemetry).toMatchObject({
      found: false,
      maxAngularGapDeg: 165,
      validCaliperCount: 51,
      caliperCount: 72
    });
    expect(telemetry?.fitError).toBeUndefined();
    expect(telemetry?.meanEdgeContrast).toBeUndefined();
    expect(telemetry?.overexposedRatio).toBeUndefined();
  });

  it('computes workflow diff summary for added, modified, and removed nodes', () => {
    const before: WorkflowPayload = {
      id: 'wf-1', name: 'wf',
      nodes: [
        { id: 'n1', type: 'image.threshold', name: 'Threshold', parameters: { threshold: 100 } },
        { id: 'n2', type: 'measure.blob', name: 'Blob', parameters: {} }
      ],
      edges: []
    };
    const after: WorkflowPayload = {
      id: 'wf-1', name: 'wf',
      nodes: [
        { id: 'n1', type: 'image.threshold', name: 'Threshold', parameters: { threshold: 120 } },
        { id: 'n3', type: 'measure.fitCircle', name: 'Circle', parameters: {} }
      ],
      edges: []
    };
    const diff = computeWorkflowDiffSummary(before, after);
    expect(diff).toEqual({
      addedNodes: ['Circle (measure.fitCircle)'],
      removedNodes: ['Blob (measure.blob)'],
      modifiedNodes: ['Threshold (image.threshold)']
    });
  });

  it('aborts polling on signal and throws explicit timeout error when maxAttempts exceeded', async () => {
    const controller = new AbortController();
    controller.abort();
    await expect(pollUntilDone({
      initial: { status: 'Running' },
      fetchStep: async () => ({ status: 'Running' }),
      isTerminal: (s) => s.status === 'Done',
      intervalMs: 1,
      maxAttempts: 3,
      signal: controller.signal,
      timeoutMessage: 'timed out'
    })).rejects.toThrow();

    await expect(pollUntilDone({
      initial: { status: 'Running' },
      fetchStep: async () => ({ status: 'Running' }),
      isTerminal: (s) => s.status === 'Done',
      intervalMs: 1,
      maxAttempts: 2,
      timeoutMessage: 'explicit timeout error'
    })).rejects.toThrow('explicit timeout error');
  });
});

describe('AI assistant UI improvements', () => {
  it('surfaces case search errors in AiInvestigationTab instead of swallowing them', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.startsWith('/api/ai/cases')) {
        return new Response(JSON.stringify({ detail: 'case index offline' }), {
          status: 500, headers: { 'Content-Type': 'application/json' }
        });
      }
      return new Response(JSON.stringify([]), {
        status: 200, headers: { 'Content-Type': 'application/json' }
      });
    }));

    render(<I18nProvider><AiInvestigationTab text={(zh) => zh} workflowId="wf-1" /></I18nProvider>);
    await flush();

    fireEvent.click(screen.getByRole('button', { name: /检索案例/ }));
    await flush();

    expect(await screen.findByText(/case index offline/)).toBeInTheDocument();
  });

  it('allows selective parameter application and telemetry fill in AiCircleDiagnosisTab', async () => {
    const applyDiagnosis = vi.fn();
    const fillFromLastRun = vi.fn();
    const node = { id: 'c1', type: 'measure.caliperCircle', name: 'Circle1', parameters: { minContrast: 8, sigma: 1 } };
    const workflow: WorkflowPayload = { id: 'wf-1', name: 'wf', nodes: [node], edges: [] };

    render(
      <AiCircleDiagnosisTab
        text={(zh) => zh}
        currentWorkflow={workflow}
        diagnosableNodes={[node]}
        diagnoseNodeId="c1"
        setDiagnoseNodeId={vi.fn()}
        diagnoseNode={node}
        isCircleDiagnosisNode
        diagnoseForm={{
          caliperCount: 72, validCaliperCount: 40, fitError: 0.5, nominalRadius: 100, fittedRadius: 100,
          minContrast: 8, meanEdgeContrast: 10, radialBand: 8, sigma: 1, overexposedRatio: 0,
          coverageDeg: 300, maxAngularGapDeg: 30, found: true, failureReason: ''
        }}
        updateDiagnosis={vi.fn()}
        diagnosing={false}
        lastNodeReport={{ nodeId: 'c1', nodeType: 'measure.caliperCircle', success: true, durationMs: 5, summary: {} }}
        fillFromLastRun={fillFromLastRun}
        diagnosis={{
          suggestionId: 'sug-1',
          analysis: {
            nodeId: 'c1', nodeType: 'measure.caliperCircle', severity: 'Warning', summary: 'test',
            findings: [],
            recommendations: [
              { parameter: 'minContrast', currentValue: '8', recommendedValue: '5', reason: 'low', confidence: 0.9, risk: 'Low' },
              { parameter: 'sigma', currentValue: '1', recommendedValue: '1.5', reason: 'smooth', confidence: 0.8, risk: 'Low' }
            ],
            evidence: []
          },
          narrative: { text: 'ok', source: 'local-rules', aiUsed: false }
        }}
        runDiagnosis={vi.fn()}
        applyDiagnosis={applyDiagnosis}
        prepareWorkflowChange={vi.fn() as never}
        onApplied={vi.fn()}
      />
    );

    fireEvent.click(screen.getByRole('button', { name: /回填遥测/ }));
    expect(fillFromLastRun).toHaveBeenCalledTimes(1);

    const checkboxes = screen.getAllByRole('checkbox');
    // checkboxes[0] is select-all, checkboxes[1] is minContrast, checkboxes[2] is sigma
    fireEvent.click(checkboxes[2]);
    fireEvent.click(screen.getByRole('button', { name: /应用选中建议 \(1\)/ }));
    expect(applyDiagnosis).toHaveBeenCalledWith(['minContrast']);
  });
});
