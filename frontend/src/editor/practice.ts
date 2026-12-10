/**
 * 「体验一次检测」练习会话（2026-12-10）。
 *
 * 背景：上手卡只能回答"有没有节点 / 有没有保存 / 有没有发布"，无法证明"这一次练习做到哪了"。
 * 这里把练习做成一个独立对象：只绑定当前练习副本，按真实事件推进，跳过或切换文档都不会算完成。
 *
 * 纯逻辑模块：不依赖 React / DOM，便于单测；持久化由 usePracticeSession 负责。
 */
import type { RunResult } from '../domain/types';

/** 练习副本的固定工作流 ID：与正式文档、demo-linear 草稿分开。 */
export const PRACTICE_WORKFLOW_ID = 'practice-linear';
/** 阈值节点与图像线是首批教学链的固定对象（见 demos/flow.ts 的 linearDemo）。 */
export const PRACTICE_THRESHOLD_NODE_ID = 'threshold-1';
export const PRACTICE_SOURCE_NODE_ID = 'source-1';
export const PRACTICE_BLOB_NODE_ID = 'blob-1';
export const PRACTICE_IMAGE_PORT = 'image';
export const PRACTICE_BASELINE_THRESHOLD = 128;
export const PRACTICE_LOW_THRESHOLD = 255;
export const PRACTICE_SESSION_STORAGE_KEY = 'visionstudio.practice.session';

/** idle 只表示"未开始"，不写入存储。 */
export type PracticeStage =
  // 未开始
  | 'idle'
  // 已进入练习副本
  | 'opened'
  // 已收到一次运行结论
  | 'ran'
  // 已看到本次运行结果
  | 'resultRead'
  // 已改阈值（并可在低阈值下看到 0 斑点）
  | 'tuned'
  // 已恢复 128 并重跑回起始结果
  | 'restored'
  // 已断开图像线
  | 'broken'
  // 已重新接回并通过校验
  | 'done';

export type PracticeEvent =
  | { type: 'run-succeeded'; count?: number }
  | { type: 'result-viewed' }
  | { type: 'threshold-changed'; threshold: number }
  | { type: 'edge-missing' }
  | { type: 'validation-passed' }
  | { type: 'reset' };

export type PracticeSession = {
  version: 1;
  /** 短期随机尝试 ID：只用于观察/埋点，不关联用户身份。 */
  id: string;
  workflowId: string;
  stage: Exclude<PracticeStage, 'idle'>;
  startedAt: string;
  completedAt?: string;
  /** 当前阈值：运行结论与阶段推进都按它判断。 */
  threshold: number;
  /** 首次运行的斑点数量，用于恢复后核对。 */
  baselineCount?: number;
  /** 是否已在低阈值下看到 0 斑点。 */
  sawLowCount: boolean;
};

function createId(): string {
  try {
    return crypto.randomUUID();
  } catch {
    return `practice-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
  }
}

export function createPracticeSession(
  workflowId: string = PRACTICE_WORKFLOW_ID,
  now: Date = new Date(),
): PracticeSession {
  return {
    version: 1,
    id: createId(),
    workflowId,
    stage: 'opened',
    startedAt: now.toISOString(),
    threshold: PRACTICE_BASELINE_THRESHOLD,
    sawLowCount: false,
  };
}

export function isPracticeSession(value: unknown): value is PracticeSession {
  if (!value || typeof value !== 'object') return false;
  const candidate = value as Partial<PracticeSession>;
  return candidate.version === 1
    && typeof candidate.id === 'string'
    && typeof candidate.workflowId === 'string'
    && typeof candidate.startedAt === 'string'
    && typeof candidate.threshold === 'number'
    && typeof candidate.sawLowCount === 'boolean'
    && typeof candidate.stage === 'string'
    && ['opened', 'ran', 'resultRead', 'tuned', 'restored', 'broken', 'done'].includes(candidate.stage);
}

/** 读取练习会话；存储不可用或数据无效时返回 undefined，不阻断编辑器。 */
export function readPracticeSession(storage?: Storage): PracticeSession | undefined {
  try {
    const source = storage ?? window.sessionStorage;
    const raw = source.getItem(PRACTICE_SESSION_STORAGE_KEY);
    if (!raw) return undefined;
    const parsed: unknown = JSON.parse(raw);
    if (!isPracticeSession(parsed)) {
      source.removeItem(PRACTICE_SESSION_STORAGE_KEY);
      return undefined;
    }
    return parsed;
  } catch {
    // 损坏的会话不能继续生效，也不能每次打开都重复解析失败。
    try { (storage ?? window.sessionStorage).removeItem(PRACTICE_SESSION_STORAGE_KEY); } catch { /* 忽略存储失败 */ }
    return undefined;
  }
}

export function writePracticeSession(session: PracticeSession, storage?: Storage): void {
  try {
    (storage ?? window.sessionStorage).setItem(PRACTICE_SESSION_STORAGE_KEY, JSON.stringify(session));
  } catch {
    /* 存储失败只影响刷新恢复，不影响练习本身 */
  }
}

export function clearPracticeSession(storage?: Storage): void {
  try {
    (storage ?? window.sessionStorage).removeItem(PRACTICE_SESSION_STORAGE_KEY);
  } catch {
    /* 忽略存储失败 */
  }
}

const next = (session: PracticeSession, patch: Partial<PracticeSession>): PracticeSession =>
  ({ ...session, ...patch });

/**
 * 唯一的阶段推进入口：只接受事实事件，重复事件保持幂等。
 * 任何跳跃（例如没读结果就推进到试调、没恢复 128 就制造断线）都不会被接受。
 */
export function practiceTransition(session: PracticeSession, event: PracticeEvent): PracticeSession {
  switch (event.type) {
    case 'reset':
      return createPracticeSession(session.workflowId);
    case 'result-viewed':
      return session.stage === 'ran' ? next(session, { stage: 'resultRead' }) : session;
    case 'threshold-changed': {
      if (event.threshold === session.threshold) return session;
      const changed = next(session, { threshold: event.threshold });
      // 必须先看过本次结果，才允许进入试调：避免"改个参数"被当成完成第一步。
      if (event.threshold !== PRACTICE_BASELINE_THRESHOLD && session.stage === 'resultRead') {
        return next(changed, { stage: 'tuned', sawLowCount: false });
      }
      return changed;
    }
    case 'run-succeeded': {
      const count = event.count;
      switch (session.stage) {
        case 'opened': {
          // 起始结果可能是任意正整数；只有在确实收到数字时才记录基线。
          return next(session, {
            stage: 'ran',
            baselineCount: typeof count === 'number' && count > 0 ? count : session.baselineCount,
          });
        }
        case 'ran':
          return session;
        case 'resultRead': {
          if (session.threshold !== PRACTICE_BASELINE_THRESHOLD && count === 0) {
            return next(session, { stage: 'tuned', sawLowCount: true });
          }
          return session;
        }
        case 'tuned': {
          if (session.threshold !== PRACTICE_BASELINE_THRESHOLD) {
            // 低阈值下跑出 0 斑点：记录"已看到差异"，但仍停在试调阶段等用户恢复。
            return count === 0 && !session.sawLowCount ? next(session, { sawLowCount: true }) : session;
          }
          if (session.sawLowCount && typeof count === 'number' && count > 0) {
            return next(session, { stage: 'restored' });
          }
          return session;
        }
        default:
          return session;
      }
    }
    case 'edge-missing':
      return session.stage === 'restored' ? next(session, { stage: 'broken' }) : session;
    case 'validation-passed':
      return session.stage === 'broken'
        ? next(session, { stage: 'done', completedAt: new Date().toISOString() })
        : session;
    default:
      return session;
  }
}

/** 四步教学链的完成标记：卡片与测试共用同一口径。 */
export function practiceStepDone(session: PracticeSession | undefined): boolean[] {
  const stage = session?.stage ?? 'idle';
  const order: PracticeStage[] = ['opened', 'ran', 'resultRead', 'tuned', 'restored', 'broken', 'done'];
  const index = order.indexOf(stage);
  return [
    // 已收到并查看本次结果
    index >= 2,
    // 低阈值下看到 0 斑点
    Boolean(session?.sawLowCount),
    // 已恢复 128 并重跑回起始结果
    index >= 4,
    // 断线已修复并通过校验
    stage === 'done',
  ];
}

/** 从运行结果读取斑点数量：不猜字段，只认 measure.blobs 的 count。 */
export function readPracticeBlobCount(result: Pick<RunResult, 'nodeReports'> | undefined): number | undefined {
  const report = result?.nodeReports.find((item) => item.nodeId === PRACTICE_BLOB_NODE_ID);
  const value = report?.summary?.count;
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

/** 线性示例中"合成图 → 阈值"的图像数据线是否存在。 */
export function hasPracticeImageEdge(edges: readonly { source: string; target: string; sourceHandle?: string | null; targetHandle?: string | null }[]): boolean {
  return edges.some((edge) => edge.source === PRACTICE_SOURCE_NODE_ID
    && edge.target === PRACTICE_THRESHOLD_NODE_ID
    && edge.sourceHandle === PRACTICE_IMAGE_PORT
    && edge.targetHandle === PRACTICE_IMAGE_PORT);
}
