import { renderHook } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { useBatchCompletionNotice } from '../hooks/useBatchCompletionNotice';

type Run = { runId: string; status: string };

describe('批量任务完成提醒', () => {
  it('首次快照只建立基线，运行中的批次结束后提醒一次', () => {
    const onComplete = vi.fn();
    const { rerender } = renderHook(
      ({ runs }: { runs: Run[] }) => useBatchCompletionNotice(runs, onComplete),
      { initialProps: { runs: [{ runId: 'old', status: 'Completed' }] } }
    );
    expect(onComplete).not.toHaveBeenCalled();

    rerender({ runs: [{ runId: 'old', status: 'Completed' }, { runId: 'live', status: 'Running' }] });
    expect(onComplete).not.toHaveBeenCalled();

    rerender({ runs: [{ runId: 'old', status: 'Completed' }, { runId: 'live', status: 'Completed' }] });
    expect(onComplete).toHaveBeenCalledTimes(1);
    expect(onComplete).toHaveBeenCalledWith({ runId: 'live', status: 'Completed' });

    rerender({ runs: [{ runId: 'old', status: 'Completed' }, { runId: 'live', status: 'Completed' }] });
    expect(onComplete).toHaveBeenCalledTimes(1);
  });

  it('失败与取消同样提醒，历史终态批次不补报', () => {
    const onComplete = vi.fn();
    const { rerender } = renderHook(
      ({ runs }: { runs: Run[] }) => useBatchCompletionNotice(runs, onComplete),
      { initialProps: { runs: [{ runId: 'a', status: 'Failed' }, { runId: 'b', status: 'Queued' }] } }
    );
    expect(onComplete).not.toHaveBeenCalled();

    rerender({ runs: [{ runId: 'a', status: 'Failed' }, { runId: 'b', status: 'Cancelled' }] });
    expect(onComplete).toHaveBeenCalledWith({ runId: 'b', status: 'Cancelled' });
  });
});
