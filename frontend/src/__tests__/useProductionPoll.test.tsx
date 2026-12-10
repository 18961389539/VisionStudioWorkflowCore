import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useProductionPoll } from '../hooks/useProductionPoll';

/** jsdom 的 document.hidden 是只读 getter，逐用例覆盖后必须还原，否则会污染同文件后续用例。 */
function setHidden(hidden: boolean) {
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => hidden });
  document.dispatchEvent(new Event('visibilitychange'));
}

beforeEach(() => { vi.useFakeTimers(); });
afterEach(() => {
  vi.useRealTimers();
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => false });
});

describe('useProductionPoll', () => {
  it('polls on the given interval while the page is visible', async () => {
    const read = vi.fn(async () => 'value');
    const { result } = renderHook(() => useProductionPoll(read, true, 5_000));

    await act(async () => { await vi.advanceTimersByTimeAsync(0); });
    expect(read).toHaveBeenCalledTimes(1);
    expect(result.current.data).toBe('value');

    await act(async () => { await vi.advanceTimersByTimeAsync(5_000); });
    expect(read).toHaveBeenCalledTimes(2);
  });

  it('stops polling while the page is hidden and refetches once when it becomes visible again', async () => {
    const read = vi.fn(async () => 'value');
    renderHook(() => useProductionPoll(read, true, 5_000));

    await act(async () => { await vi.advanceTimersByTimeAsync(0); });
    expect(read).toHaveBeenCalledTimes(1);

    // 切到后台：不应再有任何请求（这个 hook 有 5 个使用点，4–10 s 各一档）
    await act(async () => { setHidden(true); await vi.advanceTimersByTimeAsync(1); });
    const afterHide = read.mock.calls.length;
    await act(async () => { await vi.advanceTimersByTimeAsync(30_000); });
    expect(read.mock.calls.length).toBe(afterHide);

    // 回到前台：立刻补一次，而不是等下一个间隔
    await act(async () => { setHidden(false); await vi.advanceTimersByTimeAsync(0); });
    expect(read.mock.calls.length).toBe(afterHide + 1);
  });

  it('does not poll while disabled', async () => {
    const read = vi.fn(async () => 'value');
    const { result } = renderHook(() => useProductionPoll(read, false, 5_000));

    await act(async () => { await vi.advanceTimersByTimeAsync(20_000); });
    expect(read).not.toHaveBeenCalled();
    expect(result.current.refreshing).toBe(false);
  });

  it('clears the loading flag when polling is suspended by a hidden page', async () => {
    let resolve!: (value: string) => void;
    const read = vi.fn(() => new Promise<string>((r) => { resolve = r; }));
    const { result } = renderHook(() => useProductionPoll(read, true, 5_000));

    await act(async () => { await vi.advanceTimersByTimeAsync(0); });
    expect(result.current.refreshing).toBe(true);

    // 请求还没回来就切到后台：不能把 loading 留在转圈状态
    await act(async () => { setHidden(true); await vi.advanceTimersByTimeAsync(0); });
    expect(result.current.refreshing).toBe(false);
    resolve('late');
  });
});
