# -*- coding: utf-8 -*-
"""Second batch of synthetic test images for VisionStudio local samples."""
import os
import cv2
import numpy as np

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(SCRIPT_DIR, '..', '..', 'samples', 'test_images'))
SRC = os.path.join(SCRIPT_DIR, '_work')
rng = np.random.default_rng(20261203)


def imread(path, flags=cv2.IMREAD_GRAYSCALE):
    return cv2.imdecode(np.fromfile(path, dtype=np.uint8), flags)


def imwrite(path, img):
    ok, buf = cv2.imencode('.png', img)
    if not ok:
        raise RuntimeError('encode failed: ' + path)
    buf.tofile(path)


def save(rel, img):
    path = os.path.join(ROOT, rel)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    imwrite(path, img)
    print('generated', rel, img.shape)


def add_noise(img, sigma):
    noise = rng.normal(0, sigma, img.shape)
    return np.clip(img.astype(np.float32) + noise, 0, 255).astype(np.uint8)


# ---------------- codes ----------------

def codes_batch():
    bar = imread(os.path.join(SRC, 'barcode-base.png'))
    qr = imread(os.path.join(SRC, 'qr-base.png'))
    dm = imread(os.path.join(SRC, 'dm-base.png'))

    # standalone DataMatrix
    save('codes-and-ocr/Unlabeled/datamatrix-sample-02.png', dm)

    # rotated QR (90 degrees)
    save('codes-and-ocr/Unlabeled/qr-sample-03-rot90.png', np.rot90(qr, k=1).copy())

    # low-contrast Code128
    low = np.where(bar < 128, 110, 175).astype(np.uint8)
    low = add_noise(low, 2.5)
    save('codes-and-ocr/Unlabeled/barcode-code128-lowcontrast.png', low)

    # three symbologies in one frame, native sizes so modules stay exact
    canvas = np.full((700, 1600), 255, np.uint8)
    canvas[150:550, 40:440] = qr
    canvas[240:460, 520:1120] = bar
    canvas[150:550, 1120:1520] = dm
    save('codes-and-ocr/Unlabeled/codes-multi.png', canvas)

    # OCR text-only label
    label = np.full((640, 960), 245, np.uint8)
    cv2.rectangle(label, (40, 40), (920, 600), 200, 2)
    for i, line in enumerate(['LOT 20261203', 'SN 006731', 'STATUS PASS']):
        cv2.putText(label, line, (90, 220 + i * 120), cv2.FONT_HERSHEY_DUPLEX, 1.5, 25, 4, cv2.LINE_AA)
    save('codes-and-ocr/Unlabeled/ocr-text-lines.png', label)


# ---------------- calibration ----------------

def checkerboard_perspective_strong(rel):
    S = 4
    W, H = 1280, 960
    sq, cols, rows = 70, 10, 7
    board = np.full((rows * sq, cols * sq), 245, np.uint8)
    for r in range(rows):
        for c in range(cols):
            if (r + c) % 2 == 0:
                board[r * sq:(r + 1) * sq, c * sq:(c + 1) * sq] = 25
    canvas = np.full((H * S, W * S), 245, np.uint8)
    x0, y0 = (W - board.shape[1]) // 2, (H - board.shape[0]) // 2
    canvas[y0 * S:(y0 + board.shape[0]) * S, x0 * S:(x0 + board.shape[1]) * S] = cv2.resize(
        board, None, fx=S, fy=S, interpolation=cv2.INTER_NEAREST)
    src = np.float32([[x0, y0], [x0 + board.shape[1], y0],
                      [x0 + board.shape[1], y0 + board.shape[0]], [x0, y0 + board.shape[0]]]) * S
    dst = np.float32([(380, 250), (930, 180), (1020, 690), (240, 760)]) * S
    m = cv2.getPerspectiveTransform(src, dst)
    canvas = cv2.warpPerspective(canvas, m, (W * S, H * S), flags=cv2.INTER_LINEAR, borderValue=245)
    save(rel, cv2.resize(canvas, (W, H), interpolation=cv2.INTER_AREA))


def circle_grid_tilted(rel):
    S = 4
    W, H = 1280, 960
    cols, rows, spacing, radius = 7, 5, 70, 16
    canvas = np.full((H * S, W * S), 245, np.uint8)
    gw, gh = (cols - 1) * spacing, (rows - 1) * spacing
    x0, y0 = (W - gw) // 2, (H - gh) // 2
    for r in range(rows):
        for c in range(cols):
            cv2.circle(canvas, ((x0 + c * spacing) * S, (y0 + r * spacing) * S), radius * S, 25, -1, cv2.LINE_AA)
    m = cv2.getRotationMatrix2D((W * S / 2, H * S / 2), 15, 1.0)
    canvas = cv2.warpAffine(canvas, m, (W * S, H * S), flags=cv2.INTER_LINEAR, borderValue=245)
    src = np.float32([[x0, y0], [x0 + gw, y0], [x0 + gw, y0 + gh], [x0, y0 + gh]]) * S
    dst = np.float32([(350, 300), (950, 260), (995, 680), (305, 720)]) * S
    p = cv2.getPerspectiveTransform(src, dst)
    canvas = cv2.warpPerspective(canvas, p, (W * S, H * S), flags=cv2.INTER_LINEAR, borderValue=245)
    save(rel, cv2.resize(canvas, (W, H), interpolation=cv2.INTER_AREA))


# ---------------- defect inspection ----------------

def surface(rel, defect=None, seed=1, base=205, vignette=0.10):
    h, w, S = 720, 960, 2
    cv2.setRNGSeed(seed)
    canvas = np.full((h * S, w * S), 35, np.uint8)
    x0, y0, x1, y1 = 180 * S, 110 * S, 780 * S, 610 * S
    cv2.rectangle(canvas, (x0, y0), (x1, y1), base, -1)
    cv2.rectangle(canvas, (x0, y0), (x1, y1), max(0, base - 30), 2 * S)
    cv2.circle(canvas, (230 * S, 160 * S), 10 * S, 80, -1)
    cv2.circle(canvas, (730 * S, 560 * S), 10 * S, 80, -1)
    img = cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA).astype(np.float32)
    yy, xx = np.mgrid[0:h, 0:w]
    img *= 1.0 - vignette * (((xx - w / 2) ** 2 / (w / 2) ** 2 + (yy - h / 2) ** 2 / (h / 2) ** 2) / 2)
    img = np.clip(img + rng.normal(0, 2.5, (h, w)), 0, 255)

    if defect == 'edge-chip':
        notch = np.zeros((h, w), np.uint8)
        pts = np.array([[780, 300], [780, 372], [742, 344], [742, 312]], np.int32)
        cv2.fillPoly(notch, [pts], 255)
        notch = cv2.GaussianBlur(notch, (0, 0), 1.2)
        m = notch.astype(np.float32) / 255.0
        img = img * (1 - m) + 35 * m
        for (px, py, pr) in [(700, 220, 5), (320, 520, 4), (600, 480, 3)]:
            dot = np.zeros((h, w), np.uint8)
            cv2.circle(dot, (px, py), pr, 255, -1)
            dot = cv2.GaussianBlur(dot, (0, 0), 1.0)
            md = dot.astype(np.float32) / 255.0
            img = img * (1 - md) + 70 * md
    elif defect == 'discoloration':
        patch = np.zeros((h, w), np.uint8)
        cv2.ellipse(patch, (430, 340), (110, 85), -15, 0, 360, 255, -1)
        patch = cv2.GaussianBlur(patch, (0, 0), 28)
        m = (patch.astype(np.float32) / 255.0) * 0.8
        img = img * (1 - m) + (base - 52) * m

    save(rel, np.clip(img, 0, 255).astype(np.uint8))


# ---------------- measurement ----------------

def line_spacing(rel):
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    cv2.rectangle(canvas, (140 * S, 287 * S), (820 * S, 313 * S), 210, -1)
    cv2.rectangle(canvas, (140 * S, 407 * S), (820 * S, 433 * S), 210, -1)
    save(rel, add_noise(cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA), 2.5))


def angle_lines(rel):
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    cv2.line(canvas, (380 * S, 360 * S), (680 * S, 236 * S), 210, 5 * S, cv2.LINE_AA)
    cv2.line(canvas, (380 * S, 360 * S), (680 * S, 484 * S), 210, 5 * S, cv2.LINE_AA)
    save(rel, add_noise(cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA), 2.5))


def concentric(rel):
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    cv2.circle(canvas, (480 * S, 360 * S), 150 * S, 210, 5 * S, cv2.LINE_AA)
    cv2.circle(canvas, (480 * S, 360 * S), 90 * S, 210, 5 * S, cv2.LINE_AA)
    save(rel, add_noise(cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA), 2.5))


def c_shape(rel):
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    cv2.circle(canvas, (480 * S, 360 * S), 170 * S, 210, -1, cv2.LINE_AA)
    cv2.circle(canvas, (480 * S, 360 * S), 145 * S, 35, -1, cv2.LINE_AA)
    cv2.rectangle(canvas, (480 * S, 330 * S), (700 * S, 390 * S), 35, -1)
    save(rel, add_noise(cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA), 2.5))


# ---------------- shape matching ----------------

def connector_sprite():
    ref = imread(os.path.join(ROOT, 'shape-matching/Unlabeled/scene-connector-0deg.png'))
    mask = (ref > 100).astype(np.uint8)
    n, lab, stats, _ = cv2.connectedComponentsWithStats(mask, 8)
    idx = 1 + int(np.argmax(stats[1:, cv2.CC_STAT_AREA]))
    x, y = stats[idx, cv2.CC_STAT_LEFT], stats[idx, cv2.CC_STAT_TOP]
    bw, bh = stats[idx, cv2.CC_STAT_WIDTH], stats[idx, cv2.CC_STAT_HEIGHT]
    pad = 3
    spr = ref[max(0, y - pad):y + bh + pad, max(0, x - pad):x + bw + pad]
    return spr, (spr > 100).astype(np.uint8)


def paste(canvas, sprite, smask, center, angle, scale=1.0):
    h, w = sprite.shape
    m = cv2.getRotationMatrix2D((w / 2, h / 2), angle, scale)
    cos, sin = abs(m[0, 0]), abs(m[0, 1])
    nw, nh = int(h * sin + w * cos) + 2, int(h * cos + w * sin) + 2
    m[0, 2] += nw / 2 - w / 2
    m[1, 2] += nh / 2 - h / 2
    rs = cv2.warpAffine(sprite, m, (nw, nh), flags=cv2.INTER_LINEAR, borderValue=0)
    rm = cv2.warpAffine(smask * 255, m, (nw, nh), flags=cv2.INTER_LINEAR, borderValue=0)
    x0, y0 = int(center[0] - nw / 2), int(center[1] - nh / 2)
    roi = canvas[y0:y0 + nh, x0:x0 + nw]
    a = rm.astype(np.float32) / 255.0
    roi[:] = (rs.astype(np.float32) * a + roi.astype(np.float32) * (1 - a)).astype(np.uint8)


def shape_scene(rel, targets, occlusion=None, seed=1):
    cv2.setRNGSeed(seed)
    canvas = add_noise(np.full((720, 960), 26, np.uint8), 4.0)
    spr, m = connector_sprite()
    for (cx, cy, ang, scale) in targets:
        paste(canvas, spr, m, (cx, cy), ang, scale)
    if occlusion is not None:
        x, y, ww, hh = occlusion
        cv2.rectangle(canvas, (x, y), (x + ww, y + hh), 22, -1)
    save(rel, canvas)


# ---------------- stitching ----------------

def stitch_pair():
    w, h = 1600, 900
    cv2.setRNGSeed(77)
    scene = add_noise(np.full((h, w), 32, np.uint8), 4.0)
    shapes = [
        ('circle', (260, 180, 60)), ('rect', (420, 140, 120, 80)),
        ('circle', (650, 300, 45)), ('rect', (800, 520, 160, 90)),
        ('circle', (1000, 200, 70)), ('rect', (1180, 640, 140, 100)),
        ('circle', (1350, 380, 55)), ('rect', (300, 640, 180, 110)),
        ('circle', (560, 760, 40)), ('rect', (980, 420, 90, 150)),
    ]
    for s in shapes:
        if s[0] == 'circle':
            cx, cy, rr = s[1]
            cv2.circle(scene, (cx, cy), rr, 190, -1, cv2.LINE_AA)
            cv2.circle(scene, (cx, cy), rr, 120, 3, cv2.LINE_AA)
        else:
            x, y, ww, hh = s[1]
            cv2.rectangle(scene, (x, y), (x + ww, y + hh), 170, -1)
            cv2.rectangle(scene, (x, y), (x + ww, y + hh), 90, 3)
    for k in range(18):
        p1 = (int(rng.integers(100, 1500)), int(rng.integers(80, 820)))
        p2 = (p1[0] + int(rng.integers(-120, 120)), p1[1] + int(rng.integers(-120, 120)))
        cv2.line(scene, p1, p2, int(rng.integers(90, 220)), int(rng.integers(2, 5)), cv2.LINE_AA)
    save('stitching/Unlabeled/stitch-left.png', scene[:, 0:1000].copy())
    save('stitching/Unlabeled/stitch-right.png', scene[:, 600:1600].copy())


# ---------------- image quality ----------------

def quality_pair():
    w, h = 960, 720
    cv2.setRNGSeed(99)
    base = add_noise(np.full((h, w), 40, np.uint8), 5.0)
    sq = 40
    for r in range(6):
        for c in range(8):
            if (r + c) % 2 == 0:
                x, y = 100 + c * sq, 180 + r * sq
                cv2.rectangle(base, (x, y), (x + sq, y + sq), 200, -1)
    cv2.circle(base, (760, 240), 70, 150, 5, cv2.LINE_AA)
    cv2.line(base, (180, 620), (780, 620), 190, 4, cv2.LINE_AA)
    sharp = add_noise(base, 6.0)
    blurred = cv2.GaussianBlur(base, (0, 0), 4.0)
    save('quality/Unlabeled/quality-sharp.png', sharp)
    save('quality/Unlabeled/quality-blurred.png', blurred)


codes_batch()
checkerboard_perspective_strong('calibration/Unlabeled/checkerboard-9x6-perspective-strong.png')
circle_grid_tilted('calibration/Unlabeled/circle-grid-7x5-tilted.png')
surface('defect-inspection/OK/surface-clean-04.png', seed=21, base=198, vignette=0.12)
surface('defect-inspection/NG/surface-edge-chip-06.png', defect='edge-chip', seed=22, base=198, vignette=0.12)
surface('defect-inspection/NG/surface-discoloration-07.png', defect='discoloration', seed=23, base=198, vignette=0.12)
line_spacing('measurement/Unlabeled/line-spacing-pair.png')
angle_lines('measurement/Unlabeled/angle-between-lines.png')
concentric('measurement/Unlabeled/concentric-circles.png')
c_shape('measurement/Unlabeled/wall-thickness-cshape.png')
shape_scene('shape-matching/Unlabeled/scene-connector-scaled-12deg.png', [(480, 360, 12, 1.3)], seed=31)
shape_scene('shape-matching/Unlabeled/scene-connector-partial-occlusion.png', [(480, 360, 35, 1.0)],
            occlusion=(430, 350, 230, 140), seed=32)
shape_scene('shape-matching/Unlabeled/scene-connector-two-same.png',
            [(300, 250, 0, 1.0), (660, 470, 0, 1.0)], seed=33)
stitch_pair()
quality_pair()
