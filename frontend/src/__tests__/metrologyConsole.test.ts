import { describe, expect, it } from 'vitest';
import {
  chartTitleKey,
  formatMeasure,
  gradeColor,
  gradeKey,
  isMetrologyStudy,
  isMetrologyStudySummary,
  parseSamplesCsv,
} from '../pages/metrology/metrologyConsole';

describe('metrology sample parser', () => {
  it('parses one value per line and assigns stable indexes', () => {
    const parsed = parseSamplesCsv('20.001\n20.003\n19.999');
    expect(parsed.errors).toEqual([]);
    expect(parsed.samples.map((sample) => sample.value)).toEqual([20.001, 20.003, 19.999]);
    expect(parsed.samples.map((sample) => sample.index)).toEqual([0, 1, 2]);
  });

  it('parses header-driven CSV with acquisition evidence and GR&R fields', () => {
    const parsed = parseSamplesCsv([
      'value,captureId,imageHash,appraiser,part,trial,load,reference',
      '10.001,cap-001,hash-001,A,P1,1,load-1,10.000',
      '10.003,cap-002,hash-002,B,P1,2,load-1,10.000',
    ].join('\n'));
    expect(parsed.errors).toEqual([]);
    expect(parsed.samples[0]).toMatchObject({
      value: 10.001,
      captureId: 'cap-001',
      imageHash: 'hash-001',
      appraiser: 'A',
      part: 'P1',
      trial: 1,
      load: 'load-1',
      reference: 10,
    });
  });

  it('treats a second column without a header as captureId', () => {
    const parsed = parseSamplesCsv('10.001,cap-001\n10.003,cap-002');
    expect(parsed.errors).toEqual([]);
    expect(parsed.samples.map((sample) => sample.captureId)).toEqual(['cap-001', 'cap-002']);
  });

  it('rejects non-numeric lines instead of silently converting them to 0', () => {
    const parsed = parseSamplesCsv('10.001\nabc\n10.003');
    expect(parsed.samples).toHaveLength(2);
    expect(parsed.errors).toContainEqual({ code: 'invalidNumber', line: 2, raw: 'abc' });
    expect(parsed.errors.some((error) => error.code === 'partial')).toBe(true);
  });

  it('reports empty input explicitly', () => {
    const parsed = parseSamplesCsv('   \n# 注释行\n');
    expect(parsed.samples).toEqual([]);
    expect(parsed.errors[0]).toEqual({ code: 'empty' });
  });

  it('handles scientific notation without mistaking it for a header', () => {
    const parsed = parseSamplesCsv('1e-3\n2e-3');
    expect(parsed.errors).toEqual([]);
    expect(parsed.samples[0].value).toBe(0.001);
  });
});

describe('metrology display helpers', () => {
  it('maps quality grades to typed i18n keys and stable tag colors', () => {
    expect(gradeKey('Pass')).toBe('metrology.grade.pass');
    expect(gradeKey('Uncertain')).toBe('metrology.grade.uncertain');
    expect(gradeKey('unknown')).toBeNull();
    expect(gradeColor('Invalid')).toBe('purple');
    expect(gradeColor('Skipped')).toBe('default');
  });

  it('maps backend chart keys to localized message keys', () => {
    expect(chartTitleKey('xbar')).toBe('metrology.chart.xbar');
    expect(chartTitleKey('linearityRegression')).toBe('metrology.chart.linearityRegression');
    expect(chartTitleKey('unknown-chart')).toBeNull();
  });

  it('formats small values without hiding them as zero', () => {
    expect(formatMeasure(0.00042)).toBe('4.20e-4');
    expect(formatMeasure(0.002121)).toBe('0.002121');
    expect(formatMeasure(20.013)).toBe('20.013');
    expect(formatMeasure(null)).toBe('—');
  });

  it('validates study list and detail responses strictly', () => {
    const summary = {
      id: 's1', name: '重复测量', studyType: 'Repeatability', acquisitionMode: 'LiveReacquire',
      status: 'Completed', qualityGrade: 'Pass', reasonCode: 'accuracyMet', sampleCount: 1000,
      percentGrr: null, percentTolerance: 12.5, createdAt: '2026-12-22T08:00:00Z',
    };
    expect(isMetrologyStudySummary(summary)).toBe(true);
    expect(isMetrologyStudySummary({ ...summary, sampleCount: '1000' })).toBe(false);
    expect(isMetrologyStudy({ ...summary })).toBe(false);
    expect(isMetrologyStudy({
      ...summary,
      accuracyClaim: 'Assessed',
      samples: [],
      equipment: {},
      statistics: { sampleCount: 1000 },
      evidence: { distinctCaptureIds: 1000, distinctImageHashes: 1000, reacquisitionProven: true, status: 'Proven', message: '' },
    })).toBe(true);
  });
});