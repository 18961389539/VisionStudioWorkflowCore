import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import OperatorHandoffBar from '../components/OperatorHandoffBar';

const json = (data: unknown, status = 200) => ({
  ok: status >= 200 && status < 300,
  status,
  headers: new Headers({ 'Content-Type': 'application/json' }),
  json: async () => data
}) as Response;

beforeEach(() => {
  localStorage.clear();
  vi.stubGlobal('matchMedia', () => ({
    matches: false, media: '', onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  }));
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
});

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('OperatorHandoffBar', () => {
  it('calls the engineer through the alarm endpoint and can mark it resolved', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.startsWith('/api/production/handoff-notes')) return json([]);
      return json({});
    });
    vi.stubGlobal('fetch', fetchMock);
    const onCalled = vi.fn();
    render(<OperatorHandoffBar stationId="line-1" onCalled={onCalled} />);

    fireEvent.click(screen.getByRole('button', { name: '呼叫工程师' }));
    fireEvent.change(screen.getByPlaceholderText(/3 号相机/), { target: { value: '相机 3 掉线' } });
    fireEvent.click(screen.getByRole('button', { name: /发送呼叫/ }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/alarms/operator-call', expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({ message: '相机 3 掉线', stationId: 'line-1' })
    })));
    expect((await screen.findAllByText('已呼叫工程师，等待处理')).length).toBeGreaterThan(0);
    expect(onCalled).toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: '标记已处理' }));
    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/alarms/operator-call/resolve', expect.objectContaining({
      method: 'POST', body: JSON.stringify({ stationId: 'line-1' })
    })));
  });

  it('persists the shift handover note on the station', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.startsWith('/api/production/handoff-notes') && init?.method === 'POST') {
        const body = JSON.parse(String(init.body)) as { stationId: string; note: string; shift?: string };
        return json({ id: 'note-1', stationId: body.stationId, note: body.note, shift: body.shift, createdBy: 'operator-1', createdAt: '2026-12-11T08:00:00Z' });
      }
      if (url.startsWith('/api/production/handoff-notes')) return json([]);
      return json({});
    });
    vi.stubGlobal('fetch', fetchMock);
    render(<OperatorHandoffBar stationId="line-1" />);

    fireEvent.click(await screen.findByRole('button', { name: '交接班备注' }));
    fireEvent.change(screen.getByPlaceholderText(/班次/), { target: { value: '白班' } });
    fireEvent.change(screen.getByPlaceholderText(/记录设备异常/), { target: { value: '下一班检查光源亮度' } });
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/production/handoff-notes', expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({ stationId: 'line-1', note: '下一班检查光源亮度', shift: '白班' })
    })));
    expect((await screen.findAllByText(/下一班检查光源亮度/)).length).toBeGreaterThan(0);
    expect(screen.getByText(/operator-1/)).toBeTruthy();
  });

  it('falls back to local storage and flags the note as unsynced when the backend fails', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.startsWith('/api/production/handoff-notes')) return json({ detail: 'backend down' }, init?.method === 'POST' ? 503 : 500);
      return json({});
    }));
    render(<OperatorHandoffBar stationId="line-1" />);

    fireEvent.click(await screen.findByRole('button', { name: '交接班备注' }));
    fireEvent.change(screen.getByPlaceholderText(/记录设备异常/), { target: { value: '本机暂存备注' } });
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));

    await waitFor(() => expect(localStorage.getItem('visionstudio.operator.handoff.line-1')).toContain('本机暂存备注'));
    expect(await screen.findByText('交接班备注未同步')).toBeTruthy();
    expect(screen.getByText(/（未同步）/)).toBeTruthy();
  });
});
