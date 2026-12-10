/**
 * 练习会话的 React 绑定（2026-12-10）。
 *
 * 职责：把编辑器的真实事件（运行结论、结果区可见、阈值变化、图像线缺失、校验通过）
 * 转成 practiceTransition 的事件，并持久化到 sessionStorage。
 * 只绑定 workflowId：练习本身会改参数和连线，不能拿文档指纹当身份。
 */
import { useCallback, useEffect, useRef, useState } from 'react';
import {
  PRACTICE_WORKFLOW_ID, clearPracticeSession, createPracticeSession, practiceTransition,
  readPracticeSession, writePracticeSession,
  type PracticeEvent, type PracticeSession,
} from '../editor/practice';

type Params = {
  /** 当前编辑器文档 ID；与练习副本不一致时自动结束并清理。 */
  workflowId: string;
  /** 当前阈值节点的值。 */
  threshold: number;
  /** 线性示例的"合成图 → 阈值"图像线是否存在。 */
  imageEdgePresent: boolean;
  /** 最近一次运行；runId 变化即视为收到一次新的运行结论。 */
  runId?: string;
  runSucceeded: boolean;
  runCount?: number;
  /** 底部结果区当前可见。 */
  resultViewed: boolean;
  /** 当前文档校验通过（未过期）。 */
  validationPassed: boolean;
};

export type PracticeSessionController = {
  session?: PracticeSession;
  active: boolean;
  start: (workflowId?: string) => void;
  exit: () => void;
  reset: () => void;
  apply: (event: PracticeEvent) => void;
};

export function usePracticeSession({
  workflowId, threshold, imageEdgePresent, runId, runSucceeded, runCount, resultViewed, validationPassed,
}: Params): PracticeSessionController {
  const [session, setSession] = useState<PracticeSession | undefined>(readPracticeSession);
  const resultViewedRef = useRef(resultViewed);
  resultViewedRef.current = resultViewed;

  // 切换文档即结束旧的练习，避免把别的对象算作完成。
  useEffect(() => {
    if (!session || session.workflowId === workflowId) return;
    clearPracticeSession();
    setSession(undefined);
  }, [session, workflowId]);

  const apply = useCallback((event: PracticeEvent) => {
    setSession((current) => {
      if (!current) return current;
      const next = practiceTransition(current, event);
      if (next !== current) writePracticeSession(next);
      return next;
    });
  }, []);

  const start = useCallback((targetWorkflowId: string = PRACTICE_WORKFLOW_ID) => {
    const next = createPracticeSession(targetWorkflowId);
    writePracticeSession(next);
    setSession(next);
  }, []);

  const exit = useCallback(() => {
    clearPracticeSession();
    setSession(undefined);
  }, []);

  const reset = useCallback(() => {
    setSession((current) => {
      const next = createPracticeSession(current?.workflowId ?? PRACTICE_WORKFLOW_ID);
      writePracticeSession(next);
      return next;
    });
  }, []);

  // 每次新运行：先记运行结论，再补"结果已查看"。两条事件顺序固定，避免同一帧里互相覆盖。
  useEffect(() => {
    if (!runId || !runSucceeded) return;
    apply({ type: 'run-succeeded', count: runCount });
    if (resultViewedRef.current) apply({ type: 'result-viewed' });
  }, [runId, runSucceeded, runCount, apply]);

  // 用户稍后手动切回结果区也算"已查看"。
  useEffect(() => {
    if (resultViewed) apply({ type: 'result-viewed' });
  }, [resultViewed, runId, apply]);

  useEffect(() => {
    apply({ type: 'threshold-changed', threshold });
  }, [threshold, apply]);

  useEffect(() => {
    if (!imageEdgePresent) apply({ type: 'edge-missing' });
  }, [imageEdgePresent, apply]);

  useEffect(() => {
    if (validationPassed) apply({ type: 'validation-passed' });
  }, [validationPassed, apply]);

  return { session, active: Boolean(session), start, exit, reset, apply };
}
