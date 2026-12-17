import type { KeyboardEvent as ReactKeyboardEvent } from 'react';

/** + / - / 0 / 1 只在查看器自身聚焦时接管；输入框与下拉框仍保留原生编辑行为。 */
export function handleViewerKeyDown(
  event: ReactKeyboardEvent<HTMLDivElement>,
  actions: { zoomBy: (factor: number) => void; fit: () => void; oneToOne: () => void },
) {
  if (event.altKey || event.ctrlKey || event.metaKey) return;
  const target = event.target as HTMLElement;
  if (target.closest('input, textarea, select, [contenteditable="true"], .ant-select-dropdown')) return;
  if (event.key === '+' || event.key === '=') {
    event.preventDefault(); event.stopPropagation(); actions.zoomBy(1.2);
  } else if (event.key === '-' || event.key === '_') {
    event.preventDefault(); event.stopPropagation(); actions.zoomBy(1 / 1.2);
  } else if (event.key === '0') {
    event.preventDefault(); event.stopPropagation(); actions.fit();
  } else if (event.key === '1') {
    event.preventDefault(); event.stopPropagation(); actions.oneToOne();
  }
}
