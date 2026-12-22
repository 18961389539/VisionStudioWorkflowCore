import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, cleanup } from '@testing-library/react';
import { RoiSuggestionPanel } from '../RoiSuggestionPanel';
import { FocusSearchPanel } from '../FocusSearchPanel';
import { I18nProvider } from '../../i18n/provider';

afterEach(() => cleanup());

describe('RoiSuggestionPanel & FocusSearchPanel', () => {
  it('renders at most 3 ROI candidates and blocks apply when manualModified', () => {
    const onApply = vi.fn();
    const onCancel = vi.fn();
    render(
      <I18nProvider>
        <RoiSuggestionPanel
          candidates={[
            { candidateId: 'c1', rect: { x: 10, y: 10, width: 30, height: 30 }, overallScore: 0.95, targetCoverage: 0.99, failedSampleIds: [], referenceVersion: 'v1' },
            { candidateId: 'c2', rect: { x: 12, y: 12, width: 32, height: 32 }, overallScore: 0.90, targetCoverage: 0.96, failedSampleIds: ['S1'], referenceVersion: 'v1' },
            { candidateId: 'c3', rect: { x: 14, y: 14, width: 34, height: 34 }, overallScore: 0.85, targetCoverage: 0.92, failedSampleIds: [], referenceVersion: 'v1' },
            { candidateId: 'c4', rect: { x: 16, y: 16, width: 36, height: 36 }, overallScore: 0.80, targetCoverage: 0.88, failedSampleIds: [], referenceVersion: 'v1' },
          ]}
          manualModified={true}
          onApply={onApply}
          onCancel={onCancel}
        />
      </I18nProvider>,
    );

    expect(screen.getByText('c1')).toBeTruthy();
    expect(screen.queryByText('c4')).toBeNull();
    fireEvent.click(screen.getAllByRole('button', { name: /应\s*用|Apply/i })[0]);
    expect(onApply).not.toHaveBeenCalled();
  });

  it('renders FocusSearchPanel metrics and REVIEW state', () => {
    render(
      <I18nProvider>
        <FocusSearchPanel
          bestPosition={5.0}
          peakSharpness={120.5}
          peakWidth={2.0}
          secondaryPeakMargin={0.05}
          confidence={0.05}
          decision="REVIEW"
          reason="bimodal-ambiguous-peaks"
          offlineMode={true}
        />
      </I18nProvider>,
    );

    expect(screen.getByTestId('focus-search-panel')).toBeTruthy();
    expect(screen.getByText(/bimodal-ambiguous-peaks/)).toBeTruthy();
  });
});
