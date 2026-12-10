/**
 * 上手引导进度（2026-12-01，2026-12-10 改为三态证据）。
 *
 * 引导卡片此前把"任意已注册设备 / 任意已发布配方"当成当前工作流的进度。
 * 现在只回答三类事实：
 * - 当前工作流引用的设备是否都存在；
 * - 当前工作流是否已经发布过同名配方；
 * - 接口失败时为"状态未知"，不能当成未完成，也不能当成已完成。
 */
import { useCallback, useEffect, useRef, useState } from 'react';
import { apiJson } from '../services/apiClient';
import { apiUrl } from '../services/endpoints';

/** true=已具备，false=未具备，unknown=读不到，na=当前工作流不依赖。 */
export type ProgressEvidence = boolean | 'unknown' | 'na';

export type OnboardingProgress = {
  started: boolean;
  devicesReady: ProgressEvidence;
  parametersTuned: boolean;
  validated: boolean;
  published: ProgressEvidence;
  loading?: boolean;
  /** 重新核对设备与发布状态（状态未知时使用）。 */
  retry?: () => void;
};

export type ReferencedDevices = { cameras: string[]; devices: string[]; robots: string[] };

type BackendProgress = Pick<OnboardingProgress, 'devicesReady' | 'published' | 'loading' | 'retry'>;

async function readJson(url: string, signal: AbortSignal): Promise<unknown[] | undefined> {
  try {
    const data = await apiJson<unknown>(url, { signal, timeoutMs: 5_000, errorLabel: '读取引导进度失败' });
    return Array.isArray(data) ? data : undefined;
  } catch {
    return undefined;
  }
}

const idOf = (item: unknown): string | undefined => {
  if (!item || typeof item !== 'object') return undefined;
  const id = (item as { id?: unknown }).id;
  return typeof id === 'string' ? id : undefined;
};

function missingIds(referenced: string[], loaded: unknown[] | undefined): ProgressEvidence {
  if (loaded === undefined) return 'unknown';
  const ids = new Set(loaded.map(idOf).filter(Boolean));
  return referenced.every((id) => ids.has(id));
}

export function useOnboardingProgress(
  enabled: boolean,
  workflowName: string,
  referenced: ReferencedDevices
): BackendProgress {
  const [progress, setProgress] = useState<BackendProgress>({
    devicesReady: 'unknown', published: 'unknown', loading: false
  });
  const [attempt, setAttempt] = useState(0);
  const retry = useCallback(() => setAttempt((value) => value + 1), []);
  // 引用集合每次渲染都是新数组：用内容键触发重查，effect 内读最新值，避免拖拽节点导致反复请求。
  const referencedRef = useRef(referenced);
  referencedRef.current = referenced;
  const referencedKey = `${referenced.cameras.join('\u0001')}|${referenced.devices.join('\u0001')}|${referenced.robots.join('\u0001')}`;

  useEffect(() => {
    if (!enabled) return;
    const controller = new AbortController();
    setProgress((previous) => ({ ...previous, loading: true }));
    void (async () => {
      const current = referencedRef.current;
      const [cameras, devices, robots, jobs] = await Promise.all([
        readJson(apiUrl('cameras'), controller.signal),
        readJson(apiUrl('devices'), controller.signal),
        readJson(apiUrl('robots'), controller.signal),
        readJson(apiUrl('jobs'), controller.signal)
      ]);
      if (controller.signal.aborted) return;
      const referencedCount = current.cameras.length + current.devices.length + current.robots.length;
      let devicesReady: ProgressEvidence;
      if (referencedCount === 0) {
        // 无设备依赖是"不适用"，不是"已完成"；也不把读不到状态当成不适用。
        devicesReady = 'na';
      } else {
        const evidence = [
          current.cameras.length ? missingIds(current.cameras, cameras) : true,
          current.devices.length ? missingIds(current.devices, devices) : true,
          current.robots.length ? missingIds(current.robots, robots) : true,
        ];
        devicesReady = evidence.includes(false) ? false : evidence.includes('unknown') ? 'unknown' : true;
      }
      const published: ProgressEvidence = jobs === undefined
        ? 'unknown'
        : jobs.some((job) => Boolean(job && typeof job === 'object'
          && String((job as { name?: unknown }).name ?? '') === workflowName
          && Number((job as { publishedVersion?: unknown }).publishedVersion) > 0));
      setProgress({ devicesReady, published, loading: false, retry });
    })();
    return () => controller.abort();
  }, [enabled, workflowName, referencedKey, attempt, retry]);

  return progress;
}
