export type CameraWorkingProfile = {
  workingMode: string;
  roiMode: string;
  roiOffsetX: number;
  roiOffsetY: number;
  roiWidth: number;
  roiHeight: number;
  imageWidth: number;
  imageHeight: number;
  lensType: 'pinhole' | 'fisheye' | 'telecentric';
  lensSetting: string;
  lensFocalLengthMm?: number | null;
  lensWorkingDistanceMm?: number | null;
  telecentricMagnification?: number | null;
  pixelSizeUm?: number | null;
  note?: string | null;
};

export type CoverageBlindCell = {
  column: number;
  row: number;
  x0: number;
  y0: number;
  x1: number;
  y1: number;
  edge: boolean;
};

export type CoverageViewStat = {
  index: number;
  pointCount: number;
  heatmap: number[][];
  coveredCells: number;
  edgeCoveredCells: number;
  blindCellCount: number;
  edgeBlindCellCount: number;
  coveredRatio: number;
  edgeCoverageRatio: number;
};

export type SensorCoverageReport = {
  imageWidth: number;
  imageHeight: number;
  gridColumns: number;
  gridRows: number;
  totalCells: number;
  edgeCells: number;
  coveredCells: number;
  coveredEdgeCells: number;
  coveredRatio: number;
  edgeCoverageRatio: number;
  heatmap: number[][];
  blindCells: CoverageBlindCell[];
  edgeBlindCells: CoverageBlindCell[];
  views: CoverageViewStat[];
};

export type ZoneStat = { rms: number | null; max?: number | null; count: number };

export type HeldOutViewReport = {
  index: number;
  available: boolean;
  method?: string;
  pointCount?: number;
  overallRms?: number;
  overallMax?: number;
  center?: ZoneStat;
  edge?: ZoneStat;
  reason?: string;
};

export type HeldOutReport = {
  heldOutViewIndices: number[];
  trainingViewCount: number;
  heldOutViewCount: number;
  edgeRatio: number;
  aggregate: {
    overallRms: number;
    center: { rms: number | null; count: number };
    edge: { rms: number | null; count: number };
    edgeToCenterRatio?: number | null;
    worstEdgeViewIndex?: number | null;
    worstEdgeRms?: number | null;
  };
  views: HeldOutViewReport[];
  note?: string;
};

export type CandidateReport = {
  cameraModel: string;
  available: boolean;
  selected?: boolean;
  rms?: number;
  viewCount?: number;
  evaluatedViewCount?: number;
  worstViewRms?: number;
  overall?: { rms: number; max: number };
  center?: ZoneStat;
  edge?: ZoneStat;
  heldOutOverallRms?: number | null;
  heldOutCenterRms?: number | null;
  heldOutEdgeRms?: number | null;
  fovCoverageRatio?: number;
  sensorCornerCoverageRatio?: number;
  lensModel?: string;
  error?: string;
};

export type CandidateComparison = {
  selectedCameraModel: string;
  autoSwitched: boolean;
  note?: string;
  edgeRatio?: number;
  candidates: CandidateReport[];
};

/** Reads a field that may be serialized either camelCase (HTTP) or PascalCase (stored summary JSON). */
export function pickField<T = unknown>(source: unknown, ...names: string[]): T | undefined {
  if (!source || typeof source !== 'object') return undefined;
  const record = source as Record<string, unknown>;
  for (const name of names) {
    if (name in record && record[name] !== undefined) return record[name] as T;
  }
  return undefined;
}

export function parseJsonField<T>(value: unknown): T | undefined {
  if (typeof value === 'string') {
    if (!value.trim()) return undefined;
    try { return JSON.parse(value) as T; } catch { return undefined; }
  }
  return value && typeof value === 'object' ? value as T : undefined;
}

export function normalizeWorkingProfile(value: unknown): CameraWorkingProfile | undefined {
  if (!value || typeof value !== 'object') return undefined;
  const lensTypeRaw = String(pickField(value, 'lensType', 'LensType') ?? '').toLowerCase();
  const lensType: CameraWorkingProfile['lensType'] = lensTypeRaw === 'fisheye' || lensTypeRaw === 'telecentric' ? lensTypeRaw : 'pinhole';
  const numberOrNull = (...names: string[]) => {
    const raw = pickField(value, ...names);
    if (raw === null || raw === undefined || raw === '') return null;
    const parsed = Number(raw);
    return Number.isFinite(parsed) ? parsed : null;
  };
  return {
    workingMode: String(pickField(value, 'workingMode', 'WorkingMode') ?? ''),
    roiMode: String(pickField(value, 'roiMode', 'RoiMode') ?? 'fullSensor'),
    roiOffsetX: Number(pickField(value, 'roiOffsetX', 'RoiOffsetX') ?? 0),
    roiOffsetY: Number(pickField(value, 'roiOffsetY', 'RoiOffsetY') ?? 0),
    roiWidth: Number(pickField(value, 'roiWidth', 'RoiWidth') ?? 0),
    roiHeight: Number(pickField(value, 'roiHeight', 'RoiHeight') ?? 0),
    imageWidth: Number(pickField(value, 'imageWidth', 'ImageWidth') ?? 0),
    imageHeight: Number(pickField(value, 'imageHeight', 'ImageHeight') ?? 0),
    lensType,
    lensSetting: String(pickField(value, 'lensSetting', 'LensSetting') ?? ''),
    lensFocalLengthMm: numberOrNull('lensFocalLengthMm', 'LensFocalLengthMm'),
    lensWorkingDistanceMm: numberOrNull('lensWorkingDistanceMm', 'LensWorkingDistanceMm'),
    telecentricMagnification: numberOrNull('telecentricMagnification', 'TelecentricMagnification'),
    pixelSizeUm: numberOrNull('pixelSizeUm', 'PixelSizeUm'),
    note: (pickField<string | null>(value, 'note', 'Note') ?? null)
  };
}

export function workingProfileComplete(profile: CameraWorkingProfile | null | undefined): boolean {
  if (!profile) return false;
  const workingMode = profile.workingMode.trim();
  const lensSetting = profile.lensSetting.trim();
  const roiModeValid = profile.roiMode === 'fullSensor' || profile.roiMode === 'roi' || profile.roiMode === 'crop';
  const dimsValid = Number.isFinite(profile.imageWidth) && Number.isFinite(profile.imageHeight)
    && profile.imageWidth >= 16 && profile.imageWidth <= 32768
    && profile.imageHeight >= 16 && profile.imageHeight <= 32768
    && profile.roiWidth === profile.imageWidth && profile.roiHeight === profile.imageHeight
    && Number.isFinite(profile.roiOffsetX) && Number.isFinite(profile.roiOffsetY)
    && profile.roiOffsetX >= 0 && profile.roiOffsetY >= 0
    && (profile.roiMode !== 'fullSensor' || (profile.roiOffsetX === 0 && profile.roiOffsetY === 0));
  const focalValid = profile.lensFocalLengthMm == null
    || (Number.isFinite(profile.lensFocalLengthMm) && profile.lensFocalLengthMm >= 0.1 && profile.lensFocalLengthMm <= 10000);
  const distanceValid = profile.lensWorkingDistanceMm == null
    || (Number.isFinite(profile.lensWorkingDistanceMm) && profile.lensWorkingDistanceMm >= 0.1 && profile.lensWorkingDistanceMm <= 100000);
  const telecentricValid = profile.lensType !== 'telecentric'
    || (profile.telecentricMagnification != null && Number.isFinite(profile.telecentricMagnification)
      && profile.telecentricMagnification >= 0.001 && profile.telecentricMagnification <= 10
      && profile.pixelSizeUm != null && Number.isFinite(profile.pixelSizeUm)
      && profile.pixelSizeUm >= 0.1 && profile.pixelSizeUm <= 100);
  return Boolean(workingMode.length >= 1 && workingMode.length <= 64
    && lensSetting.length >= 1 && lensSetting.length <= 256
    && (profile.note == null || profile.note.length <= 500)
    && roiModeValid && dimsValid && focalValid && distanceValid && telecentricValid);
}
