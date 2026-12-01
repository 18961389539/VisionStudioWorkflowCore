/**
 * 上手引导进度（2026-12-01）。
 *
 * 引导卡片此前是固定五步清单，不知道用户已经走到哪一步。这里从现有接口读取
 * "是否已注册设备 / 是否已发布配方"，其余步骤（已有节点、已保存、已校验）
 * 由编辑器自身的状态传入；任何一个接口失败都只视为"未完成"，不阻断引导。
 */
import { useEffect, useState } from 'react';
import { apiFetch } from './apiClient';
import { apiUrl } from './endpoints';

export type OnboardingProgress = {
  started: boolean;
  devicesReady: boolean;
  parametersTuned: boolean;
  validated: boolean;
  published: boolean;
  loading?: boolean;
};

type BackendProgress = Pick<OnboardingProgress, 'devicesReady' | 'published' | 'loading'>;

async function readJson(url: string, signal: AbortSignal): Promise<unknown> {
  try {
    const response = await apiFetch(url, { signal, timeoutMs: 5_000 });
    return response.ok ? await response.json() : undefined;
  } catch {
    return undefined;
  }
}

const hasItems = (value: unknown) => Array.isArray(value) && value.length > 0;

export function useOnboardingProgress(enabled: boolean): BackendProgress {
  const [progress, setProgress] = useState<BackendProgress>({ devicesReady: false, published: false, loading: false });
  useEffect(() => {
    if (!enabled) return;
    const controller = new AbortController();
    setProgress((previous) => ({ ...previous, loading: true }));
    void (async () => {
      const [cameras, devices, robots, jobs] = await Promise.all([
        readJson(apiUrl('cameras'), controller.signal),
        readJson(apiUrl('devices'), controller.signal),
        readJson(apiUrl('robots'), controller.signal),
        readJson(apiUrl('jobs'), controller.signal)
      ]);
      if (controller.signal.aborted) return;
      const published = Array.isArray(jobs) && jobs.some((job) => Boolean(job && typeof job === 'object'
        && Number((job as { publishedVersion?: unknown }).publishedVersion) > 0));
      setProgress({
        devicesReady: hasItems(cameras) || hasItems(devices) || hasItems(robots),
        published,
        loading: false
      });
    })();
    return () => controller.abort();
  }, [enabled]);
  return progress;
}
