import { describe, expect, it } from 'vitest';
import { isCircleDiagnosticResponse, isWorkflowDraftResult } from '../domain/aiAssistant';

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
});