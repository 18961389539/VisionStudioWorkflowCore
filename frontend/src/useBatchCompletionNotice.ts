/**
 * 批量任务完成提醒（2026-12-01）。
 *
 * 数据集批量验证在后台执行，面板又是非模态的：工程师常在等待期间切回画布或其它标签页。
 * 这里只在本次会话里看到批次从“运行中/排队”进入终态时提醒一次；首次快照只建立基线，
 * 不为历史批次补报。页面不可见时才发声并闪烁标题——页面可见时通知卡片已经足够。
 */
import { useEffect, useRef } from 'react';

export type BatchRunSnapshot = { runId: string; status: string };
type AudioContextConstructor = new () => AudioContext;

const ACTIVE_STATUSES = new Set(['Running', 'Queued']);

/** 上行三音：与严重告警的下行双音区分，避免误认为新告警。 */
export function playBatchCompletionTone(): void {
  try {
    if (typeof window === 'undefined') return;
    const Constructor = window.AudioContext
      ?? (window as unknown as { webkitAudioContext?: AudioContextConstructor }).webkitAudioContext;
    if (!Constructor) return;
    const context = new Constructor();
    const now = context.currentTime;
    [523.25, 659.25, 783.99].forEach((frequency, index) => {
      const start = now + index * 0.16;
      const oscillator = context.createOscillator();
      const gain = context.createGain();
      oscillator.type = 'sine';
      oscillator.frequency.value = frequency;
      gain.gain.setValueAtTime(0.0001, start);
      gain.gain.exponentialRampToValueAtTime(0.1, start + 0.02);
      gain.gain.exponentialRampToValueAtTime(0.0001, start + 0.18);
      oscillator.connect(gain).connect(context.destination);
      oscillator.start(start);
      oscillator.stop(start + 0.2);
    });
    window.setTimeout(() => void context.close().catch(() => undefined), 1200);
  } catch {
    // 自动播放被拦截或音频设备不可用：通知卡片仍在，不阻塞结果查看。
  }
}

/** 页面隐藏时闪烁标题；回到页面立即恢复原标题，最多闪烁 20 秒后自停。 */
export function flashDocumentTitle(prefix: string): void {
  if (typeof document === 'undefined') return;
  const original = document.title;
  let timer = 0;
  let alternate = false;
  let remaining = 20;
  const stop = () => {
    window.clearInterval(timer);
    document.title = original;
    document.removeEventListener('visibilitychange', stop);
  };
  timer = window.setInterval(() => {
    if (!document.hidden || remaining-- <= 0) { stop(); return; }
    alternate = !alternate;
    document.title = alternate ? `${prefix} · ${original}` : original;
  }, 1000);
  document.addEventListener('visibilitychange', stop);
}

export function useBatchCompletionNotice<T extends BatchRunSnapshot>(
  runs: readonly T[] | undefined,
  onComplete: (run: T) => void
): void {
  const previous = useRef<Map<string, string> | undefined>(undefined);
  const callback = useRef(onComplete);
  useEffect(() => { callback.current = onComplete; }, [onComplete]);
  useEffect(() => {
    if (!runs) return;
    const snapshot = new Map(runs.map((run) => [run.runId, run.status]));
    const before = previous.current;
    previous.current = snapshot;
    if (!before) return;
    for (const run of runs) {
      const previousStatus = before.get(run.runId);
      if (previousStatus && ACTIVE_STATUSES.has(previousStatus) && !ACTIVE_STATUSES.has(run.status)) {
        callback.current(run);
      }
    }
  }, [runs]);
}
