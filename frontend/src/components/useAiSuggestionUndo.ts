import { useState, type RefObject } from 'react';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import type { AiSuggestionSummary, AiSuggestionUndoResult } from '../domain/aiAssistant';
import { isAiSuggestionUndoResult } from '../domain/aiAssistant';
import type { WorkflowPayload } from '../domain/types';
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';

type Options = {
  currentWorkflow: WorkflowPayload;
  prepareWorkflowChange: PrepareWorkflowChange;
  sourceChange: RefObject<ReturnType<PrepareWorkflowChange> | undefined>;
  refreshSuggestions: () => Promise<void>;
  text: (zh: string, en: string) => string;
  notifySuccess: (message: string) => void;
  notifyError: (message: string) => void;
};

export function useAiSuggestionUndo({
  currentWorkflow, prepareWorkflowChange, sourceChange, refreshSuggestions, text, notifySuccess, notifyError
}: Options) {
  const [undoTarget, setUndoTarget] = useState<AiSuggestionSummary>();
  const [undoPlan, setUndoPlan] = useState<AiSuggestionUndoResult>();
  const [undoPreviewing, setUndoPreviewing] = useState(false);
  const [undoBusy, setUndoBusy] = useState(false);
  const [undoError, setUndoError] = useState<string>();
  const [undoConfirmManual, setUndoConfirmManual] = useState(false);

  const changeSuggestionStatus = async (id: string, action: 'apply' | 'undo' | 'reject') => {
    const url = action === 'apply' ? ai.applySuggestion(id) : action === 'undo' ? ai.undoSuggestion(id) : ai.rejectSuggestion(id);
    try {
      await apiJson(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ note: 'manual disposition from AI panel' }) });
      await refreshSuggestions();
    } catch (error) {
      notifyError(error instanceof Error ? error.message : text('更新建议状态失败', 'Failed to update suggestion'));
    }
  };

  const closeUndo = () => {
    if (undoBusy) return;
    setUndoTarget(undefined);
    setUndoPlan(undefined);
    setUndoError(undefined);
    setUndoConfirmManual(false);
    setUndoPreviewing(false);
  };

  /** 步骤 1-4：获取当前工作流、检查节点与人工修改、展示恢复参数差异并校验重新编译。 */
  const startUndo = async (record: AiSuggestionSummary) => {
    setUndoTarget(record);
    setUndoPlan(undefined);
    setUndoError(undefined);
    setUndoConfirmManual(false);
    setUndoPreviewing(true);
    try {
      const plan = await apiJson<AiSuggestionUndoResult>(ai.undoSuggestion(record.suggestionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ preview: true, workflow: currentWorkflow }),
        errorLabel: text('预览撤销失败', 'Failed to preview undo')
      });
      if (!isAiSuggestionUndoResult(plan)) throw new Error(text('撤销预览响应格式无效', 'Invalid undo preview response'));
      setUndoPlan(plan);
      if (plan.status === 'Blocked') setUndoError(plan.message);
    } catch (error) {
      setUndoError(error instanceof Error ? error.message : text('预览撤销失败', 'Failed to preview undo'));
    } finally {
      setUndoPreviewing(false);
    }
  };

  /** 步骤 5-7：恢复原始参数到设计器、由后端重新编译并更新审计记录。 */
  const confirmUndo = async () => {
    if (!undoTarget || !undoPlan || undoPlan.status !== 'Preview') return;
    if (undoPlan.hasManualEdits && !undoConfirmManual) return;
    setUndoBusy(true);
    setUndoError(undefined);
    try {
      const result = await apiJson<AiSuggestionUndoResult>(ai.undoSuggestion(undoTarget.suggestionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          preview: false,
          confirmManualEdits: undoPlan.hasManualEdits && undoConfirmManual,
          note: 'engineer confirmed undo from AI panel',
          workflow: currentWorkflow
        }),
        errorLabel: text('撤销 AI 建议失败', 'Failed to undo AI suggestion')
      });
      if (!isAiSuggestionUndoResult(result)) throw new Error(text('撤销响应格式无效', 'Invalid undo response'));
      if (result.status !== 'Undone') {
        setUndoPlan(result);
        setUndoError(result.message);
        await refreshSuggestions();
        return;
      }
      if (!result.restoredWorkflow) throw new Error(text('撤销响应缺少恢复后的工作流', 'Undo response is missing the restored workflow'));
      sourceChange.current?.cancel();
      const change = prepareWorkflowChange(text('撤销 AI 参数建议', 'Undo AI parameter advice'), 'edit');
      sourceChange.current = change;
      const applied = await change.apply(result.restoredWorkflow);
      await refreshSuggestions();
      if (!applied) {
        setUndoPlan(result);
        setUndoError(text('审计记录已标记为已撤销，但恢复后的工作流未能载入设计器（设计器文档已变化）。请核对当前流程并手动恢复。',
          'The audit record is marked undone, but the restored workflow could not be loaded into the designer (the document changed). Check the current workflow and restore manually.'));
        return;
      }
      notifySuccess(text('已恢复应用前参数，重新编译通过，审计记录已更新。',
        'Original parameters restored, workflow recompiled, and audit record updated.'));
      setUndoTarget(undefined);
      setUndoPlan(undefined);
      setUndoError(undefined);
      setUndoConfirmManual(false);
    } catch (error) {
      setUndoError(error instanceof Error ? error.message : text('撤销 AI 建议失败', 'Failed to undo AI suggestion'));
    } finally {
      setUndoBusy(false);
    }
  };

  const undoStatusLabel = (record: AiSuggestionSummary) => {
    if (!record.hasChangeTransaction) {
      return record.status === 'Applied' || record.status === 'Undone' ? text('仅状态记录', 'Status only') : '—';
    }
    switch (record.undoStatus) {
      case 'Available': return text('可恢复参数', 'Restorable');
      case 'Undone': return text('已恢复参数', 'Restored');
      case 'Conflict': return text('撤销冲突', 'Conflict');
      case 'Failed': return text('恢复失败', 'Failed');
      default: return record.undoStatus ?? '—';
    }
  };

  const undoStatusColor = (record: AiSuggestionSummary) => !record.hasChangeTransaction ? 'default'
    : record.undoStatus === 'Available' ? 'blue'
      : record.undoStatus === 'Undone' ? 'green'
        : record.undoStatus === 'Conflict' ? 'orange'
          : record.undoStatus === 'Failed' ? 'red' : 'default';

  return {
    undoTarget, undoPlan, undoPreviewing, undoBusy, undoError, undoConfirmManual,
    setUndoConfirmManual, closeUndo, startUndo, confirmUndo, changeSuggestionStatus,
    undoStatusLabel, undoStatusColor
  };
}
