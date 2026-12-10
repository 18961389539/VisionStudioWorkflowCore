/**
 * 版本变更提示（2026-12-10）：应用升级后给一次"看帮助/知道了"，不反复打扰。
 * 只记录上次启动版本；不采集用户身份或使用数据。
 */
import { useCallback, useEffect, useState } from 'react';
import { APP_VERSION } from '../domain/version';

const VERSION_KEY = 'visionstudio.lastVersion';

export function useVersionNotice() {
  const [previousVersion, setPreviousVersion] = useState<string>();

  useEffect(() => {
    try {
      const last = window.localStorage.getItem(VERSION_KEY);
      if (last && last !== APP_VERSION) setPreviousVersion(last);
      window.localStorage.setItem(VERSION_KEY, APP_VERSION);
    } catch {
      /* 存储不可用时不提示，不影响启动 */
    }
  }, []);

  const dismiss = useCallback(() => setPreviousVersion(undefined), []);
  return { previousVersion, dismiss };
}
