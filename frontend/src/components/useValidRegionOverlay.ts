import { useEffect, useMemo, useState } from 'react';
import type { Edge, Node } from '@xyflow/react';
import type { RunResult, VisionRoi } from '../domain/types';
import type { ValidMaskOverlay } from './imageViewerTypes';
import type { RunImageCatalog } from '../hooks/useRunImages';
import { runImageEntryForPort } from '../hooks/useRunImages';
import { runs } from '../services/endpoints';
import { createPixelBuffer, type PixelBuffer } from '../domain/imagePixels';
import { evaluateValidRegionUsage, findUndistortFrameSource, type ValidRegionGeometry, type ValidRegionUsage } from '../domain/validRegion';
import { imageFrameChanges } from './nodeConfigurationUtils';

export type ValidRegionState = {
  overlay?: ValidMaskOverlay;
  usage?: ValidRegionUsage;
  undistortNodeId?: string;
  validRatio?: number;
  summary?: Record<string, unknown>;
};

type MaskState = { url: string; image?: HTMLCanvasElement; buffer?: PixelBuffer; ratio?: number };

const finiteNumber = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value);

type Params = {
  enabled: boolean;
  displayedSource: { nodeId?: string; portName?: string; width?: number; height?: number };
  nodes: Node[];
  edges: Edge[];
  preservingTypes: ReadonlySet<string>;
  result?: RunResult;
  runImageCatalog?: RunImageCatalog;
  lang: string;
  roi?: VisionRoi;
  geometry?: ValidRegionGeometry;
  checkUsage: boolean;
  /** Overlay wording for the invalid part; defaults to undistortion's black border. */
  invalidLabel?: string;
  /** Replaces the invalid-percentage clause, for example a grid that has no outside pixels in the output. */
  guaranteeNote?: string;
};

/**
 * Resolves the valid region of an undistortion output for the currently displayed preview:
 * loads the run's validMask port (tinted invalid pixels + mask buffer), exposes valid ratio/stats
 * from the undistortion node report, and samples measurement ROI/geometry against the mask.
 */
export function useValidRegionOverlay({
  enabled, displayedSource, nodes, edges, preservingTypes, result, runImageCatalog, lang, roi, geometry, checkUsage, invalidLabel, guaranteeNote
}: Params): ValidRegionState {
  const undistortNodeId = useMemo(() => {
    if (!enabled || !displayedSource.nodeId) return undefined;
    return findUndistortFrameSource(displayedSource.nodeId, nodes, edges, preservingTypes, imageFrameChanges);
  }, [enabled, displayedSource.nodeId, nodes, edges, preservingTypes]);

  const entry = undistortNodeId && runImageCatalog ? runImageEntryForPort(runImageCatalog, undistortNodeId, 'validMask') : undefined;
  // A mask only overlays an image in the same pixel frame and size; never scale it silently.
  const sizesMatch = !entry || (!displayedSource.width && !displayedSource.height
    || (entry.width === displayedSource.width && entry.height === displayedSource.height));
  const maskUrl = entry && runImageCatalog && sizesMatch ? runs.nodeImage(runImageCatalog.runId, undistortNodeId!, entry.portName) : undefined;
  const summary = useMemo(() => undistortNodeId
    ? [...(result?.nodeReports ?? [])].reverse().find(report => report.nodeId === undistortNodeId)?.summary
    : undefined, [result, undistortNodeId]);

  const [maskState, setMaskState] = useState<MaskState>();
  useEffect(() => {
    if (!maskUrl) { setMaskState(undefined); return; }
    let cancelled = false;
    const image = new window.Image();
    image.onload = () => {
      if (cancelled) return;
      try {
        const width = image.naturalWidth || entry?.width || 0;
        const height = image.naturalHeight || entry?.height || 0;
        if (width <= 0 || height <= 0) { setMaskState({ url: maskUrl }); return; }
        const canvas = document.createElement('canvas');
        canvas.width = width; canvas.height = height;
        const context = canvas.getContext('2d', { willReadFrequently: true });
        if (!context) { setMaskState({ url: maskUrl }); return; }
        context.drawImage(image, 0, 0, width, height);
        const data = context.getImageData(0, 0, width, height).data;
        let validCount = 0;
        for (let index = 0; index < data.length; index += 4)
          if ((data[index] + data[index + 1] + data[index + 2]) / 3 >= 128) validCount++;
        const tinted = document.createElement('canvas');
        tinted.width = width; tinted.height = height;
        const tintContext = tinted.getContext('2d');
        if (tintContext) {
          const pixels = tintContext.createImageData(width, height);
          for (let index = 0; index < data.length; index += 4) {
            const valid = (data[index] + data[index + 1] + data[index + 2]) / 3 >= 128;
            if (valid) continue;
            pixels.data[index] = 255; pixels.data[index + 1] = 77; pixels.data[index + 2] = 79; pixels.data[index + 3] = 120;
          }
          tintContext.putImageData(pixels, 0, 0);
        }
        setMaskState({
          url: maskUrl, image: tintContext ? tinted : undefined,
          buffer: createPixelBuffer(data, width, height), ratio: validCount / (width * height)
        });
      } catch {
        setMaskState({ url: maskUrl });
      }
    };
    image.onerror = () => { if (!cancelled) setMaskState({ url: maskUrl }); };
    image.src = maskUrl;
    return () => { cancelled = true; image.onload = null; image.onerror = null; };
  }, [maskUrl, entry?.width, entry?.height]);

  const currentMask = maskState?.url === maskUrl ? maskState : undefined;
  const summaryRatio = finiteNumber(summary?.validRatio) ? summary!.validRatio as number : undefined;
  const validRatio = summaryRatio ?? currentMask?.ratio;
  const overlay = useMemo<ValidMaskOverlay | undefined>(() => {
    if (!undistortNodeId || validRatio === undefined || (entry && !sizesMatch)) return undefined;
    const invalidRatio = Math.max(0, 1 - validRatio);
    const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
    const label = guaranteeNote
      ? text(`有效区 ${(validRatio * 100).toFixed(1)}% · ${guaranteeNote}`, `Valid region ${(validRatio * 100).toFixed(1)}% · ${guaranteeNote}`)
      : text(`有效区 ${(validRatio * 100).toFixed(1)}% · ${invalidLabel ?? '黑边'} ${(invalidRatio * 100).toFixed(1)}%`,
        `Valid region ${(validRatio * 100).toFixed(1)}% · ${invalidLabel ?? 'black border'} ${(invalidRatio * 100).toFixed(1)}%`);
    return {
      image: currentMask?.image,
      width: entry?.width ?? displayedSource.width ?? 0,
      height: entry?.height ?? displayedSource.height ?? 0,
      label
    };
  }, [undistortNodeId, validRatio, entry, sizesMatch, currentMask?.image, displayedSource.width, displayedSource.height, lang, invalidLabel, guaranteeNote]);

  const usage = useMemo(() => {
    if (!checkUsage || !undistortNodeId || !currentMask?.buffer) return undefined;
    return evaluateValidRegionUsage(currentMask.buffer, {
      width: displayedSource.width || currentMask.buffer.width,
      height: displayedSource.height || currentMask.buffer.height,
      roi, geometry
    });
  }, [checkUsage, undistortNodeId, currentMask?.buffer, displayedSource.width, displayedSource.height, roi, geometry]);

  return { overlay, usage, undistortNodeId, validRatio, summary };
}
