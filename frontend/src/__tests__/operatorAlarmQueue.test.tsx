import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import OperatorAlarmQueue from '../components/OperatorAlarmQueue';

const alarm = {
  id: 'alarm-1',
  code: 'PROD-FAULTED',
  severity: 'Critical',
  source: 'ProductionRuntime:line-a',
  message: '产线故障停机',
  active: true,
  acknowledged: false,
  raisedAt: '2026-12-01T08:00:00+00:00',
  occurrenceCount: 1
};

const moreAlarms = Array.from({ length: 5 }, (_, index) => ({
  ...alarm,
  id: `alarm-${index + 1}`,
  message: `告警 ${index + 1}`
}));

function response(data: unknown, total = Array.isArray(data) ? data.length : 0): Response {
  return {
    ok: true,
    status: 200,
    headers: new Headers({ 'X-Total-Count': String(total) }),
    json: async () => data
  } as Response;
}

beforeEach(() => {
  vi.stubGlobal('matchMedia', () => ({
    matches: false, media: '', onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  }));
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  vi.stubGlobal('fetch', vi.fn(async () => response([alarm])));
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('操作员待确认告警', () => {
  it('直接展示处置建议与责任角色', async () => {
    render(<OperatorAlarmQueue onAcknowledge={vi.fn(async () => ({ ok: true }))} busy={new Set()} />);

    await waitFor(() => expect(screen.getByText(/产线已进入故障保护/)).toBeTruthy());
    expect(screen.getByText(/责任角色：/)).toBeTruthy();
  });

  it('确认按钮把告警 ID 交给调用方', async () => {
    const onAcknowledge = vi.fn(async () => ({ ok: true }));
    render(<OperatorAlarmQueue onAcknowledge={onAcknowledge} busy={new Set()} />);

    const button = await screen.findByRole('button', { name: /确认告警/ });
    fireEvent.click(button);
    await waitFor(() => expect(onAcknowledge).toHaveBeenCalledWith(alarm.id));
  });

  it('可以展开查看全部待确认告警', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const take = Number(new URL(url, 'http://localhost').searchParams.get('take') ?? '3');
      return response(moreAlarms.slice(0, take), moreAlarms.length);
    }));
    render(<OperatorAlarmQueue onAcknowledge={vi.fn(async () => ({ ok: true }))} busy={new Set()} />);

    expect(await screen.findByText('告警 1')).toBeTruthy();
    expect(screen.queryByText('告警 4')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: /查看全部 5 条/ }));

    expect(await screen.findByText('告警 4')).toBeTruthy();
    expect(screen.getByText('告警 5')).toBeTruthy();
  });

  it('确认后 2 分钟内提供撤销入口，并交回调用方', async () => {
    const onAcknowledge = vi.fn(async () => ({ ok: true }));
    const onUndoAcknowledge = vi.fn(async () => ({ ok: true }));
    render(<OperatorAlarmQueue onAcknowledge={onAcknowledge} onUndoAcknowledge={onUndoAcknowledge} busy={new Set()} />);

    fireEvent.click(await screen.findByRole('button', { name: /确认告警/ }));
    await waitFor(() => expect(onAcknowledge).toHaveBeenCalledWith(alarm.id));
    expect(await screen.findByText('最近确认（2 分钟内可撤销）')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: /撤\s*销/ }));
    fireEvent.click(await screen.findByRole('button', { name: '撤销确认' }));

    await waitFor(() => expect(onUndoAcknowledge).toHaveBeenCalledWith(alarm.id));
  });
});
