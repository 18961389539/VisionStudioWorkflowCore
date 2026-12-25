import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  ApiError, apiFetch, apiJson, apiJsonResult, isAbortError, isTimeoutError,
  apiFetchDeduped, cancelDedupedRequest, cachedGet, invalidateCache, RequestToken, clearDedupedRequests,
  createIdempotencyKey, DEFAULT_TIMEOUT_MS, DEFAULT_WRITE_TIMEOUT_MS, NO_TIMEOUT
} from '../services/apiClient';

function abortableFetch() {
  return vi.fn((_input: RequestInfo | URL, init?: RequestInit) => new Promise<Response>((_resolve, reject) => {
    const signal = init?.signal;
    if (!signal) return;
    if (signal.aborted) reject(signal.reason);
    else signal.addEventListener('abort', () => reject(signal.reason), { once: true });
  }));
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  invalidateCache();
  clearDedupedRequests();
});

describe('apiClient', () => {
  it('aborts with TimeoutError after timeoutMs', async () => {
    vi.stubGlobal('fetch', abortableFetch());

    const error = await apiFetch('/api/slow', { timeoutMs: 10 }).catch((reason) => reason);

    expect(isTimeoutError(error)).toBe(true);
    expect(isAbortError(error)).toBe(false);
  });

  it('forwards caller cancellation', async () => {
    vi.stubGlobal('fetch', abortableFetch());
    const controller = new AbortController();

    const pending = apiFetch('/api/slow', { signal: controller.signal });
    controller.abort();
    const error = await pending.catch((reason) => reason);

    expect(isAbortError(error)).toBe(true);
  });

  it('keeps non-2xx responses for callers that handle status themselves', async () => {
    const response = new Response('{}', { status: 409 });
    vi.stubGlobal('fetch', vi.fn(async () => response));

    await expect(apiFetch('/api/workflows/a')).resolves.toBe(response);
  });

  it('surfaces ProblemDetails through ApiError for JSON helpers', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(
      JSON.stringify({ detail: '版本冲突', code: 'stale', correlationId: 'corr-1' }),
      { status: 409, headers: { 'Content-Type': 'application/json' } })));

    const error = await apiJson('/api/workflows/a', { errorLabel: '保存失败' }).catch((reason) => reason);

    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).status).toBe(409);
    expect((error as ApiError).message).toContain('版本冲突');
    expect((error as ApiError).message).toContain('关联号 corr-1');
  });

  it('parses successful JSON responses', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ value: 7 }), { status: 200 })));

    await expect(apiJson<{ value: number }>('/api/value')).resolves.toEqual({ value: 7 });
  });

  it('validates JSON payload with parse when provided', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ value: 'bad' }), { status: 200 })));

    await expect(apiJson('/api/value', {
      parse: (raw) => {
        if (typeof raw !== 'object' || raw === null || typeof (raw as { value?: unknown }).value !== 'number') {
          throw new Error('Invalid response shape');
        }
        return raw as { value: number };
      }
    })).rejects.toThrow('Invalid response shape');
  });

  it('combines the caller signal with the default deadline instead of passing it through', async () => {
    let captured: AbortSignal | undefined;
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      captured = init?.signal ?? undefined;
      return new Response('{}', { status: 200 });
    }));
    const controller = new AbortController();

    await apiFetch('/api/identity', { signal: controller.signal });

    // 默认期限生效时一定会包一层 controller，否则调用方 signal 才能原样透传（见 NO_TIMEOUT 用例）。
    expect(captured).not.toBe(controller.signal);
    expect(captured?.aborted).toBe(false);
  });

  it('applies the default read deadline to GET requests', async () => {
    vi.useFakeTimers();
    try {
      vi.stubGlobal('fetch', abortableFetch());
      const pending = apiFetch('/api/default-get').catch((reason) => reason);

      await vi.advanceTimersByTimeAsync(DEFAULT_TIMEOUT_MS - 1);
      const early = await Promise.race([pending, Promise.resolve('still-pending')]);
      expect(early).toBe('still-pending');

      await vi.advanceTimersByTimeAsync(1);
      expect(isTimeoutError(await pending)).toBe(true);
    } finally { vi.useRealTimers(); }
  });

  it('gives write requests the longer default deadline', async () => {
    vi.useFakeTimers();
    try {
      vi.stubGlobal('fetch', abortableFetch());
      const pending = apiFetch('/api/default-write', { method: 'POST' }).catch((reason) => reason);

      // 读请求的期限到了也不该中止写请求：运行/发布本身可能真的要几十秒。
      await vi.advanceTimersByTimeAsync(DEFAULT_TIMEOUT_MS + 1);
      const early = await Promise.race([pending, Promise.resolve('still-pending')]);
      expect(early).toBe('still-pending');

      await vi.advanceTimersByTimeAsync(DEFAULT_WRITE_TIMEOUT_MS - DEFAULT_TIMEOUT_MS);
      expect(isTimeoutError(await pending)).toBe(true);
    } finally { vi.useRealTimers(); }
  });

  it('imposes no deadline when the caller passes NO_TIMEOUT', async () => {
    let captured: AbortSignal | undefined;
    vi.stubGlobal('fetch', vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      captured = init?.signal ?? undefined;
      return new Response('{}', { status: 200 });
    }));
    const controller = new AbortController();

    await apiFetch('/api/media/import', { method: 'POST', signal: controller.signal, timeoutMs: NO_TIMEOUT });

    // 原样透传是豁免生效的证据：上传/导出这类请求不能有 60s 上限。
    expect(captured).toBe(controller.signal);
  });

  it('apiJsonResult returns data on success', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ value: 7 }), { status: 200 })));

    const result = await apiJsonResult<{ value: number }>('/api/value');

    expect(result).toEqual({ ok: true, data: { value: 7 } });
  });

  it('apiJsonResult keeps status and ProblemDetails on failure', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(
      JSON.stringify({ detail: '版本冲突', code: 'conflict', correlationId: 'corr-2' }),
      { status: 409 })));

    const result = await apiJsonResult('/api/workflows/a', { errorLabel: '保存失败' });

    expect(result.ok).toBe(false);
    if (result.ok) return;
    expect(result.status).toBe(409);
    expect(result.message).toContain('版本冲突');
    expect(result.problem.code).toBe('conflict');
    expect(result.problem.correlationId).toBe('corr-2');
  });

  it('apiJsonResult reports a gateway HTML page as a readable failure', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('<html>Bad Gateway</html>', { status: 502 })));

    const result = await apiJsonResult('/api/value', { errorLabel: '读取失败' });

    expect(result.ok).toBe(false);
    if (result.ok) return;
    expect(result.status).toBe(502);
    expect(result.message).toContain('502');
    expect(result.message).not.toContain('Unexpected token');
  });

  it('apiJson turns a non-JSON 200 body into ApiError instead of SyntaxError', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('<html>proxy error</html>', { status: 200 })));

    const error = await apiJson('/api/value', { errorLabel: '读取失败' }).catch((reason) => reason);

    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).message).toContain('非 JSON');
  });

  it('apiJson returns undefined for 204 responses', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 204 })));

    await expect(apiJson('/api/delete')).resolves.toBeUndefined();
  });
});

describe('apiFetchDeduped', () => {
  it('merges concurrent GET requests to the same URL', async () => {
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ ok: 1 }), { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    const [a, b, c] = await Promise.all([
      apiFetchDeduped('/api/merge', { dedupe: true }),
      apiFetchDeduped('/api/merge', { dedupe: true }),
      apiFetchDeduped('/api/merge', { dedupe: true })
    ]);

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(a.status).toBe(200);
    expect(b.status).toBe(200);
    expect(c.status).toBe(200);
  });

  it('does not dedupe when dedupe is false (default)', async () => {
    const fetchMock = vi.fn(async () => new Response('{}', { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    await Promise.all([
      apiFetchDeduped('/api/no-dedupe'),
      apiFetchDeduped('/api/no-dedupe')
    ]);

    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('dedupes by URL: different URLs get separate requests', async () => {
    const fetchMock = vi.fn(async () => new Response('{}', { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    await Promise.all([
      apiFetchDeduped('/api/a', { dedupe: true }),
      apiFetchDeduped('/api/b', { dedupe: true })
    ]);

    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('gives each caller an independently consumable response body', async () => {
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ ok: 1 }), { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    const [a, b, c] = await Promise.all([
      apiFetchDeduped('/api/body-share', { dedupe: true }).then((r) => r.json()),
      apiFetchDeduped('/api/body-share', { dedupe: true }).then((r) => r.json()),
      apiFetchDeduped('/api/body-share', { dedupe: true }).then((r) => r.json())
    ]);

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(a).toEqual({ ok: 1 });
    expect(b).toEqual({ ok: 1 });
    expect(c).toEqual({ ok: 1 });
  });

  it('does not dedupe GET requests that carry a body', async () => {
    const fetchMock = vi.fn(async () => new Response('{}', { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    await Promise.all([
      apiFetchDeduped('/api/body-get', { dedupe: true, body: '{"x":1}' }),
      apiFetchDeduped('/api/body-get', { dedupe: true, body: '{"x":1}' })
    ]);

    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('cancelDedupedRequest aborts the shared request for all callers', async () => {
    vi.stubGlobal('fetch', abortableFetch());

    const first = apiFetchDeduped('/api/cancel-shared', { dedupe: true }).catch((reason) => reason);
    const second = apiFetchDeduped('/api/cancel-shared', { dedupe: true }).catch((reason) => reason);
    cancelDedupedRequest('/api/cancel-shared');

    const [a, b] = await Promise.all([first, second]);
    expect(isAbortError(a)).toBe(true);
    expect(isAbortError(b)).toBe(true);
  });

  it('starts a new request after the shared one was cancelled', async () => {
    const resolvers: Array<(response: Response) => void> = [];
    const fetchMock = vi.fn((_input: RequestInfo | URL, init?: RequestInit) =>
      new Promise<Response>((resolve, reject) => {
        resolvers.push(resolve);
        const signal = init?.signal;
        if (signal) {
          if (signal.aborted) reject(signal.reason);
          else signal.addEventListener('abort', () => reject(signal.reason), { once: true });
        }
      }));
    vi.stubGlobal('fetch', fetchMock);

    const first = apiFetchDeduped('/api/restart', { dedupe: true }).catch((reason) => reason);
    cancelDedupedRequest('/api/restart');
    const second = apiFetchDeduped('/api/restart', { dedupe: true });

    expect(fetchMock).toHaveBeenCalledTimes(2);

    // 收尾：放行第二个（未取消的）请求，避免悬挂 promise
    resolvers[resolvers.length - 1]?.(new Response('{}', { status: 200 }));
    const [a, b] = await Promise.all([first, second]);
    expect(isAbortError(a)).toBe(true);
    expect((b as Response).status).toBe(200);
  });
});

describe('cachedGet', () => {
  it('serves from cache within TTL and refetches with forceRefresh', async () => {
    let counter = 0;
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ value: ++counter }), { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    const first = await cachedGet<{ value: number }>('/api/data', { ttlMs: 5_000 });
    const second = await cachedGet<{ value: number }>('/api/data', { ttlMs: 5_000 });
    expect(first.value).toBe(1);
    expect(second.value).toBe(1);
    expect(fetchMock).toHaveBeenCalledTimes(1);

    const forced = await cachedGet<{ value: number }>('/api/data', { ttlMs: 5_000, forceRefresh: true });
    expect(forced.value).toBe(2);
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('refetches after TTL expires', async () => {
    let counter = 0;
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ value: ++counter }), { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    await cachedGet('/api/ttl', { ttlMs: 10 });
    await new Promise((resolve) => setTimeout(resolve, 20));
    await cachedGet('/api/ttl', { ttlMs: 10 });

    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('invalidateCache clears the cache for a specific URL', async () => {
    let counter = 0;
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ value: ++counter }), { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    await cachedGet('/api/inv', { ttlMs: 60_000 });
    invalidateCache('/api/inv');
    await cachedGet('/api/inv', { ttlMs: 60_000 });

    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('does not cache failed responses', async () => {
    let calls = 0;
    const fetchMock = vi.fn(async () => {
      calls += 1;
      return calls === 1
        ? new Response('boom', { status: 500 })
        : new Response(JSON.stringify({ ok: true }), { status: 200 });
    });
    vi.stubGlobal('fetch', fetchMock);

    await expect(cachedGet('/api/flaky', { ttlMs: 60_000 })).rejects.toBeInstanceOf(ApiError);
    await expect(cachedGet('/api/flaky', { ttlMs: 60_000 })).resolves.toEqual({ ok: true });
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('returns deep copies so callers cannot poison the cache', async () => {
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ list: [1, 2] }), { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    const first = await cachedGet<{ list: number[] }>('/api/mutable', { ttlMs: 60_000 });
    first.list.push(3);
    const second = await cachedGet<{ list: number[] }>('/api/mutable', { ttlMs: 60_000 });

    expect(second.list).toEqual([1, 2]);
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('evicts the oldest entry beyond maxEntries (FIFO)', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) =>
      new Response(JSON.stringify({ url: String(input) }), { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    await cachedGet('/api/evict-a', { ttlMs: 60_000, maxEntries: 1 });
    await cachedGet('/api/evict-b', { ttlMs: 60_000, maxEntries: 1 }); // 淘汰 evict-a
    await cachedGet('/api/evict-a', { ttlMs: 60_000, maxEntries: 1 }); // 未命中，重新请求

    expect(fetchMock).toHaveBeenCalledTimes(3);
  });
});

describe('RequestToken', () => {
  it('starts active and can be cancelled', () => {
    const token = new RequestToken();
    expect(token.aborted).toBe(false);
    expect(token.signal.aborted).toBe(false);

    token.cancel();
    expect(token.aborted).toBe(true);
    expect(token.signal.aborted).toBe(true);
  });

  it('cancel is idempotent', () => {
    const token = new RequestToken();
    token.cancel();
    expect(() => token.cancel()).not.toThrow();
    expect(token.aborted).toBe(true);
  });

  it('cancels in-flight requests', async () => {
    vi.stubGlobal('fetch', abortableFetch());
    const token = new RequestToken();

    const pending = apiFetch('/api/cancel-test', { signal: token.signal });
    token.cancel();
    const error = await pending.catch((reason) => reason);

    expect(isAbortError(error)).toBe(true);
  });
});

describe('apiFetch retry & idempotency', () => {
  it('retries 503 for GET and idempotent POST, but not unsafe POST without Idempotency-Key', async () => {
    let attempts = 0;
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      attempts += 1;
      if (attempts === 1) {
        return new Response('unavailable', { status: 503 });
      }
      return new Response(JSON.stringify({ ok: true, key: new Headers(init?.headers).get('Idempotency-Key') }), { status: 200 });
    });
    vi.stubGlobal('fetch', fetchMock);

    const idemKey = createIdempotencyKey();
    const res = await apiFetch('/api/v1/production/stop', {
      method: 'POST',
      idempotencyKey: idemKey,
      retry: { maxRetries: 2, baseDelayMs: 50 }
    });
    expect(res.status).toBe(200);
    expect(fetchMock).toHaveBeenCalledTimes(2);
    const body = await res.json() as { ok: boolean; key: string };
    expect(body.key).toBe(idemKey);

    // Unsafe POST without Idempotency-Key must NOT retry
    attempts = 0;
    fetchMock.mockClear();
    const unsafeRes = await apiFetch('/api/v1/production/stop', {
      method: 'POST',
      retry: { maxRetries: 2, baseDelayMs: 50 }
    });
    expect(unsafeRes.status).toBe(503);
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});
