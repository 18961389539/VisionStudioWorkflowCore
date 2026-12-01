import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import OperatorHandoffBar from '../components/OperatorHandoffBar';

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
    const fetchMock = vi.fn(async () => ({ ok: true, json: async () => ({}) }) as Response);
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

  it('stores the shift handover note locally for the station', async () => {
    render(<OperatorHandoffBar stationId="line-1" />);
    fireEvent.click(screen.getByRole('button', { name: '交接班备注' }));
    fireEvent.change(screen.getByPlaceholderText(/记录设备异常/), { target: { value: '下一班检查光源亮度' } });
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));

    await waitFor(() => expect(localStorage.getItem('visionstudio.operator.handoff.line-1')).toContain('下一班检查光源亮度'));
    expect(screen.getAllByText(/下一班检查光源亮度/).length).toBeGreaterThan(0);
  });
});
