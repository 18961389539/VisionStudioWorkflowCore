import { describe, expect, it } from 'vitest';
import {
  isAiSuggestionUndoResult, isCircleDiagnosticResponse, isNodeDiagnosisResponse, isOptimizationSession, isWorkflowDraftResult
} from '../domain/aiAssistant';

describe('AI assistant response validators', () => {
  it('accepts a circle diagnostic response and rejects incomplete payloads', () => {
    expect(isCircleDiagnosticResponse({
      suggestionId: 'ai-diag-1',
      analysis: { summary: '检测失败', recommendations: [] },
      narrative: { text: 'ok', source: 'local-rules', aiUsed: false }
    })).toBe(true);
    expect(isCircleDiagnosticResponse({ suggestionId: 'ai-diag-1' })).toBe(false);
    expect(isCircleDiagnosticResponse(null)).toBe(false);
  });

  it('accepts a workflow draft response and rejects an invalid workflow document', () => {
    expect(isWorkflowDraftResult({
      draftId: 'draft-1',
      workflow: { id: 'wf-1', nodes: [], edges: [] },
      validation: { status: 'Passed', errors: [], warnings: [] }
    })).toBe(true);
    expect(isWorkflowDraftResult({ draftId: 'draft-1', workflow: {}, validation: { status: 'Passed' } })).toBe(false);
  });

  it('validates optimization session responses for the closed loop', () => {
    expect(isOptimizationSession({
      sessionId: 'opt-session-1',
      status: 'AwaitingApproval',
      request: { nodeId: 'node-1', datasetId: 'dataset-1', requirementText: '优先降低漏检率' },
      report: {
        summary: '推荐 c004',
        recommended: { candidateId: 'c004', values: { threshold: 0.3 } },
        beforeAfter: [{ metric: '漏检数量', before: '18', after: '1' }],
        candidates: [],
      },
      createdAt: '2026-12-22T08:00:00Z',
      updatedAt: '2026-12-22T08:01:00Z',
    })).toBe(true);
    expect(isOptimizationSession({ sessionId: 'opt-1', status: 'Unknown', createdAt: 'now' })).toBe(false);
    expect(isOptimizationSession({ sessionId: 'opt-1', status: 'Running' })).toBe(false);
    expect(isOptimizationSession(null)).toBe(false);
  });

  it('validates generic node diagnosis responses across advisors', () => {
    expect(isNodeDiagnosisResponse({
      suggestionId: 'ai-node-diag-1',
      result: {
        nodeId: 'caliper-1', nodeType: 'measure.caliperWidth', advisorId: 'caliper', family: 'caliper',
        severity: 'Critical', summary: 'edges low', findings: [{ reasonCode: 'insufficient-edges', severity: 'Critical', message: 'low' }],
        recommendations: [{ parameter: 'sampleWidth', currentValue: '5', recommendedValue: '7.5', reason: 'expand search', confidence: 0.8, risk: 'Low' }],
        evidence: ['edgeThreshold=12'],
      },
      narrative: { text: 'report', source: 'local-rules', aiUsed: false },
    })).toBe(true);
    expect(isNodeDiagnosisResponse({ suggestionId: 'x', result: { summary: 'missing arrays' } })).toBe(false);
    expect(isNodeDiagnosisResponse(null)).toBe(false);
  });

  it('validates suggestion undo results with parameter diffs and blocks malformed payloads', () => {
    expect(isAiSuggestionUndoResult({
      suggestionId: 'ai-node-diag-1',
      preview: true,
      status: 'Preview',
      code: 'preview-ready',
      message: 'ready',
      nodeExists: true,
      hasManualEdits: false,
      differences: [{ parameter: 'minContrast', currentValue: 12, restoreValue: 8, manuallyModified: false, change: 'Restore' }],
      compileErrors: [],
      compileWarnings: [],
      restoredVersion: 'v2',
    })).toBe(true);
    expect(isAiSuggestionUndoResult({
      suggestionId: 'x', status: 'Blocked', code: 'node-missing', message: 'missing', compileErrors: [], compileWarnings: []
    })).toBe(false);
    expect(isAiSuggestionUndoResult({ suggestionId: 'x', status: 'Undone', differences: [] })).toBe(false);
    expect(isAiSuggestionUndoResult(null)).toBe(false);
  });

  it('defines safety plan and audit endpoints in endpoints.ts', async () => {
    const { ai } = await import('../services/endpoints');
    expect(ai.plans).toBe('/api/ai/plans');
    expect(ai.planFromSuggestion('sug-1')).toBe('/api/ai/plans/from-suggestion/sug-1');
    expect(ai.planFromOptimization('opt-1')).toBe('/api/ai/plans/from-optimization/opt-1');
    expect(ai.planFromSolution('sol-1')).toBe('/api/ai/plans/from-solution/sol-1');
    expect(ai.executePlan('p-1')).toBe('/api/ai/plans/p-1/execute');
    expect(ai.rollbackPlan('p-1')).toBe('/api/ai/plans/p-1/rollback');
    expect(ai.auditTraces(50)).toBe('/api/ai/audit/traces?take=50');
    expect(ai.investigate).toBe('/api/ai/investigate');
    expect(ai.cases('圆拟合', 'measure.caliperCircle', 10)).toContain('/api/ai/cases?');
    expect(ai.workflowRefactor).toBe('/api/ai/workflows/refactor');
  });
});