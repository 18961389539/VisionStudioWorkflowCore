# -*- coding: utf-8 -*-
"""Third batch of synthetic test images for VisionStudio local samples."""
import os
import cv2
import numpy as np

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(SCRIPT_DIR, '..', '..', 'samples', 'test_images'))
SRC = os.path.join(SCRIPT_DIR, '_work')
rng = np.random.default_rng(20261204)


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
    print('generated', rel, img.shape, img.dtype)


def add_noise(img, sigma):
    noise = rng.normal(0, sigma, img.shape)
    return np.clip(img.astype(np.float32) + noise, 0, 255).astype(np.uint8)


# ---------------- calibration / markers ----------------

def aruco_single():
    aruco = cv2.aruco
    d = aruco.getPredefinedDictionary(aruco.DICT_6X6_250)
    marker = aruco.generateImageMarker(d, 23, 700)
    canvas = np.full((900, 900), 255, np.uint8)
    canvas[100:800, 100:800] = marker
    save('calibration/Unlabeled/aruco-6x6-id23.png', canvas)


def aruco_multi():
    aruco = cv2.aruco
    d = aruco.getPredefinedDictionary(aruco.DICT_6X6_250)
    canvas = np.full((960, 1280), 255, np.uint8)
    for mid, (x, y) in [(1, (120, 140)), (2, (500, 380)), (3, (880, 160))]:
        m = aruco.generateImageMarker(d, mid, 240)
        canvas[y:y + 240, x:x + 240] = m
    save('calibration/Unlabeled/aruco-multi-3.png', canvas)


def charuco_board():
    aruco = cv2.aruco
    d = aruco.getPredefinedDictionary(aruco.DICT_6X6_250)
    board = aruco.CharucoBoard((5, 7), 100, 70, d)
    img = board.generateImage((500, 700), marginSize=20, borderBits=1)
    canvas = np.full((960, 1280), 255, np.uint8)
    canvas[130:830, 390:890] = img
    save('calibration/Unlabeled/charuco-5x7.png', canvas)


def asymmetric_grid():
    S = 4
    W, H = 1280, 960
    cols, rows, spacing, radius = 4, 11, 60, 16
    canvas = np.full((H * S, W * S), 245, np.uint8)
    gw = (cols - 1) * spacing + spacing // 2
    gh = (rows - 1) * spacing
    x0, y0 = (W - gw) // 2, (H - gh) // 2
    for r in range(rows):
        for c in range(cols):
            cx = x0 + c * spacing + (spacing // 2 if r % 2 else 0)
            cy = y0 + r * spacing
            cv2.circle(canvas, (cx * S, cy * S), radius * S, 25, -1, cv2.LINE_AA)
    save('calibration/Unlabeled/circle-grid-4x11-asymmetric.png',
         cv2.resize(canvas, (W, H), interpolation=cv2.INTER_AREA))


# ---------------- codes ----------------

def qr_inverted():
    qr = imread(os.path.join(SRC, 'qr-base.png'))
    save('codes-and-ocr/Unlabeled/qr-sample-inverted.png', 255 - qr)


def ocr_images():
    label = np.full((640, 960), 245, np.uint8)
    for i, line in enumerate(['LOT 20261204', 'SN 007512', 'STATUS PASS']):
        cv2.putText(label, line, (90, 220 + i * 120), cv2.FONT_HERSHEY_DUPLEX, 1.5, 25, 4, cv2.LINE_AA)
    save('codes-and-ocr/Unlabeled/ocr-text-rot90.png', np.rot90(label, k=1).copy())

    low = np.full((640, 960), 175, np.uint8)
    for i, line in enumerate(['LOT 20261204', 'SN 007512', 'STATUS PASS']):
        cv2.putText(low, line, (90, 220 + i * 120), cv2.FONT_HERSHEY_DUPLEX, 1.5, 120, 5, cv2.LINE_AA)
    save('codes-and-ocr/Unlabeled/ocr-text-lowcontrast.png', add_noise(low, 3.0))


# ---------------- defect references ----------------

def surface(rel, defect=None, seed=1, base=198, vignette=0.12):
    h, w, S = 720, 960, 2
    cv2.setRNGSeed(seed)
    canvas = np.full((h * S, w * S), 35, np.uint8)
    x0, y0, x1, y1 = 180 * S, 110 * S, 780 * S, 610 * S
    cv2.rectangle(canvas, (x0, y0), (x1, y1), base, -1)
    cv2.rectangle(canvas, (x0, y0), (x1, y1), base - 30, 2 * S)
    cv2.circle(canvas, (230 * S, 160 * S), 10 * S, 80, -1)
    cv2.circle(canvas, (730 * S, 560 * S), 10 * S, 80, -1)
    img = cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA).astype(np.float32)
    yy, xx = np.mgrid[0:h, 0:w]
    img *= 1.0 - vignette * (((xx - w / 2) ** 2 / (w / 2) ** 2 + (yy - h / 2) ** 2 / (h / 2) ** 2) / 2)
    img += rng.normal(0, 3.0, (h, w))
    if defect == 'scratch':
        layer = np.zeros((h, w), np.uint8)
        cv2.line(layer, (320, 300), (640, 470), 255, 3, cv2.LINE_AA)
        layer = cv2.GaussianBlur(layer, (0, 0), 0.8)
        m = layer.astype(np.float32) / 255.0
        img = img * (1 - m) + 95 * m
    save(rel, np.clip(img, 0, 255).astype(np.uint8))


# ---------------- measurement ----------------

def caliper_array():
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    for x in (150, 270, 390, 510, 630, 750):
        cv2.rectangle(canvas, (x * S, 170 * S), ((x + 60) * S, 550 * S), 210, -1)
    save('measurement/Unlabeled/caliper-array-edges.png',
         add_noise(cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA), 2.5))


def circle_spacing():
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    cv2.circle(canvas, (330 * S, 360 * S), 60 * S, 210, -1, cv2.LINE_AA)
    cv2.circle(canvas, (630 * S, 360 * S), 60 * S, 210, -1, cv2.LINE_AA)
    save('measurement/Unlabeled/circle-spacing-pair.png',
         add_noise(cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA), 2.5))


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


def shape_clutter():
    cv2.setRNGSeed(55)
    canvas = add_noise(np.full((720, 960), 26, np.uint8), 4.0)
    spr, m = connector_sprite()
    paste(canvas, spr, m, (480, 360), 0)
    for k in range(14):
        p1 = (int(rng.integers(30, 330)), int(rng.integers(30, 690)))
        p2 = (p1[0] + int(rng.integers(40, 140)), p1[1] + int(rng.integers(-90, 90)))
        cv2.line(canvas, p1, p2, int(rng.integers(90, 190)), int(rng.integers(2, 4)), cv2.LINE_AA)
    for k in range(6):
        cv2.rectangle(canvas, (int(rng.integers(700, 900)), int(rng.integers(40, 640))),
                      (int(rng.integers(900, 950)), int(rng.integers(40, 680))), int(rng.integers(100, 180)), -1)
    save('shape-matching/Unlabeled/scene-connector-clutter.png', canvas)


# ---------------- flat field ----------------

def flat_field():
    h, w = 720, 960
    yy, xx = np.mgrid[0:h, 0:w]
    illum = 0.75 + 0.35 * (xx / w) - 0.06 * (((xx - w / 2) ** 2 / (w / 2) ** 2 + (yy - h / 2) ** 2 / (h / 2) ** 2) / 2)
    dark = np.clip(20 + rng.normal(0, 1.2, (h, w)), 0, 255).astype(np.uint8)
    bright = np.clip(220 * illum / illum.max() + rng.normal(0, 1.2, (h, w)), 0, 255)
    sample = np.clip(160 * illum / illum.max() + rng.normal(0, 2.5, (h, w)), 0, 255)
    mask = np.zeros((h, w), np.uint8)
    cv2.circle(mask, (350, 300), 70, 255, -1)
    cv2.rectangle(mask, (540, 380), (700, 520), 255, -1)
    mask = cv2.GaussianBlur(mask, (0, 0), 1.5)
    sample = sample * (1 - mask / 255.0 * 0.25) + 185 * (mask / 255.0) * 0.25
    save('flat-field/Unlabeled/flatfield-dark.png', dark)
    save('flat-field/Unlabeled/flatfield-bright.png', bright.astype(np.uint8))
    save('flat-field/Unlabeled/flatfield-uneven-sample.png', np.clip(sample, 0, 255).astype(np.uint8))


# ---------------- quality / exposure ----------------

def quality_variants():
    w, h = 960, 720
    base = add_noise(np.full((h, w), 120, np.uint8), 3.0)
    cv2.rectangle(base, (180, 140), (760, 560), 255, -1)
    cv2.circle(base, (480, 360), 90, 255, -1)
    save('quality/Unlabeled/quality-saturated.png', add_noise(base, 2.0))

    dark = np.full((h, w), 12, np.uint8)
    cv2.rectangle(dark, (260, 220), (700, 500), 22, -1)
    cv2.circle(dark, (480, 360), 80, 25, -1)
    save('quality/Unlabeled/quality-dark.png', add_noise(dark, 2.0))


# ---------------- 16-bit depth ----------------

def depth16():
    h, w = 720, 960
    img = np.full((h, w), 2200, np.uint16)
    cv2.rectangle(img, (180, 110), (780, 610), 30000, -1)
    cv2.rectangle(img, (180, 110), (780, 610), 24000, 4)
    cv2.circle(img, (230, 160), 12, 8000, -1)
    cv2.circle(img, (730, 560), 12, 8000, -1)
    noise = rng.normal(0, 250, (h, w)).astype(np.int32)
    img = np.clip(img.astype(np.int32) + noise, 0, 65535).astype(np.uint16)
    save('depth/Unlabeled/depth16-part.png', img)


aruco_single()
aruco_multi()
charuco_board()
asymmetric_grid()
qr_inverted()
ocr_images()
surface('defect-inspection/Unlabeled/reference-01.png', seed=41)
surface('defect-inspection/Unlabeled/reference-02.png', seed=42)
surface('defect-inspection/Unlabeled/reference-03.png', seed=43)
surface('defect-inspection/Unlabeled/inspect-scratch-01.png', defect='scratch', seed=44)
caliper_array()
circle_spacing()
shape_clutter()
flat_field()
quality_variants()
depth16()
