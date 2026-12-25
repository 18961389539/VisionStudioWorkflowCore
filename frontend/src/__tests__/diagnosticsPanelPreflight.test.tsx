import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const { apiFetch } = vi.hoisted(() => ({ apiFetch: vi.fn() }));
vi.mock('../services/apiClient', () => ({ apiFetch, readJsonResponse: (res: Response) => res.json() }));

vi.mock('@microsoft/signalr', () => {
  const connection = {
    state: 'Disconnected',
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    start: () => Promise.resolve(),
    stop: () => Promise.resolve()
  };
  const builder: Record<string, unknown> = {};
  builder.withUrl = () => builder;
  builder.withAutomaticReconnect = () => builder;
  builder.configureLogging = () => builder;
  builder.build = () => connection;
  return {
    HubConnectionBuilder: function HubConnectionBuilder() { return builder; },
    HubConnectionState: { Disconnected: 'Disconnected' },
    LogLevel: { Warning: 'Warning' }
  };
});

import DiagnosticsPanel from '../components/DiagnosticsPanel';
import type { DeploymentPreflightReport } from '../domain/types';

const summary = { total: 0, healthy: 0, degraded: 0, faulted: 0, offline: 0, updatedAt: '2026-12-25T00:00:00Z' };

const preflightReport: DeploymentPreflightReport = {
  checkedAt: '2026-12-25T02:00:00Z',
  mode: 'Api',
  machineName: 'LINE-PC-01',
  osDescription: 'Microsoft Windows 11',
  overallStatus: 'Warn',
  ready: true,
  summary: { total: 12, passed: 10, warned: 1, failed: 0, skipped: 1 },
  checks: [
    {
      id: 'dotnet-runtime',
      name: '.NET Runtime',
      category: 'Runtime',
      status: 'Pass',
      blocking: true,
      summary: '.NET 10.0.0 (X64)'
    },
    {
      id: 'pdf-browser',
      name: 'Browser PDF Export',
      category: 'Export',
      status: 'Warn',
      blocking: false,
      summary: 'No Edge/Chrome headless browser found; PDF export endpoints will return HTTP 501.',
      remediation: 'Install Microsoft Edge or Google Chrome, or set VISIONSTUDIO_PDF_BROWSER.'
    }
  ]
};

function respond(body: unknown) {
  return Promise.resolve({ ok: true, json: () => Promise.resolve(body) } as Response);
}

describe('DiagnosticsPanel 部署前置检查页签', () => {
  beforeEach(() => {
    apiFetch.mockReset();
    apiFetch.mockImplementation((input?: RequestInfo | URL) => {
      const url = String(input ?? '');
      if (url.includes('diagnostics/deployment-preflight')) return respond(preflightReport);
      if (url.includes('diagnostics/assets')) return respond([]);
      if (url.includes('diagnostics/events')) return respond([]);
      if (url.includes('diagnostics/summary')) return respond(summary);
      return respond({});
    });
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    vi.stubGlobal('matchMedia', vi.fn(() => ({ matches: false, addEventListener() {}, removeEventListener() {} })));
  });

  afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

  it('切换至部署前置检查页签后展示检查结果与浏览器 PDF 导出告警', async () => {
    render(<DiagnosticsPanel open onClose={() => {}} />);

    const tab = await screen.findByText('部署前置检查 (12 项)');
    fireEvent.click(tab);

    expect(await screen.findByText('Browser PDF Export')).toBeTruthy();
    expect(screen.getByText(/HTTP 501/)).toBeTruthy();
    expect(screen.getByText(/VISIONSTUDIO_PDF_BROWSER/)).toBeTruthy();
  });
});
