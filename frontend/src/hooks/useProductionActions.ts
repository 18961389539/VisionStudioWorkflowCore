import { useEffect, useRef, useState } from 'react';
import { formatProblemForToast, responseProblem } from '../services/apiErrors';
import { getInitialLang } from '../i18n';
import { apiFetch, readJsonResponse } from '../services/apiClient';

type Messages = { success: (text: string) => unknown; error: (text: string) => unknown };
type Action = {
  url: string; action: string; method?: string; body?: unknown; headers?: Record<string, string>;
  timeoutMs?: number; successMessage: string;
  onSuccess?: (data: unknown, response: Response) => { error: string } | void;
};
type Result = { ok: true } | { ok: false; error: string; cancelled?: boolean };

const text = (zh: string, en: string) => ({ zh, en });

/** 重复动作同步互斥；停止可在其它动作等待期间发出。所有写请求有期限且不自动重放。 */
export function useProductionActions(open: boolean, messages: Messages, refresh: () => void) {
  const [busy, setBusy] = useState<ReadonlySet<string>>(new Set());
  const [error, setError] = useState<string>();
  const active = useRef(false);
  const requests = useRef(new Map<string, AbortController>());
  const runtimeGeneration = useRef(0);
  useEffect(() => {
    const activeRequests = requests.current;
    active.current = open;
    setBusy(new Set());
    setError(undefined);
    return () => {
      active.current = false;
      for (const controller of activeRequests.values()) controller.abort();
      activeRequests.clear();
    };
  }, [open]);

  const call = async ({ url, method = 'POST', body, headers, timeoutMs = 20_000, successMessage, action, onSuccess }: Action): Promise<Result> => {
    if (!active.current || requests.current.has(action)
      || (action === 'start' && requests.current.has('save')) || (action === 'save' && requests.current.has('start'))) {
      return { ok: false, cancelled: true, error: '操作正在进行，请等待结果。' };
    }
    const controller = new AbortController();
    const runtimeAction = ['start', 'stop', 'recover', 'resolve'].includes(action);
    const generation = runtimeAction ? ++runtimeGeneration.current : runtimeGeneration.current;
    requests.current.set(action, controller);
    setBusy(new Set(requests.current.keys()));
    setError(undefined);
    const owns = () => active.current && requests.current.get(action) === controller;
    const superseded = () => runtimeAction && generation !== runtimeGeneration.current;
    const timeout = setTimeout(() => controller.abort(), timeoutMs);
    try {
      const response = await apiFetch(url, {
        method, signal: controller.signal,
        headers: body === undefined ? headers : { 'Content-Type': 'application/json', ...headers },
        body: body === undefined ? undefined : JSON.stringify(body),
      });
      if (!owns() || superseded()) return { ok: false, cancelled: true, error: '操作已失效。' };
      if (!response.ok) {
        const problem = await responseProblem(response, `操作失败（HTTP ${response.status}）`);
        if (!owns() || superseded()) return { ok: false, cancelled: true, error: '操作已失效。' };
        if (response.status >= 500) {
          problem.nextStep = text(
            `${problem.nextStep.zh} 结果未确认，请核对生产状态或配置后再操作。`,
            `${problem.nextStep.en} The result is unconfirmed; check the production state or configuration before retrying.`
          );
        }
        const detail = formatProblemForToast(problem, getInitialLang());
        setError(detail);
        messages.error(detail);
        refresh();
        return { ok: false, error: detail };
      }
      const data: unknown = response.status === 204 ? undefined : await readJsonResponse<unknown>(response, { errorLabel: '操作失败' });
      if (!owns() || superseded()) return { ok: false, cancelled: true, error: '操作已失效。' };
      if (controller.signal.aborted) throw new Error('请求超时');
      const outcome = onSuccess?.(data, response);
      if (outcome) {
        setError(outcome.error);
        messages.error(outcome.error);
        refresh();
        return { ok: false, error: outcome.error };
      }
      messages.success(successMessage);
      refresh();
      return { ok: true };
    } catch (reason) {
      if (!owns() || superseded()) return { ok: false, cancelled: true, error: '操作已失效。' };
      const text = `操作结果未确认，请核对生产状态或配置后再操作。${controller.signal.aborted ? '（请求超时）' : reason instanceof Error ? `（${reason.message}）` : ''}`;
      setError(text);
      messages.error(text);
      refresh();
      return { ok: false, error: text };
    } finally {
      clearTimeout(timeout);
      if (requests.current.get(action) === controller) {
        requests.current.delete(action);
        if (active.current) setBusy(new Set(requests.current.keys()));
      }
    }
  };
  return { busy, error, call };
}
