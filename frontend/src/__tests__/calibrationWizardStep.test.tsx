import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import CalibrationIntrinsicsWizard from '../components/CalibrationIntrinsicsWizard';

function stubBrowserApis() {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false, media: query, onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom 无布局 */ }
    unobserve() { /* no-op */ }
    disconnect() { /* no-op */ }
  });
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function stubApi(overrides: Record<string, Response> = {}) {
  return vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    if (overrides[url]) return overrides[url];
    if (url === '/api/cameras') return json([]);
    if (url === '/api/camera-intrinsics') return json([]);
    return json({});
  });
}

afterEach(() => {
  cleanup();
  localStorage.clear();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('CalibrationIntrinsicsWizard step error smoke', () => {
  it('shows a 4xx rejection on step 1 without advancing the wizard', async () => {
    stubBrowserApis();
    vi.stubGlobal('fetch', stubApi({
      '/api/calibration/wizard/sessions': json({ error: 'board columns must be >= 3' }, 422)
    }));

    render(<CalibrationIntrinsicsWizard
      canApplyToSelectedNode={false}
      onApplyToSelectedNode={() => undefined}
    />);

    // 步骤 0（标定板设置）应该已渲染：创建会话按钮可见。
    const button = await screen.findByRole('button', { name: /创\s*建\s*向\s*导\s*会\s*话/ });
    expect(button).not.toBeDisabled();
    fireEvent.click(button);

    // 4xx 错误消息可见，向导仍在步骤 0（创建会话按钮仍可见 = 未推进到步骤 1）。
    expect(await screen.findByText(/board columns must be >= 3/)).toBeTruthy();
    expect(screen.getByRole('button', { name: /创\s*建\s*向\s*导\s*会\s*话/ })).not.toBeNull();
  });

  it('restores the last saved calibration session from local progress', async () => {
    stubBrowserApis();
    localStorage.setItem('visionstudio.calibration.intrinsics.last-session', JSON.stringify({
      sessionId: 'last-1', step: 3, updatedAt: new Date().toISOString(), cameraId: 'cam-1', views: 2, solved: true
    }));
    const session = {
      sessionId: 'last-1',
      board: { pattern: 'chessboard', columns: 7, rows: 6, spacingMm: 10, minBlurVariance: 40, minCoverage: 0.25, maxGridError: 1, saddleThreshold: 0.5 },
      views: [{
        index: 0, enabled: true, label: 'view-1.png',
        quality: { verdict: 'Pass', reason: 'ok', guidance: '', cornerCount: 42, expectedCorners: 42, coverageX: 0.8, coverageY: 0.7, blurVariance: 120 }
      }],
      enabledCount: 1,
      cameraModel: 'pinhole',
      telecentricMagnification: 0.2,
      telecentricPixelSizeUm: 3.45,
      model: { rms: 0.12 },
      lastSolveSummary: { rms: 0.12 }
    };
    const fetchMock = stubApi({
      '/api/calibration/wizard/sessions/last-1': json(session),
      '/api/calibration/wizard/sessions/last-1/hints': json({ hints: [] })
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<CalibrationIntrinsicsWizard canApplyToSelectedNode={false} onApplyToSelectedNode={() => undefined} />);

    expect(await screen.findByText(/发现上次未结束的标定：2 张视图/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /继\s*续\s*上\s*次/ }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/calibration/wizard/sessions/last-1', expect.anything()));
    expect(await screen.findByRole('button', { name: /导出完整会话文档/ })).toBeInTheDocument();
  });
});
