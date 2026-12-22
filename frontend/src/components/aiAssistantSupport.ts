export type DiagnosisForm = {
  caliperCount: number;
  validCaliperCount: number;
  fitError: number;
  nominalRadius: number;
  fittedRadius: number | null;
  minContrast: number;
  meanEdgeContrast: number;
  radialBand: number;
  sigma: number;
  overexposedRatio: number;
  coverageDeg: number | null;
  maxAngularGapDeg: number | null;
  found: boolean;
  failureReason: string;
};

export const circleTypes = ['measure.caliperCircle', 'measure.fitCircle'];

export const numberValue = (value: unknown, fallback: number): number => {
  const parsed = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(parsed) ? parsed : fallback;
};

export const parseSuggestedValue = (value: string): unknown => {
  if (value === 'true') return true;
  if (value === 'false') return false;
  const number = Number(value);
  return Number.isFinite(number) ? number : value;
};

export const severityColor = (severity: string) => severity === 'Critical' ? 'red'
  : severity === 'Warning' ? 'orange' : severity === 'Pass' ? 'green' : 'blue';

export const statusColor = (status: string) => status === 'Applied' ? 'green'
  : status === 'Undone' ? 'default' : status === 'Rejected' ? 'red' : 'blue';

export const autoEvidenceColor = (status: string) => status === 'Valid' ? 'green'
  : status === 'Invalid' ? 'red' : status === 'Insufficient' ? 'orange' : 'default';

export const autoSessionColor = (status: string) => status === 'AwaitingApproval' ? 'blue'
  : status === 'Adopted' ? 'green' : status === 'Rejected' ? 'default'
    : status === 'Failed' || status === 'NoUsableCandidate' ? 'red' : 'processing';
