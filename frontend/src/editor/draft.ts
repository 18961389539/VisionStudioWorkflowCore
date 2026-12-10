import type { WorkflowPayload } from '../domain/types';

export const DRAFT_STORAGE_KEY = 'visionstudio.draft.workflow';
/** 练习副本的草稿单独存放：避免练习中的阈值/连线改动覆盖正式草稿。 */
export const PRACTICE_DRAFT_STORAGE_KEY = 'visionstudio.draft.practice';

/**
 * Locally persisted unsaved draft of the designer workflow (hot-exit style recovery).
 * Written (debounced) while the editor is dirty, cleared on save / discard / recovery.
 */
export type WorkflowDraft = {
  version: 1;
  savedAt: string;
  workflowId: string;
  workflowName: string;
  demoKey: string;
  payload: WorkflowPayload;
};

export function readDraft(storageKey: string = DRAFT_STORAGE_KEY): WorkflowDraft | undefined {
  try {
    const raw = window.localStorage.getItem(storageKey);
    if (!raw) return undefined;
    const parsed = JSON.parse(raw) as Partial<WorkflowDraft>;
    if (parsed?.version !== 1 || !parsed.payload || !Array.isArray(parsed.payload.nodes) || !Array.isArray(parsed.payload.edges)) {
      window.localStorage.removeItem(storageKey);
      return undefined;
    }
    return {
      version: 1,
      savedAt: typeof parsed.savedAt === 'string' ? parsed.savedAt : new Date().toISOString(),
      workflowId: String(parsed.workflowId ?? ''),
      workflowName: String(parsed.workflowName ?? ''),
      demoKey: String(parsed.demoKey ?? ''),
      payload: parsed.payload
    };
  } catch {
    return undefined;
  }
}

export function writeDraft(draft: WorkflowDraft, storageKey: string = DRAFT_STORAGE_KEY): boolean {
  try {
    window.localStorage.setItem(storageKey, JSON.stringify(draft));
    return true;
  } catch {
    // 存储空间满 / 浏览器禁用本地存储：不能再静默忽略——调用方必须提示用户草稿未保存
    //（否则用户以为有热恢复兜底，刷新后丢失全部未保存修改）。
    return false;
  }
}

export function clearDraft(storageKey: string = DRAFT_STORAGE_KEY): void {
  try { window.localStorage.removeItem(storageKey); } catch { /* 忽略存储失败 */ }
}
