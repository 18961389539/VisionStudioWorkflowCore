import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import CalibrationIntrinsicsWizard from '../components/CalibrationIntrinsicsWizard';
import CalibrationHandEyeWizard from '../components/CalibrationHandEyeWizard';
import CalibrationHandEye3DWizard from '../components/CalibrationHandEye3DWizard';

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
  vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: vi.fn(() => 'blob:mock'), revokeObjectURL: vi.fn() }));
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function makeAiResponse(sessionId: string, kind: 'Intrinsics' | 'HandEye' | 'HandEye3D') {
  return {
    sessionId,
    kind,
    sampleCount: 8,
    enabledSampleCount: 7,
    findings: [
      {
        severity: 'Warning',
        category: 'MissingHighTilt',
        title: `${kind} 缺少大倾角样本`,
        detail: `${kind} 当前倾斜角分布偏窄，建议增加 25° 以上倾角姿态。`
      },
      {
        severity: 'Critical',
        category: 'HighReprojectionError',
        title: `${kind} 局部残差偏高`,
        detail: '请检查边缘视野标定板清晰度并剔除离群视图。'
      }
    ],
    captureGuidance: [
      `[${kind}] 将标定板移至图像四角各补采 1 组大倾角样本。`,
      `[${kind}] 保持焦距不变，增加不同工作距离的俯仰姿态。`
    ],
    summary: `${kind} 规则摘要`,
    narrative: `${kind} AI 诊断总结：当前主要问题为倾角不足与边缘残差偏高，建议按补采引导手动补采。`,
    providerId: 'local-rule',
    modelVersion: 'v1',
    aiUsed: true,
    auditTraceId: `ai-cal-diag-${kind.toLowerCase()}`,
    createdAt: '2026-12-25T07:51:00Z'
  };
}

afterEach(() => {
  cleanup();
  localStorage.clear();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('CalibrationAiDiagnosisCard integration in wizards', () => {
  it('disables the AI diagnose button until a session exists and runs diagnosis in Intrinsics wizard', async () => {
    stubBrowserApis();
    const diagnoseCalls: Array<{ url: string; body: Record<string, unknown> }> = [];

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/cameras') return json([]);
      if (url === '/api/camera-intrinsics') return json([]);
      if (url === '/api/calibration/wizard/sessions' && init?.method === 'POST') {
        return json({
          sessionId: 'intr-sess-1',
          board: { pattern: 'chessboard', columns: 7, rows: 6, spacingMm: 10, minBlurVariance: 40, minCoverage: 0.25, maxGridError: 1, saddleThreshold: 0.5 },
          views: [],
          enabledCount: 0,
          cameraModel: 'pinhole',
          telecentricMagnification: 0.2,
          telecentricPixelSizeUm: 3.45
        });
      }
      if (url === '/api/ai/calibration/diagnose' && init?.method === 'POST') {
        const body = JSON.parse(String(init.body ?? '{}')) as Record<string, unknown>;
        diagnoseCalls.push({ url, body });
        return json(makeAiResponse('intr-sess-1', 'Intrinsics'));
      }
      return json({});
    }));

    render(
      <CalibrationIntrinsicsWizard
        canApplyToSelectedNode={false}
        onApplyToSelectedNode={() => undefined}
      />
    );

    const diagButton = await screen.findByRole('button', { name: /AI 误差诊断与补采引导/ });
    expect(diagButton).toBeDisabled();

    fireEvent.click(screen.getByRole('button', { name: /创\s*建\s*向\s*导\s*会\s*话/ }));
    await waitFor(() => expect(diagButton).not.toBeDisabled());

    fireEvent.click(diagButton);

    expect(await screen.findByText('Intrinsics 缺少大倾角样本')).toBeInTheDocument();
    expect(screen.getByText('Warning')).toBeInTheDocument();
    expect(screen.getByText('MissingHighTilt')).toBeInTheDocument();
    expect(screen.getByText('Intrinsics 当前倾斜角分布偏窄，建议增加 25° 以上倾角姿态。')).toBeInTheDocument();
    expect(screen.getByText('[Intrinsics] 将标定板移至图像四角各补采 1 组大倾角样本。')).toBeInTheDocument();
    expect(screen.getByText(/Intrinsics AI 诊断总结：/)).toBeInTheDocument();
    expect(diagnoseCalls).toEqual([
      {
        url: '/api/ai/calibration/diagnose',
        body: { sessionId: 'intr-sess-1', kind: 'Intrinsics', useAiNarrative: true }
      }
    ]);
  });

  it('runs AI diagnosis for HandEye wizard when sessionId is present', async () => {
    stubBrowserApis();
    localStorage.setItem('visionstudio.calibration.handeye.last-session', JSON.stringify({
      sessionId: 'he-sess-1',
      name: 'HandEye Session 1',
      sampleCount: 4,
      solved: false,
      updatedAt: new Date().toISOString()
    }));

    const diagnoseCalls: Array<Record<string, unknown>> = [];
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/calibration/wizard/handeye/sessions') return json([]);
      if (url === '/api/handeye-calibrations') return json([]);
      if (url === '/api/calibration/wizard/handeye/sessions/he-sess-1') {
        return json({
          sessionId: 'he-sess-1',
          name: 'HandEye Session 1',
          samplesJson: JSON.stringify({ samples: [] }),
          mode: 'eyeInHand',
          angularWeight: 50,
          visionScale: 1,
          robustLoss: 'none',
          maxTranslationError: 0,
          maxAngleErrorDeg: 0,
          sourceFrame: 'Camera',
          targetFrame: '',
          unit: 'mm',
          sourceUnit: 'mm'
        });
      }
      if (url === '/api/ai/calibration/diagnose' && init?.method === 'POST') {
        const body = JSON.parse(String(init.body ?? '{}')) as Record<string, unknown>;
        diagnoseCalls.push(body);
        return json(makeAiResponse('he-sess-1', 'HandEye'));
      }
      return json({});
    }));

    render(
      <CalibrationHandEyeWizard
        canApplyToSelectedNode={false}
        onApplyToSelectedNode={() => undefined}
      />
    );

    const diagButton = await screen.findByRole('button', { name: /AI 误差诊断与补采引导/ });
    expect(diagButton).toBeDisabled();

    fireEvent.click(screen.getByRole('button', { name: /继\s*续\s*上\s*次/ }));
    await waitFor(() => expect(diagButton).not.toBeDisabled());

    fireEvent.click(diagButton);

    expect(await screen.findByText('HandEye 缺少大倾角样本')).toBeInTheDocument();
    expect(screen.getByText('[HandEye] 将标定板移至图像四角各补采 1 组大倾角样本。')).toBeInTheDocument();
    expect(screen.getByText(/HandEye AI 诊断总结：/)).toBeInTheDocument();
    expect(diagnoseCalls).toEqual([
      { sessionId: 'he-sess-1', kind: 'HandEye', useAiNarrative: true }
    ]);
  });

  it('runs AI diagnosis and displays error alert on API failure in HandEye3D wizard', async () => {
    stubBrowserApis();
    localStorage.setItem('visionstudio.calibration.handeye3d.last-session', JSON.stringify({
      sessionId: 'he3d-sess-1',
      name: 'HandEye3D Session 1',
      sampleCount: 6,
      solved: false,
      updatedAt: new Date().toISOString()
    }));

    let failOnce = true;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/calibration/wizard/handeye3d/sessions') return json([]);
      if (url === '/api/handeye3d-calibrations') return json([]);
      if (url === '/api/calibration/wizard/handeye3d/sessions/he3d-sess-1') {
        return json({
          sessionId: 'he3d-sess-1',
          name: 'HandEye3D Session 1',
          samplesJson: JSON.stringify({ samples: [] }),
          mode: 'eyeInHand',
          method: 'DANIILIDIS',
          rotationWeight: 50,
          outlierRejection: 'none',
          crossCheckMethod: 'TSAI',
          maxTranslationError: 0,
          maxRotationErrorDeg: 0,
          minTranslationSpan: 0,
          sourceFrame: 'Camera',
          targetFrame: '',
          unit: 'mm'
        });
      }
      if (url === '/api/ai/calibration/diagnose' && init?.method === 'POST') {
        if (failOnce) {
          failOnce = false;
          return json({ error: 'AI diagnosis service unavailable' }, 503);
        }
        return json(makeAiResponse('he3d-sess-1', 'HandEye3D'));
      }
      return json({});
    }));

    render(
      <CalibrationHandEye3DWizard
        canApplyToSelectedNode={false}
        onApplyToSelectedNode={() => undefined}
      />
    );

    const diagButton = await screen.findByRole('button', { name: /AI 误差诊断与补采引导/ });
    expect(diagButton).toBeDisabled();

    fireEvent.click(screen.getByRole('button', { name: /继\s*续\s*上\s*次/ }));
    await waitFor(() => expect(diagButton).not.toBeDisabled());

    // First click triggers error alert
    fireEvent.click(diagButton);
    expect(await screen.findByText('AI 误差诊断失败')).toBeInTheDocument();
    expect(screen.getByText(/AI diagnosis service unavailable/)).toBeInTheDocument();

    // Retry succeeds and clears error
    fireEvent.click(diagButton);
    expect(await screen.findByText('HandEye3D 缺少大倾角样本')).toBeInTheDocument();
    expect(screen.queryByText('AI 误差诊断失败')).not.toBeInTheDocument();
    expect(screen.getByText('[HandEye3D] 将标定板移至图像四角各补采 1 组大倾角样本。')).toBeInTheDocument();
    expect(screen.getByText(/HandEye3D AI 诊断总结：/)).toBeInTheDocument();
  });
});
