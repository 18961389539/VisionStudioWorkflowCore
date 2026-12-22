import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import MetrologyPage from '../pages/metrology/MetrologyPage';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

class ResizeObserverStub {
  observe() { /* jsdom 不提供布局 */ }
  unobserve() { /* no-op */ }
  disconnect() { /* no-op */ }
}

beforeEach(() => {
  vi.stubGlobal('ResizeObserver', ResizeObserverStub);
  vi.stubGlobal('matchMedia', vi.fn(() => ({
    matches: false,
    media: '',
    addListener() { /* no-op */ },
    removeListener() { /* no-op */ },
    addEventListener() { /* no-op */ },
    removeEventListener() { /* no-op */ },
    dispatchEvent() { return false; },
  })));
});

const studySummary = {
  id: 'study-1',
  name: '20.000 mm 标准件重复测量',
  studyType: 'Repeatability',
  acquisitionMode: 'LiveReacquire',
  status: 'Completed',
  qualityGrade: 'Pass',
  reasonCode: 'accuracyMet',
  sampleCount: 1000,
  percentGrr: null,
  percentTolerance: 12.5,
  createdAt: '2026-12-22T08:00:00Z',
};

describe('metrology page', () => {
  it('lists studies with quality grade and percentage metrics', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      expect(String(input)).toBe('/api/metrology/studies');
      return new Response(JSON.stringify([studySummary]), {
        status: 200, headers: { 'Content-Type': 'application/json' },
      });
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<MetrologyPage />);

    expect(screen.getByText('计量中心')).toBeTruthy();
    await waitFor(() => expect(screen.getByText('20.000 mm 标准件重复测量')).toBeTruthy());
    expect(screen.getAllByText('合格').length).toBeGreaterThan(0);
    expect(screen.getByText('accuracyMet')).toBeTruthy();
    expect(screen.getByText('12.500')).toBeTruthy();
  });

  it('shows an explicit error when the study list cannot be read', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(
      JSON.stringify({ detail: 'database unavailable' }),
      { status: 503, headers: { 'Content-Type': 'application/problem+json' } },
    )));

    render(<MetrologyPage />);

    await waitFor(() => expect(screen.getByText('计量数据不可用')).toBeTruthy());
  });
});