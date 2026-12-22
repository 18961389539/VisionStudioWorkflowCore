import { useMemo } from 'react';
import type { VisionOverlay } from '../domain/types';

/** 覆盖层按节点筛选：不选=显示全部；选了=只显示所选节点的覆盖层。 */
export function useImageViewerOverlays(overlays: VisionOverlay[], overlayFilter: string[]) {
  return useMemo(() => {
    const nodeIds: string[] = [];
    overlays.forEach((overlay) => {
      if (overlay.nodeId && !nodeIds.includes(overlay.nodeId)) nodeIds.push(overlay.nodeId);
    });
    const visible = overlayFilter.length === 0 ? overlays : overlays.filter((overlay) => overlay.nodeId && overlayFilter.includes(overlay.nodeId));
    return { overlayNodeIds: nodeIds, visibleOverlays: visible };
  }, [overlays, overlayFilter]);
}
