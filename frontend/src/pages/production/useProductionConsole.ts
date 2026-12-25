import { useCallback, useEffect, useRef, useState } from 'react';
import { apiFetch, isTimeoutError, readJsonResponse } from '../../services/apiClient';
import { production } from '../../services/endpoints';
import { useI18n } from '../../i18n/provider';
import { isOperatorConsoleSnapshot, type OperatorConsoleSnapshot, type ProductionConsoleState } from './productionConsole';

export function adaptiveIntervalMs(state: ProductionConsoleState | undefined, baseMs = 3_000): number {
  if (state === 'Running' || state === 'Starting' || state === 'Stopping' || state === 'Recovering') {
    return Math.min(baseMs, 1_500);
  }
  if (state === 'Stopped' || state === 'Faulted') {
    return Math.max(baseMs, 5_000);
  }
  return baseMs;
}

/**
 * 独立生产运行界面的轮询钩子。
 *
 * - 只读快照：所有区域共享同一份数据，避免状态、良率、报警来自不同时刻；
 * - 失败不清空上一次快照：车间里“0 产量”比“数据过期”更危险，
 *   页面会明确标注最后更新时间；
 * - 自适应节流：运行中缩短轮询间隔，停机/故障时放宽间隔，支持手动暂停；
 * - 页面隐藏时停止轮询、恢复可见时立即补读；前端关闭不影响后端生产循环。
 */
export function useProductionConsole(stationId?: string, intervalMs = 3_000) {
  const { lang } = useI18n();
  const langRef = useRef(lang);
  langRef.current = lang;
  const text = useCallback((zh: string, en: string) => (langRef.current === 'en' ? en : zh), []);

  const [snapshot, setSnapshot] = useState<OperatorConsoleSnapshot>();
  const [error, setError] = useState<string>();
  const [stale, setStale] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const [paused, setPaused] = useState(false);
  const [lastUpdatedAt, setLastUpdatedAt] = useState<Date>();
  const [visible, setVisible] = useState(() => (typeof document === 'undefined' ? true : !document.hidden));
  const active = useRef(false);
  const inFlight = useRef<AbortController | undefined>(undefined);
  const prevStationRef = useRef(stationId);
  const effectiveIntervalMs = adaptiveIntervalMs(snapshot?.status.state, intervalMs);

  // 切换工位时立即清空上一工位的快照与过期状态，避免短暂错看旧工位数据。
  useEffect(() => {
    if (prevStationRef.current === stationId) return;
    prevStationRef.current = stationId;
    setSnapshot(undefined);
    setError(undefined);
    setStale(false);
    setLastUpdatedAt(undefined);
  }, [stationId]);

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
  }, [stationId, text]);

  useEffect(() => {
    active.current = true;
    if (!paused && visible) void read();
    const timer = visible && !paused
      ? window.setInterval(() => void read(), effectiveIntervalMs)
      : undefined;
    return () => {
      active.current = false;
      window.clearInterval(timer);
      inFlight.current?.abort();
      inFlight.current = undefined;
    };
  }, [read, visible, paused, effectiveIntervalMs]);

  return { snapshot, error, stale, refreshing, lastUpdatedAt, paused, setPaused, effectiveIntervalMs, refresh: read };
}