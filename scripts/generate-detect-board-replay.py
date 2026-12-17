"""Generate detectBoard replay fixtures: near-edge, local highlight, equidistant decoys.

These images are deterministic (no random noise) so the regression tests can assert that
raw candidates exist but are never committed as calibration views.
"""
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "samples" / "test_images" / "calibration" / "Unlabeled"
OUT.mkdir(parents=True, exist_ok=True)

WIDTH, HEIGHT = 480, 360
SPACING = 30
RADIUS = 8
COLUMNS, ROWS = 7, 5
ORIGIN_X, ORIGIN_Y = 70, 60


def dots(image: np.ndarray, columns: int, rows: int, ox: int, oy: int, step: int, radius: int = RADIUS) -> None:
    for row in range(rows):
        for col in range(columns):
            cv2.circle(image, (ox + col * step, oy + row * step), radius, 0, -1, cv2.LINE_AA)


def write(name: str, image: np.ndarray) -> None:
    path = OUT / name
    # cv2.imwrite rejects non-ASCII directories on Windows, so encode then write bytes.
    ok, encoded = cv2.imencode(".png", image)
    if not ok:
        raise RuntimeError(f"Failed to encode {name}")
    encoded.tofile(str(path))
    print(path.relative_to(ROOT))


# 1. Near-edge: last column is cut off by the right border -> a complete grid cannot be fitted.
near = np.full((HEIGHT, WIDTH), 255, np.uint8)
dots(near, COLUMNS, ROWS, WIDTH - SPACING * (COLUMNS - 1) + 4, ORIGIN_Y, SPACING)
write("board-replay-near-edge.png", near)

# 2. Local highlight: a bright specular patch erases three dots in the middle.
highlight = np.full((HEIGHT, WIDTH), 255, np.uint8)
dots(highlight, COLUMNS, ROWS, ORIGIN_X, ORIGIN_Y, SPACING)
cv2.ellipse(highlight, (ORIGIN_X + 3 * SPACING, ORIGIN_Y + 2 * SPACING), (52, 34), 0, 0, 360, 255, -1, cv2.LINE_AA)
write("board-replay-local-highlight.png", highlight)

# 3. Equidistant decoys: a half-pitch replica of the grid doubles the candidate count.
decoys = np.full((HEIGHT, WIDTH), 255, np.uint8)
dots(decoys, COLUMNS, ROWS, ORIGIN_X, ORIGIN_Y, SPACING)
dots(decoys, COLUMNS - 1, ROWS - 1, ORIGIN_X + SPACING // 2, ORIGIN_Y + SPACING // 2, SPACING, RADIUS - 2)
write("board-replay-equidistant-decoys.png", decoys)
