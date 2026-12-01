/**
 * 严重告警提示音（2026-12-01）。
 *
 * 车间大屏前不一定有人盯着告警数字，Critical 新增时必须能"听见"。
 * 只在新出现的严重告警上发声：首次拿到统计时以当前值为基线，不为历史告警补响；
 * 开关状态存本浏览器，现场可按班次静音。浏览器未授予自动播放权限时静默失败，
 * 不阻塞图表与确认操作。
 */
import { useCallback, useEffect, useRef, useState } from 'react';

const STORAGE_KEY = 'visionstudio.operator.alarmSound';
type AudioContextConstructor = new () => AudioContext;

function readEnabled(): boolean {
  try {
    return localStorage.getItem(STORAGE_KEY) !== 'off';
  } catch {
    return true;
  }
}

function audioContextConstructor(): AudioContextConstructor | undefined {
  if (typeof window === 'undefined') return undefined;
  return window.AudioContext
    ?? (window as unknown as { webkitAudioContext?: AudioContextConstructor }).webkitAudioContext;
}

function playCriticalTone(contextRef: { current?: AudioContext }): void {
  try {
    const Constructor = audioContextConstructor();
    if (!Constructor) return;
    const context = contextRef.current ?? new Constructor();
    contextRef.current = context;
    if (context.state === 'suspended') void context.resume().catch(() => undefined);

    const now = context.currentTime;
    [880, 660].forEach((frequency, index) => {
      const start = now + index * 0.22;
      const oscillator = context.createOscillator();
      const gain = context.createGain();
      oscillator.type = 'sine';
      oscillator.frequency.value = frequency;
      gain.gain.setValueAtTime(0.0001, start);
      gain.gain.exponentialRampToValueAtTime(0.12, start + 0.02);
      gain.gain.exponentialRampToValueAtTime(0.0001, start + 0.16);
      oscillator.connect(gain).connect(context.destination);
      oscillator.start(start);
      oscillator.stop(start + 0.18);
    });
  } catch {
    // 自动播放被拦截或音频设备不可用：提示音是增强信息，不能影响告警处置。
  }
}

export function useCriticalAlarmSound(criticalCount: number | undefined) {
  const [enabled, setEnabled] = useState(readEnabled);
  const previousCount = useRef<number | undefined>(undefined);
  const contextRef = useRef<AudioContext | undefined>(undefined);

  useEffect(() => {
    if (criticalCount === undefined) return;
    const previous = previousCount.current;
    previousCount.current = criticalCount;
    if (previous === undefined || criticalCount <= previous || !enabled) return;
    playCriticalTone(contextRef);
  }, [criticalCount, enabled]);

  useEffect(() => () => {
    void contextRef.current?.close().catch(() => undefined);
  }, []);

  const toggle = useCallback(() => {
    setEnabled((current) => {
      const next = !current;
      try {
        localStorage.setItem(STORAGE_KEY, next ? 'on' : 'off');
      } catch {
        // 隐私模式禁用存储时只影响持久化，不阻止本次会话的开关。
      }
      return next;
    });
  }, []);

  return { enabled, toggle };
}
