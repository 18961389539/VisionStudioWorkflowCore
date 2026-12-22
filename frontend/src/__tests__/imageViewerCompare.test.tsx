import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ImageViewer from '../components/ImageViewer';
import { overlays, stubResizeObserver } from './helpers/imageViewerHarness';

vi.mock('react-konva', async () => await import('./helpers/konvaMock'));

beforeEach(() => { stubResizeObserver(); });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('ImageViewer linked split compare', () => {
  it('toggles split comparison with a draggable position and keeps hold-to-compare', () => {
    render(<ImageViewer previewUrl="https://example.test/current.png" comparisonUrl="https://example.test/original.png"
      imageWidth={100} imageHeight={100} comparisonWidth={100} comparisonHeight={100} comparisonLabel="原图"
      overlays={overlays} roiEnabled={false} onRoiChange={() => {}} />);

    const split = screen.getByRole('button', { name: '左右分屏' });
    expect(split).toBeEnabled();
    fireEvent.click(split);
    expect(screen.getByRole('button', { name: '退出分屏' })).toHaveAttribute('aria-pressed', 'true');
    const range = screen.getByRole('slider', { name: '对比分屏位置' }) as HTMLInputElement;
    expect(range.value).toBe('50');
    fireEvent.change(range, { target: { value: '70' } });
    expect(screen.getByRole('slider', { name: '对比分屏位置' }).closest('span')?.textContent).toContain('70%');

    fireEvent.pointerDown(screen.getByRole('button', { name: /按住对比/ }));
    expect(screen.getByRole('button', { name: '松开恢复' })).toBeInTheDocument();
    fireEvent.pointerUp(window);
    expect(screen.getByRole('button', { name: /按住对比/ })).toBeInTheDocument();
  });

  it('does not offer split compare when image sizes differ', () => {
    render(<ImageViewer previewUrl="https://example.test/current.png" comparisonUrl="https://example.test/original.png"
      imageWidth={100} imageHeight={100} comparisonWidth={200} comparisonHeight={100}
      overlays={overlays} roiEnabled={false} onRoiChange={() => {}} />);
    expect(screen.queryByRole('button', { name: '左右分屏' })).toBeNull();
    expect(screen.getByRole('button', { name: /按住对比/ })).toBeInTheDocument();
  });
});
