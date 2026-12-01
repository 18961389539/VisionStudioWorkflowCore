# -*- coding: utf-8 -*-
"""Generate additional synthetic test images for VisionStudio local samples."""
import os
import cv2
import numpy as np

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(SCRIPT_DIR, '..', '..', 'samples', 'test_images'))
rng = np.random.default_rng(20261201)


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


# ---------------- calibration ----------------

def checkerboard(angle=0.0, dst=None, rel=''):
    S = 4
    W, H = 1280, 960
    sq = 70
    cols, rows = 10, 7
    board = np.full((rows * sq, cols * sq), 245, np.uint8)
    for r in range(rows):
        for c in range(cols):
            if (r + c) % 2 == 0:
                board[r * sq:(r + 1) * sq, c * sq:(c + 1) * sq] = 25

    canvas = np.full((H * S, W * S), 245, np.uint8)
    x0 = (W - board.shape[1]) // 2
    y0 = (H - board.shape[0]) // 2
    canvas[y0 * S:(y0 + board.shape[0]) * S, x0 * S:(x0 + board.shape[1]) * S] = cv2.resize(
        board, None, fx=S, fy=S, interpolation=cv2.INTER_NEAREST)

    if angle:
        m = cv2.getRotationMatrix2D((W * S / 2, H * S / 2), angle, 1.0)
        canvas = cv2.warpAffine(canvas, m, (W * S, H * S), flags=cv2.INTER_LINEAR, borderValue=245)
    if dst is not None:
        src = np.float32([[x0, y0], [x0 + board.shape[1], y0],
                          [x0 + board.shape[1], y0 + board.shape[0]], [x0, y0 + board.shape[0]]]) * S
        d = np.float32(dst) * S
        m = cv2.getPerspectiveTransform(src, d)
        canvas = cv2.warpPerspective(canvas, m, (W * S, H * S), flags=cv2.INTER_LINEAR, borderValue=245)

    img = cv2.resize(canvas, (W, H), interpolation=cv2.INTER_AREA)
    save(rel, img)


def circle_grid(angle=8.0, rel=''):
    S = 4
    W, H = 1280, 960
    cols, rows, spacing, radius = 7, 5, 70, 16
    canvas = np.full((H * S, W * S), 245, np.uint8)
    gw = (cols - 1) * spacing
    gh = (rows - 1) * spacing
    x0 = (W - gw) // 2
    y0 = (H - gh) // 2
    for r in range(rows):
        for c in range(cols):
            cv2.circle(canvas, ((x0 + c * spacing) * S, (y0 + r * spacing) * S), radius * S, 25, -1,
                       lineType=cv2.LINE_AA)
    m = cv2.getRotationMatrix2D((W * S / 2, H * S / 2), angle, 1.0)
    canvas = cv2.warpAffine(canvas, m, (W * S, H * S), flags=cv2.INTER_LINEAR, borderValue=245)
    img = cv2.resize(canvas, (W, H), interpolation=cv2.INTER_AREA)
    save(rel, img)


# ---------------- defect inspection ----------------

def surface(rel, defect=None, seed=1):
    h, w, S = 720, 960, 2
    cv2.setRNGSeed(seed)
    canvas = np.full((h * S, w * S), 35, np.uint8)
    x0, y0, x1, y1 = 180 * S, 110 * S, 780 * S, 610 * S
    cv2.rectangle(canvas, (x0, y0), (x1, y1), 205, -1)
    cv2.rectangle(canvas, (x0, y0), (x1, y1), 175, 2 * S)
    cv2.circle(canvas, (230 * S, 160 * S), 10 * S, 80, -1)
    cv2.circle(canvas, (730 * S, 560 * S), 10 * S, 80, -1)
    img = cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA).astype(np.float32)

    yy, xx = np.mgrid[0:h, 0:w]
    vignette = 1.0 - 0.10 * (((xx - w / 2) ** 2 / (w / 2) ** 2 + (yy - h / 2) ** 2 / (h / 2) ** 2) / 2)
    img *= vignette
    img = np.clip(img + rng.normal(0, 2.5, (h, w)), 0, 255)

    if defect == 'dent':
        layer = np.zeros((h, w), np.uint8)
        cv2.ellipse(layer, (468, 342), (54, 34), 18, 0, 360, 255, -1)
        layer = cv2.GaussianBlur(layer, (0, 0), 4)
        m = layer.astype(np.float32) / 255.0
        img = img * (1 - m) + (112 + rng.normal(0, 2, (h, w))) * m
        core = np.zeros((h, w), np.uint8)
        cv2.ellipse(core, (468, 342), (30, 16), 18, 0, 360, 255, -1)
        core = cv2.GaussianBlur(core, (0, 0), 2)
        mc = core.astype(np.float32) / 255.0
        img = img * (1 - mc) + 92 * mc
    elif defect == 'scratches':
        layer = np.zeros((h, w), np.uint8)
        cv2.line(layer, (300, 250), (650, 520), 255, 3, cv2.LINE_AA)
        cv2.line(layer, (350, 480), (700, 200), 255, 2, cv2.LINE_AA)
        layer = cv2.GaussianBlur(layer, (0, 0), 0.8)
        m = layer.astype(np.float32) / 255.0
        img = img * (1 - m) + 95 * m

    save(rel, np.clip(img, 0, 255).astype(np.uint8))


# ---------------- measurement ----------------

def line_pair(rel, angle=3.0):
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    cv2.rectangle(canvas, (120 * S, 250 * S), (840 * S, 310 * S), 210, -1)
    cv2.rectangle(canvas, (120 * S, 470 * S), (840 * S, 530 * S), 210, -1)
    m = cv2.getRotationMatrix2D((w * S / 2, h * S / 2), angle, 1.0)
    canvas = cv2.warpAffine(canvas, m, (w * S, h * S), flags=cv2.INTER_LINEAR, borderValue=35)
    img = cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA)
    save(rel, add_noise(img, 2.5))


def hole_grid(rel):
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    cv2.rectangle(canvas, (180 * S, 150 * S), (780 * S, 570 * S), 205, -1)
    cv2.rectangle(canvas, (180 * S, 150 * S), (780 * S, 570 * S), 175, 2 * S)
    for r in range(3):
        for c in range(3):
            cv2.circle(canvas, ((330 + c * 150) * S, (260 + r * 100) * S), 22 * S, 45, -1)
    img = cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA)
    save(rel, add_noise(img, 2.5))


def rotated_rect(rel, angle=30.0):
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    cx, cy = 480.0, 360.0
    th = np.deg2rad(angle)
    c, s = np.cos(th), np.sin(th)

    def tp(dx, dy):
        return (int((cx + dx * c - dy * s) * S), int((cy + dx * s + dy * c) * S))

    rect = np.array([tp(-210, -100), tp(210, -100), tp(210, 100), tp(-210, 100)], np.int32)
    cv2.fillPoly(canvas, [rect], 205)
    cv2.circle(canvas, tp(-120, 0), 28 * S, 40, -1)
    cv2.circle(canvas, tp(110, 0), 16 * S, 40, -1)
    img = cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA)
    save(rel, add_noise(img, 2.5))


def thin_ring(rel):
    S = 2
    w, h = 960, 720
    canvas = np.full((h * S, w * S), 35, np.uint8)
    cv2.circle(canvas, (480 * S, 360 * S), 150 * S, 205, -1, cv2.LINE_AA)
    cv2.circle(canvas, (480 * S, 360 * S), 118 * S, 35, -1, cv2.LINE_AA)
    for k in range(4):
        a = np.deg2rad(45 + 90 * k)
        cv2.circle(canvas, (int((480 + 134 * np.cos(a)) * S), int((360 + 134 * np.sin(a)) * S)), 14 * S, 35, -1)
    img = cv2.resize(canvas, (w, h), interpolation=cv2.INTER_AREA)
    save(rel, add_noise(img, 2.5))


# ---------------- shape matching ----------------

def connector_sprite():
    ref = imread(os.path.join(ROOT, 'shape-matching/Unlabeled/scene-connector-0deg.png'))
    mask = (ref > 100).astype(np.uint8)
    n, lab, stats, _ = cv2.connectedComponentsWithStats(mask, 8)
    idx = 1 + int(np.argmax(stats[1:, cv2.CC_STAT_AREA]))
    x, y = stats[idx, cv2.CC_STAT_LEFT], stats[idx, cv2.CC_STAT_TOP]
    w, h = stats[idx, cv2.CC_STAT_WIDTH], stats[idx, cv2.CC_STAT_HEIGHT]
    pad = 3
    spr = ref[max(0, y - pad):y + h + pad, max(0, x - pad):x + w + pad]
    m = (spr > 100).astype(np.uint8)
    return spr, m


def paste(canvas, sprite, smask, center, angle, scale=1.0, gain=1.0, offset=0.0):
    h, w = sprite.shape
    m = cv2.getRotationMatrix2D((w / 2, h / 2), angle, scale)
    cos, sin = abs(m[0, 0]), abs(m[0, 1])
    nw, nh = int(h * sin + w * cos) + 2, int(h * cos + w * sin) + 2
    m[0, 2] += nw / 2 - w / 2
    m[1, 2] += nh / 2 - h / 2
    rs = cv2.warpAffine(sprite, m, (nw, nh), flags=cv2.INTER_LINEAR, borderValue=0)
    rm = cv2.warpAffine(smask * 255, m, (nw, nh), flags=cv2.INTER_LINEAR, borderValue=0)
    rs = np.clip(rs.astype(np.float32) * gain + offset, 0, 255).astype(np.uint8)
    x0, y0 = int(center[0] - nw / 2), int(center[1] - nh / 2)
    roi = canvas[y0:y0 + nh, x0:x0 + nw]
    a = rm.astype(np.float32) / 255.0
    roi[:] = (rs.astype(np.float32) * a + roi.astype(np.float32) * (1 - a)).astype(np.uint8)


def shape_scene(rel, targets, distractors=False, bg=26, sigma=4.0, gain=1.0, offset=0.0, seed=1):
    cv2.setRNGSeed(seed)
    h, w = 720, 960
    canvas = add_noise(np.full((h, w), bg, np.uint8), sigma)
    if distractors:
        cv2.circle(canvas, (762, 150), 42, 120, -1, cv2.LINE_AA)
        cv2.rectangle(canvas, (95, 530), (205, 590), 120, -1)
    spr, m = connector_sprite()
    for (cx, cy, ang) in targets:
        paste(canvas, spr, m, (cx, cy), ang, gain=gain, offset=offset)
    save(rel, canvas)


# ---------------- datamatrix + ocr composite ----------------

def dm_ocr(rel, src, texts):
    dm = imread(os.path.join(ROOT, src))
    canvas = np.full((600, 900), 250, np.uint8)
    canvas[60:60 + dm.shape[0], 240:240 + dm.shape[1]] = dm
    for i, line in enumerate(texts):
        cv2.putText(canvas, line, (660, 190 + i * 75), cv2.FONT_HERSHEY_DUPLEX, 1.15, 20, 3, cv2.LINE_AA)
    save(rel, canvas)


checkerboard(angle=12.0, rel='calibration/Unlabeled/checkerboard-9x6-rot12.png')
checkerboard(dst=[(340, 275), (960, 225), (1010, 690), (250, 720)],
             rel='calibration/Unlabeled/checkerboard-9x6-perspective.png')
circle_grid(angle=8.0, rel='calibration/Unlabeled/circle-grid-7x5-rot8.png')

surface('defect-inspection/OK/surface-clean-03.png', seed=3)
surface('defect-inspection/NG/surface-dent-04.png', defect='dent', seed=4)
surface('defect-inspection/NG/surface-scratch-05.png', defect='scratches', seed=5)

line_pair('measurement/Unlabeled/caliper-line-pair-02.png')
hole_grid('measurement/Unlabeled/contour-hole-grid-3x3.png')
rotated_rect('measurement/Unlabeled/rotated-rectangle-part-30deg.png', angle=30.0)
thin_ring('measurement/Unlabeled/circle-ring-thin.png')

shape_scene('shape-matching/Unlabeled/scene-connector-90deg.png', [(480, 360, 90)], seed=11)
shape_scene('shape-matching/Unlabeled/scene-connector-180deg.png', [(480, 360, 180)], seed=12)
shape_scene('shape-matching/Unlabeled/scene-connector-multi-3.png',
            [(280, 260, 0), (560, 300, 35), (700, 520, 70)], distractors=True, seed=13)
shape_scene('shape-matching/Unlabeled/scene-connector-lowcontrast.png', [(480, 360, 0)],
            bg=45, sigma=5.0, gain=0.62, offset=12.0, seed=14)

dm_ocr('codes-and-ocr/Unlabeled/datamatrix-and-ocr-02.png',
       'codes-and-ocr/Unlabeled/datamatrix-sample-01.png',
       ['LOT 20261202', 'SN 005120', 'STATUS PASS'])
