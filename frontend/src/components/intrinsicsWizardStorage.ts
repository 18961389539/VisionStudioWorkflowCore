export type CameraListItem = {
  id: string;
  name?: string;
  acquisition?: { acquisitionState?: string };
};

export type LastIntrinsicsSession = {
  sessionId: string;
  step: number;
  updatedAt: string;
  cameraId?: string;
  views: number;
  solved: boolean;
};

const LAST_SESSION_KEY = 'visionstudio.calibration.intrinsics.last-session';

export function stableJson(value: unknown): string {
  if (Array.isArray(value)) return `[${value.map(stableJson).join(',')}]`;
  if (value && typeof value === 'object') {
    const object = value as Record<string, unknown>;
    return `{${Object.keys(object).sort().map((key) => `${JSON.stringify(key)}:${stableJson(object[key])}`).join(',')}}`;
  }
  return JSON.stringify(value) ?? 'null';
}

export function readLastIntrinsicsSession(): LastIntrinsicsSession | undefined {
  try {
    const raw = window.localStorage.getItem(LAST_SESSION_KEY);
    if (!raw) return undefined;
    const parsed = JSON.parse(raw) as Partial<LastIntrinsicsSession>;
    return typeof parsed.sessionId === 'string' && parsed.sessionId.trim()
      && typeof parsed.step === 'number' && typeof parsed.updatedAt === 'string'
      && Number.isFinite(Date.parse(parsed.updatedAt))
      ? {
        sessionId: parsed.sessionId,
        step: parsed.step,
        updatedAt: parsed.updatedAt,
        cameraId: typeof parsed.cameraId === 'string' ? parsed.cameraId : undefined,
        views: typeof parsed.views === 'number' ? parsed.views : 0,
        solved: parsed.solved === true
      }
      : undefined;
  } catch {
    return undefined;
  }
}

export function writeLastIntrinsicsSession(value: LastIntrinsicsSession): void {
  try { window.localStorage.setItem(LAST_SESSION_KEY, JSON.stringify(value)); } catch { /* 本地存储不可用不影响标定 */ }
}

export function clearLastIntrinsicsSession(): void {
  try { window.localStorage.removeItem(LAST_SESSION_KEY); } catch { /* 忽略 */ }
}
