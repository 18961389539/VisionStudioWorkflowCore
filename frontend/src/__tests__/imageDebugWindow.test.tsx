import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { ImageDebugWindow } from '../components/ImageDebugWindow';
import type { PixelBuffer } from '../domain/imagePixels';

afterEach(() => cleanup());

function image(width: number, height: number, paint: (x: number, y: number) => number): PixelBuffer {
  const data = new Uint8ClampedArray(width * height * 4);
  for (let y = 0; y < height; y += 1) {
    for (let x = 0; x < width; x += 1) {
      const v = paint(x, y);
      const offset = (y * width + x) * 4;
      data[offset] = v;
      data[offset + 1] = v;
      data[offset + 2] = v;
      data[offset + 3] = 255;
    }
  }
  return { data, width, height, grayscale: false };
}

function mockRect(element: HTMLElement, width: number, height: number): void {
  Object.defineProperty(element, 'getBoundingClientRect', {
    value: () => ({ left: 0, top: 0, right: width, bottom: height, width, height, x: 0, y: 0, toJSON: () => ({}) }),
    configurable: true,
  });
}

describe('ImageDebugWindow', () => {
  it('updates the pointer readout with gray value on mouse move', () => {
    const buffer = image(10, 5, (x) => x * 10); // pixel (2,1) gray = 20
    render(<ImageDebugWindow buffer={buffer} />);
    const surface = screen.getByTestId('image-surface');
    mockRect(surface, 100, 50);

    fireEvent.mouseMove(surface, { clientX: 25, clientY: 15 }); // → x=2, y=1

    const readout = screen.getByTestId('readout');
    expect(readout.textContent).toContain('(2, 1)');
    expect(readout.textContent).toContain('灰度 20');
  });

  it('clamps ROI numeric edits into image bounds', () => {
    const buffer = image(10, 5, () => 128);
    render(<ImageDebugWindow buffer={buffer} />);
    const xInput = screen.getByTestId('roi-x') as HTMLInputElement;
    fireEvent.change(xInput, { target: { value: '-5' } });
    expect(screen.getByTestId('roi-readout').textContent).toContain('x0');
  });

  it('toggles synchronized zoom', () => {
    const buffer = image(4, 4, () => 0);
    render(<ImageDebugWindow buffer={buffer} />);
    const toggle = screen.getByTestId('sync-toggle');
    expect(toggle.textContent).toContain('开');
    fireEvent.click(toggle);
    expect(toggle.textContent).toContain('关');
  });
});