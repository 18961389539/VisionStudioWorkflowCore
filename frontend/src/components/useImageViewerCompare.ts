import { useEffect, useState } from 'react';

type Params = {
  previewUrl?: string;
  comparisonUrl?: string;
  comparisonWidth?: number;
  comparisonHeight?: number;
  imageWidth?: number;
  imageHeight?: number;
};

/**
 * 图像对比模式：按住对比（临时全屏切到对比图）与左右分屏对比（两图共享同一视口变换）。
 * 分屏要求两张图尺寸一致（或未声明尺寸）；切换图像/来源时恢复为未对比状态。
 */
export function useImageViewerCompare({ previewUrl, comparisonUrl, comparisonWidth, comparisonHeight, imageWidth, imageHeight }: Params) {
  const [holding, setHolding] = useState(false);
  const [split, setSplit] = useState(false);
  const [splitPercent, setSplitPercent] = useState(50);
  const available = Boolean(comparisonUrl);
  const sizeCompatible = (!comparisonWidth || !imageWidth || comparisonWidth === imageWidth)
    && (!comparisonHeight || !imageHeight || comparisonHeight === imageHeight);

  useEffect(() => {
    setHolding(false);
    setSplit(false);
    setSplitPercent(50);
  }, [previewUrl, comparisonUrl]);

  useEffect(() => {
    if (!holding) return;
    const release = () => setHolding(false);
    window.addEventListener('pointerup', release);
    window.addEventListener('pointercancel', release);
    window.addEventListener('blur', release);
    return () => {
      window.removeEventListener('pointerup', release);
      window.removeEventListener('pointercancel', release);
      window.removeEventListener('blur', release);
    };
  }, [holding]);

  const splitActive = available && split && sizeCompatible && !holding;
  return {
    available,
    holding: available && holding && !splitActive,
    splitAvailable: available && sizeCompatible,
    splitActive,
    splitPercent,
    setSplitPercent,
    startHold: () => { if (available) { setSplit(false); setHolding(true); } },
    endHold: () => setHolding(false),
    toggleSplit: () => { if (!available || !sizeCompatible) return; setHolding(false); setSplit((value) => !value); },
  };
}
