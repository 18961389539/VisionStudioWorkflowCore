import { beforeEach, describe, expect, it, vi } from 'vitest';
import { apiErrorMessage, parseProblemMessage, problemFromPayload, responseErrorMessage } from '../services/apiErrors';

beforeEach(() => { localStorage.clear(); });

describe('API error presentation', () => {
  it('maps known business codes to a next step while keeping the specific reason', () => {
    const message = apiErrorMessage({ detail: 'PLC disconnected', code: 'device_unavailable', correlationId: 'req-42' }, 'fallback', 'zh');
    expect(message).toContain('PLC disconnected');
    expect(message).toContain('请检查连接');
    expect(message).toContain('req-42');
  });

  it('keeps unknown codes raw and preserves code and correlation id', () => {
    const message = apiErrorMessage({ detail: 'PLC disconnected', title: 'Request failed', code: 'DEVICE_OFFLINE', correlationId: 'req-42' }, 'fallback', 'zh');
    expect(message).toContain('PLC disconnected');
    expect(message).toContain('DEVICE_OFFLINE');
    expect(message).toContain('关联号 req-42');
  });

  it('falls back to the HTTP status when no business code is present', () => {
    const problem = problemFromPayload({ detail: 'gateway down' }, '操作失败', 503);
    expect(problem.whatHappened.zh).toBe('gateway down');
    expect(problem.nextStep.zh).toContain('请检查连接');
    expect(problem.status).toBe(503);
  });

  it('parses technical metadata out of an existing message and fills the next step', () => {
    const problem = parseProblemMessage('读取标定资产失败（HTTP 503）');
    expect(problem.whatHappened.zh).toBe('读取标定资产失败');
    expect(problem.nextStep.zh).toContain('请检查连接');
    expect(problem.status).toBe(503);
  });

  it('parses code and correlation id from an existing message', () => {
    const problem = parseProblemMessage('stop first（locked · 关联号 run-trace）');
    expect(problem.whatHappened.zh).toBe('stop first');
    expect(problem.code).toBe('locked');
    expect(problem.correlationId).toBe('run-trace');
  });

  it('does not split ordinary parentheses that are not metadata', () => {
    const problem = parseProblemMessage('相机未连接（请检查网线）');
    expect(problem.whatHappened.zh).toBe('相机未连接（请检查网线）');
    expect(problem.correlationId).toBeUndefined();
  });

  it('uses a readable fallback for non-JSON error responses', async () => {
    const response = { json: vi.fn().mockRejectedValue(new Error('invalid json')) } as unknown as Response;
    await expect(responseErrorMessage(response, '操作失败')).resolves.toContain('操作失败');
  });
});
