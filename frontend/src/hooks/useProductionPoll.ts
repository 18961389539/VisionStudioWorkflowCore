import { useCallback, useEffect, useRef, useState } from 'react';
import { isTimeoutError } from '../services/apiClient';
import { runTimedAbortable } from '../services/requestTimeout';

export function useProductionPoll<T>(read: (signal: AbortSignal) => Promise<T>, enabled = true, intervalMs = 5_000) {
  const [data, setData] = useState<T>();
  const [error, setError] = useState<string>();
  const [refreshing, setRefreshing] = useState(enabled);
  const [generation, setGeneration] = useState(0);
  // 页面不可见时停轮询（2026-12-02）：生产页面有 5 个轮询点（4–10 s 各一档），
  // 工程师切到别的标签页或最小化窗口后仍在空转，且与告警推送叠加成重复请求。
  // 恢复可见时 effect 会重跑一次，等于立刻拉一次最新数据。
  const [visible, setVisible] = useState(() => (typeof document === 'undefined' ? true : !document.hidden));
  const lifecycle = useRef<AbortController | undefined>(undefined);
  const readRef = useRef(read);
  readRef.current = read;

  useEffect(() => {
    if (typeof document === 'undefined') return;
    const onVisibilityChange = () => setVisible(!document.hidden);
    document.addEventListener('visibilitychange', onVisibilityChange);
    return () => document.removeEventListener('visibilitychange', onVisibilityChange);
  }, []);

  const refresh = useCallback(() => {
    if (!enabled) return;
    lifecycle.current?.abort();
    setRefreshing(true);
    setGeneration((value) => value + 1);
  }, [enabled]);

  useEffect(() => {
    if (!enabled || !visible) {
      // 挂起时不能留 loading 态，否则页面恢复前 UI 一直转圈。
      setRefreshing(false);
      return;
    }
    const controller = new AbortController();
    lifecycle.current = controller;
    let next: ReturnType<typeof setTimeout> | undefined;
    const poll = async () => {
      try {
        const latest = await runTimedAbortable(controller.signal, 5_000, (signal) => readRef.current(signal));
        if (controller.signal.aborted) return;
        setData(latest);
        setError(undefined);
      } catch (reason) {
        if (!controller.signal.aborted) {
          setError(isTimeoutError(reason) ? '读取超时' : reason instanceof Error ? reason.message : '读取失败');
        }
      } finally {
        if (!controller.signal.aborted) {
          setRefreshing(false);
          next = setTimeout(() => void poll(), intervalMs);
        }
      }
    };
    void poll();
    return () => {
      controller.abort();
      clearTimeout(next);
      if (lifecycle.current === controller) lifecycle.current = undefined;
    };
  }, [enabled, visible, generation, intervalMs]);

  return { data, error, refresh, refreshing };
}
