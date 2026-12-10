import { afterEach, describe, expect, it } from 'vitest';
import {
  PRACTICE_BASELINE_THRESHOLD, PRACTICE_LOW_THRESHOLD, PRACTICE_SESSION_STORAGE_KEY, PRACTICE_WORKFLOW_ID,
  clearPracticeSession, createPracticeSession, hasPracticeImageEdge, isPracticeSession, practiceStepDone,
  practiceTransition, readPracticeBlobCount, readPracticeSession, writePracticeSession,
  type PracticeEvent, type PracticeSession,
} from '../editor/practice';

const advance = (session: PracticeSession, ...events: PracticeEvent[]) =>
  events.reduce((current, event) => practiceTransition(current, event), session);

const toResultRead = (session = createPracticeSession()) =>
  advance(session, { type: 'run-succeeded', count: 1 }, { type: 'result-viewed' });

describe('练习会话状态机', () => {
  it('按真实事件推进：运行 → 读结果 → 试调 → 恢复 → 断线 → 修复', () => {
    let session = createPracticeSession();
    expect(session.stage).toBe('opened');

    session = practiceTransition(session, { type: 'run-succeeded', count: 1 });
    expect(session.stage).toBe('ran');
    expect(session.baselineCount).toBe(1);

    session = practiceTransition(session, { type: 'result-viewed' });
    expect(session.stage).toBe('resultRead');

    session = practiceTransition(session, { type: 'threshold-changed', threshold: PRACTICE_LOW_THRESHOLD });
    expect(session.stage).toBe('tuned');
    expect(session.sawLowCount).toBe(false);

    session = practiceTransition(session, { type: 'run-succeeded', count: 0 });
    expect(session.sawLowCount).toBe(true);
    expect(session.stage).toBe('tuned');

    session = practiceTransition(session, { type: 'threshold-changed', threshold: PRACTICE_BASELINE_THRESHOLD });
    session = practiceTransition(session, { type: 'run-succeeded', count: 1 });
    expect(session.stage).toBe('restored');

    session = practiceTransition(session, { type: 'edge-missing' });
    expect(session.stage).toBe('broken');

    session = practiceTransition(session, { type: 'validation-passed' });
    expect(session.stage).toBe('done');
    expect(session.completedAt).toBeTruthy();
  });

  it('跳步不成立：没读结果不改参、没恢复不制造断线、没断线不算修复', () => {
    const opened = createPracticeSession();
    expect(practiceTransition(opened, { type: 'threshold-changed', threshold: 255 }).stage).toBe('opened');
    expect(practiceTransition(advance(opened, { type: 'run-succeeded', count: 1 }), { type: 'result-viewed' }).stage).toBe('resultRead');

    const read = toResultRead();
    expect(practiceTransition(read, { type: 'edge-missing' }).stage).toBe('resultRead');
    expect(practiceTransition(read, { type: 'validation-passed' }).stage).toBe('resultRead');

    expect(practiceTransition(read, { type: 'result-viewed' }).stage).toBe('resultRead');
  });

  it('重复事件幂等，重置回到初始起点', () => {
    const read = toResultRead();
    expect(practiceTransition(read, { type: 'result-viewed' })).toEqual(read);

    const reset = practiceTransition(read, { type: 'reset' });
    expect(reset.stage).toBe('opened');
    expect(reset.workflowId).toBe(read.workflowId);
    expect(reset.id).not.toBe(read.id);
  });

  it('步完成标记与阶段一致', () => {
    expect(practiceStepDone(undefined)).toEqual([false, false, false, false]);
    expect(practiceStepDone(createPracticeSession())).toEqual([false, false, false, false]);
    expect(practiceStepDone(toResultRead())).toEqual([true, false, false, false]);

    let session = toResultRead();
    session = advance(session,
      { type: 'threshold-changed', threshold: 255 },
      { type: 'run-succeeded', count: 0 },
      { type: 'threshold-changed', threshold: 128 },
      { type: 'run-succeeded', count: 1 });
    expect(practiceStepDone(session)).toEqual([true, true, true, false]);

    session = advance(session, { type: 'edge-missing' }, { type: 'validation-passed' });
    expect(practiceStepDone(session)).toEqual([true, true, true, true]);
  });
});

describe('练习辅助判断', () => {
  it('只从 blob-1 的 summary.count 读取斑点数量', () => {
    const report = (nodeId: string, summary: Record<string, unknown>) => ({ nodeId, summary });
    expect(readPracticeBlobCount({ nodeReports: [report('blob-1', { count: 3 })] as never })).toBe(3);
    expect(readPracticeBlobCount({ nodeReports: [report('blob-1', { area: 12 })] as never })).toBeUndefined();
    expect(readPracticeBlobCount(undefined)).toBeUndefined();
  });

  it('只认合成图到阈值的图像数据线', () => {
    const edge = (source: string, target: string, sourceHandle: string, targetHandle: string) =>
      ({ source, target, sourceHandle, targetHandle });
    expect(hasPracticeImageEdge([edge('source-1', 'threshold-1', 'image', 'image')])).toBe(true);
    expect(hasPracticeImageEdge([edge('source-1', 'threshold-1', 'next', 'exec')])).toBe(false);
    expect(hasPracticeImageEdge([edge('source-1', 'blob-1', 'image', 'image')])).toBe(false);
  });
});

describe('练习会话持久化', () => {
  afterEach(() => clearPracticeSession());

  it('读写往返并校验结构', () => {
    const session = createPracticeSession();
    writePracticeSession(session);
    expect(readPracticeSession()).toEqual(session);
    expect(isPracticeSession({ ...session, stage: 'unknown' })).toBe(false);
  });

  it('无效数据会被清理，不阻断编辑器', () => {
    window.sessionStorage.setItem(PRACTICE_SESSION_STORAGE_KEY, '{not-json');
    expect(readPracticeSession()).toBeUndefined();
    expect(window.sessionStorage.getItem(PRACTICE_SESSION_STORAGE_KEY)).toBeNull();
  });

  it('练习副本 ID 固定，避免写入正式文档', () => {
    expect(createPracticeSession().workflowId).toBe(PRACTICE_WORKFLOW_ID);
  });
});
