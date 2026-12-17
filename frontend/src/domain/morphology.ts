/** 形态学参数解析与任务预设：与后端 image.morphology 的核尺寸规则保持一致。 */

export type MorphologyOperation = 'erode' | 'dilate' | 'open' | 'close' | 'whiteTopHat' | 'blackBottomHat' | 'gradient';
export type MorphologyKernelShape = 'rect' | 'ellipse' | 'cross';

export function normalizeMorphologyOperation(value: unknown): MorphologyOperation {
  const raw = String(value ?? 'open').trim().toLowerCase();
  switch (raw) {
    case 'erode': return 'erode';
    case 'dilate': return 'dilate';
    case 'close': return 'close';
    case 'whitetophat': return 'whiteTopHat';
    case 'blackbottomhat': return 'blackBottomHat';
    case 'gradient': return 'gradient';
    default: return 'open';
  }
}

export function isGrayMorphologyOperation(value: unknown): boolean {
  const operation = normalizeMorphologyOperation(value);
  return operation === 'whiteTopHat' || operation === 'blackBottomHat' || operation === 'gradient';
}

export function normalizeMorphologyShape(value: unknown): MorphologyKernelShape {
  const raw = String(value ?? 'rect').trim().toLowerCase();
  return raw === 'ellipse' || raw === 'cross' ? raw : 'rect';
}

export type MorphologyKernelError = 'evenGrayKernel' | 'range';

export type MorphologyKernelResolution = {
  operation: MorphologyOperation;
  mode: 'binary' | 'gray';
  shape: MorphologyKernelShape;
  requestedWidth: number;
  requestedHeight: number;
  width: number;
  height: number;
  adjusted: boolean;
  valid: boolean;
  error?: MorphologyKernelError;
  iterations: number;
};

function numeric(value: unknown, fallback: number): number {
  if (typeof value === 'number' && Number.isFinite(value)) return value;
  if (typeof value === 'string' && value.trim() !== '') {
    const parsed = Number(value);
    if (Number.isFinite(parsed)) return parsed;
  }
  return fallback;
}

export function resolveMorphologyKernel(parameters: Record<string, unknown>): MorphologyKernelResolution {
  const operation = normalizeMorphologyOperation(parameters.operation);
  if (isGrayMorphologyOperation(operation)) {
    const requestedWidth = numeric(parameters.kernelWidth, 15);
    const requestedHeight = numeric(parameters.kernelHeight, 15);
    const inRange = (value: number) => Number.isInteger(value) && value >= 1 && value <= 255;
    const rangeOk = inRange(requestedWidth) && inRange(requestedHeight);
    const odd = requestedWidth % 2 === 1 && requestedHeight % 2 === 1;
    return {
      operation, mode: 'gray', shape: 'rect', requestedWidth, requestedHeight,
      width: requestedWidth, height: requestedHeight, adjusted: false,
      valid: rangeOk && odd,
      ...(rangeOk ? (odd ? {} : { error: 'evenGrayKernel' as const }) : { error: 'range' as const }),
      iterations: 1
    };
  }
  const shape = normalizeMorphologyShape(parameters.shape);
  const hasLegacy = (parameters.kernelWidth == null || parameters.kernelWidth === '')
    && (parameters.kernelHeight == null || parameters.kernelHeight === '')
    && parameters.kernelSize != null && parameters.kernelSize !== '';
  const requestedWidth = hasLegacy ? numeric(parameters.kernelSize, 3) : numeric(parameters.kernelWidth, 3);
  const requestedHeight = hasLegacy ? numeric(parameters.kernelSize, 3) : numeric(parameters.kernelHeight, 3);
  const max = hasLegacy ? 31 : 255;
  const inRange = (value: number) => Number.isInteger(value) && value >= 1 && value <= max;
  const valid = inRange(requestedWidth) && inRange(requestedHeight);
  const normalize = (value: number) => {
    if (!inRange(value) || value % 2 === 1) return value;
    return value + 1 <= max ? value + 1 : value - 1;
  };
  const width = normalize(requestedWidth);
  const height = normalize(requestedHeight);
  return {
    operation, mode: 'binary', shape, requestedWidth, requestedHeight, width, height,
    adjusted: valid && (width !== requestedWidth || height !== requestedHeight),
    valid,
    ...(valid ? {} : { error: 'range' as const }),
    iterations: Math.max(1, Math.min(10, Math.round(numeric(parameters.iterations, 1))))
  };
}

/** 新节点按任务预设添加时的参数补丁（灰度模式需要 15×15 默认核，避免沿用二值默认的 3×3）。 */
export function morphologyPresetForOperation(operation: MorphologyOperation): Record<string, unknown> {
  const target = normalizeMorphologyOperation(operation);
  return isGrayMorphologyOperation(target)
    ? { operation: target, kernelWidth: 15, kernelHeight: 15 }
    : { operation: target, kernelWidth: 3, kernelHeight: 3 };
}

/** 在配置面板切换运算时补齐变体默认值：仅当宽高仍是旧模式默认值才切换，不覆盖用户自定义值。 */
export function morphologyOperationPatch(parameters: Record<string, unknown>, nextOperation: MorphologyOperation): Record<string, unknown> {
  const target = normalizeMorphologyOperation(nextOperation);
  const previous = normalizeMorphologyOperation(parameters.operation);
  const patch: Record<string, unknown> = { operation: target };
  if (previous === target) return patch;
  const previousGray = isGrayMorphologyOperation(previous);
  const nextGray = isGrayMorphologyOperation(target);
  if (previousGray === nextGray) return patch;
  const previousDefault = previousGray ? 15 : 3;
  const nextDefault = nextGray ? 15 : 3;
  for (const key of ['kernelWidth', 'kernelHeight'] as const) {
    const raw = parameters[key];
    const current = raw === undefined || raw === null || raw === '' ? previousDefault : numeric(raw, Number.NaN);
    if (current === previousDefault) patch[key] = nextDefault;
  }
  return patch;
}
