import '@testing-library/jest-dom/vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import PlanarCalibrationPreview from '../components/PlanarCalibrationPreview';
import type { CalibrationResidual } from '../domain/types';

afterEach(cleanup);

function residual(patch: Partial<CalibrationResidual> & Pick<CalibrationResidual, 'index' | 'worldX' | 'worldY' | 'imageX' | 'imageY'>): CalibrationResidual {
  const dx = patch.dx ?? 0;
  const dy = patch.dy ?? 0;
  return {
    source: 'fit',
    predictedX: patch.worldX + dx,
    predictedY: patch.worldY + dy,
    error: Math.hypot(dx, dy),
    dx, dy,
    ...patch
  };
}

describe('PlanarCalibrationPreview', () => {
  it('draws residual arrows, keeps the worst index, and marks an outside verification point', () => {
    const residuals = [
      residual({ index: 0, imageX: 0, imageY: 0, worldX: 0, worldY: 0, dx: 0.2, dy: 0 }),
      residual({ index: 1, imageX: 10, imageY: 0, worldX: 10, worldY: 0, dx: 0, dy: 1.2 }),
      residual({ index: 2, imageX: 10, imageY: 8, worldX: 10, worldY: 8 }),
      residual({ index: 3, imageX: 0, imageY: 8, worldX: 0, worldY: 8 })
    ];
    const outside = residual({ index: 9, imageX: 40, imageY: 4, worldX: 40, worldY: 4, source: 'Verification' });
    render(<PlanarCalibrationPreview residuals={residuals} verification={[outside]} unit="mm" />);

    expect(screen.getByTestId('planar-worst-index')).toHaveTextContent('最差点 #1');
    expect(screen.getByTestId('planar-coverage-hull')).toBeInTheDocument();
    expect(screen.getAllByTestId('planar-error-arrow').length).toBeGreaterThan(0);
    expect(screen.getAllByTestId('planar-error-arrow').some((arrow) => arrow.getAttribute('data-worst') === 'true')).toBe(true);
    expect(screen.getByTestId('planar-extrapolation-point')).toBeInTheDocument();
    expect(screen.getByTestId('planar-extrapolation-note')).toHaveTextContent('覆盖区外量测属于外推');
    expect(screen.getByTestId('planar-extrapolation-note')).toHaveTextContent('#9');
  });
});
