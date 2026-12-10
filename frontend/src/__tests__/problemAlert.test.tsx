import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import ProblemAlert from '../components/ProblemAlert';
import { problemFromPayload } from '../services/apiErrors';

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

describe('ProblemAlert', () => {
  it('shows the next step, folds technical details and copies the correlation id', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
    const problem = problemFromPayload({
      detail: 'PLC disconnected',
      title: 'Device unavailable',
      code: 'device_unavailable',
      correlationId: 'req-42'
    }, 'fallback', 503);

    const { container } = render(<ProblemAlert title="生产操作失败" problem={problem} />);

    expect(screen.getByText('PLC disconnected')).toBeTruthy();
    expect(screen.getByText(/请检查连接/)).toBeTruthy();
    expect(screen.getByText('Device unavailable')).toBeTruthy();
    expect(container.querySelector('details')?.open).toBe(false);

    fireEvent.click(screen.getByRole('button', { name: /复制/ }));
    await waitFor(() => expect(writeText).toHaveBeenCalledWith('req-42'));
    expect(await screen.findByText('已复制')).toBeTruthy();
  });

  it('keeps the retry action when provided', () => {
    const onRetry = vi.fn();
    const problem = problemFromPayload({ detail: 'offline' }, 'offline', 503);
    render(<ProblemAlert title="加载失败" problem={problem} onRetry={onRetry} />);
    fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
    expect(onRetry).toHaveBeenCalledTimes(1);
  });
});
