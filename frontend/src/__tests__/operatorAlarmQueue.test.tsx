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

function response(data: unknown): Response {
  return {
    ok: true,
    status: 200,
    headers: new Headers({ 'X-Total-Count': String(Array.isArray(data) ? data.length : 0) }),
    json: async () => data
  } as Response;
}

beforeEach(() => {
  vi.stubGlobal('matchMedia', () => ({
    matches: false, media: '', onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  }));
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
});
