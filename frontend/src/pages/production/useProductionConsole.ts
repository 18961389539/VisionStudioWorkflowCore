import { useCallback, useEffect, useRef, useState } from 'react';
import { apiFetch, isTimeoutError, readJsonResponse } from '../../services/apiClient';
import { production } from '../../services/endpoints';
import { getInitialLang } from '../../i18n';
import { isOperatorConsoleSnapshot, type OperatorConsoleSnapshot } from './productionConsole';

const text = (zh: string, en: string) => (getInitialLang() === 'en' ? en : zh);

/**
 * 独立生产运行界面的轮询钩子。
 *
 * - 只读快照：所有区域共享同一份数据，避免状态、良率、报警来自不同时刻；
 * - 失败不清空上一次快照：车间里“0 产量”比“数据过期”更危险，
 *   页面会明确标注最后更新时间；
 * - 页面隐藏时停止轮询、恢复可见时立即补读；前端关闭不影响后端生产循环。
 */
export function useProductionConsole(stationId?: string, intervalMs = 3_000) {
  const [snapshot, setSnapshot] = useState<OperatorConsoleSnapshot>();
  const [error, setError] = useState<string>();
  const [stale, setStale] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const [lastUpdatedAt, setLastUpdatedAt] = useState<Date>();
  const [visible, setVisible] = useState(() => (typeof document === 'undefined' ? true : !document.hidden));
  const active = useRef(false);
  const inFlight = useRef<AbortController | undefined>(undefined);

  useEffect(() => {
    if (typeof document === 'undefined') return;
    const onChange = () => setVisible(!document.hidden);
    document.addEventListener('visibilitychange', onChange);
    return () => document.removeEventListener('visibilitychange', onChange);
  }, []);

  const read = useCallback(async () => {
    if (!active.current || inFlight.current) return;
    const controller = new AbortController();
    inFlight.current = controller;
    setRefreshing(true);
    try {
      const response = await apiFetch(production.operatorConsole(stationId), { signal: controller.signal });
      const data: unknown = await readJsonResponse(response, {
        errorLabel: text('生产快照读取失败', 'Failed to read production snapshot'),
      });
      if (!isOperatorConsoleSnapshot(data))
        throw new Error(text('生产快照响应无效', 'Invalid production snapshot response'));
      if (controller.signal.aborted) return;
      setSnapshot(data);
      setError(undefined);
      setStale(false);
      setLastUpdatedAt(new Date());
    } catch (reason) {
      if (controller.signal.aborted) return;
      setStale(true);
      setError(isTimeoutError(reason)
        ? text('生产快照读取超时，正在重试。', 'Production snapshot timed out; retrying.')
        : reason instanceof Error
          ? reason.message
          : text('生产快照读取失败', 'Failed to read production snapshot'));
    } finally {
      if (inFlight.current === controller) inFlight.current = undefined;
      if (active.current) setRefreshing(false);
    }
  }, [stationId]);

  useEffect(() => {
    active.current = true;
    void read();
    const timer = visible ? window.setInterval(() => void read(), intervalMs) : undefined;
    return () => {
      active.current = false;
      window.clearInterval(timer);
      inFlight.current?.abort();
      inFlight.current = undefined;
    };
  }, [read, visible, intervalMs]);

  return { snapshot, error, stale, refreshing, lastUpdatedAt, refresh: read };
}