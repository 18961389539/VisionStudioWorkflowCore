import { act, cleanup, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useCriticalAlarmSound } from '../hooks/useCriticalAlarmSound';

const start = vi.fn();
const stop = vi.fn();

class FakeAudioContext {
  state = 'running';
  currentTime = 0;
  destination = {};
  resume = vi.fn(async () => undefined);
  close = vi.fn(async () => undefined);
  createOscillator() {
    return { type: 'sine', frequency: { value: 0 }, connect: (node: unknown) => node, start, stop };
  }
  createGain() {
    return {
      gain: { setValueAtTime: vi.fn(), exponentialRampToValueAtTime: vi.fn() },
      connect: (node: unknown) => node
    };
  }
}

beforeEach(() => {
  start.mockClear();
  stop.mockClear();
  localStorage.clear();
  vi.stubGlobal('AudioContext', FakeAudioContext);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('严重告警提示音', () => {
  it('只在严重告警数量上升时发声，首次读取不补响', () => {
    const { rerender } = renderHook(({ count }) => useCriticalAlarmSound(count), { initialProps: { count: 0 } });
    expect(start).not.toHaveBeenCalled();

    rerender({ count: 1 });
    expect(start).toHaveBeenCalledTimes(2); // 两声短提示
    expect(stop).toHaveBeenCalledTimes(2);

    rerender({ count: 1 });
    expect(start).toHaveBeenCalledTimes(2); // 数量不变不重复响
  });

  it('关闭后不再发声，并记住关闭状态', () => {
    const { result, rerender } = renderHook(({ count }) => useCriticalAlarmSound(count), { initialProps: { count: 0 } });
    act(() => result.current.toggle());
    expect(result.current.enabled).toBe(false);
    expect(localStorage.getItem('visionstudio.operator.alarmSound')).toBe('off');

    rerender({ count: 1 });
    expect(start).not.toHaveBeenCalled();
  });
});
