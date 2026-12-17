# -*- coding: utf-8 -*-
"""Fourth batch of synthetic test images: ChArUco calibration-board edge-case playback samples.

Generates specular glare, partial occlusion and small tilted board fixtures under
samples/test_images/calibration/Unlabeled/. The board layout matches the existing
charuco-5x7.png fixture (5x7 squares, 100 px squares, 70 px markers, DICT_6X6_250).
"""
import os
import cv2
import numpy as np

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(SCRIPT_DIR, '..', '..', 'samples', 'test_images'))
rng = np.random.default_rng(20261217)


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


def charuco_board_image():
    aruco = cv2.aruco
    dictionary = aruco.getPredefinedDictionary(aruco.DICT_6X6_250)
    board = aruco.CharucoBoard((5, 7), 100, 70, dictionary)
    return board, board.generateImage((500, 700), marginSize=20, borderBits=1)


def background(height, width, base):
    yy, xx = np.mgrid[0:height, 0:width]
    gradient = base - 10 * (xx / width) - 6 * (yy / height)
    noise = rng.normal(0, 1.5, (height, width))
    return np.clip(gradient + noise, 0, 255).astype(np.uint8)


def charuco_specular():
    _, board = charuco_board_image()
    width, height = 1280, 960
    canvas = background(height, width, 236)
    x0, y0 = 370, 110
    canvas[y0:y0 + 700, x0:x0 + 500] = board
    yy, xx = np.mgrid[0:height, 0:width]
    cx, cy, rx, ry = 760, 300, 200, 150
    angle = np.deg2rad(-28)
    u = (xx - cx) * np.cos(angle) + (yy - cy) * np.sin(angle)
    v = -(xx - cx) * np.sin(angle) + (yy - cy) * np.cos(angle)
    glare = np.clip(1 - ((u / rx) ** 2 + (v / ry) ** 2), 0, 1) ** 0.55
    image = np.clip(canvas.astype(np.float32) + glare * 360, 0, 255).astype(np.uint8)
    save('calibration/Unlabeled/charuco-5x7-specular.png', image)


def charuco_occluded():
    _, board = charuco_board_image()
    width, height = 1280, 960
    canvas = background(height, width, 230)
    x0, y0 = 370, 110
    canvas[y0:y0 + 700, x0:x0 + 500] = board
    card = np.array([[660, 560], [900, 530], [930, 820], [690, 850]], np.int32)
    cv2.fillPoly(canvas, [card], 82)
    cv2.polylines(canvas, [card], True, 140, 4)
    image = np.clip(canvas.astype(np.float32) + rng.normal(0, 2.5, canvas.shape), 0, 255).astype(np.uint8)
    save('calibration/Unlabeled/charuco-5x7-occluded.png', image)


def charuco_small_tilted():
    _, board = charuco_board_image()
    width, height = 1280, 960
    canvas = background(height, width, 224)
    h, w = board.shape
    source = np.float32([[0, 0], [w, 0], [w, h], [0, h]])
    target = np.float32([[760, 400], [930, 425], [905, 720], [735, 690]])
    matrix = cv2.getPerspectiveTransform(source, target)
    warped = cv2.warpPerspective(board, matrix, (width, height), flags=cv2.INTER_LINEAR, borderValue=224)
    mask = cv2.warpPerspective(np.full((h, w), 255, np.uint8), matrix, (width, height), flags=cv2.INTER_NEAREST)
    canvas[mask > 0] = warped[mask > 0]
    image = np.clip(canvas.astype(np.float32) + rng.normal(0, 2.0, canvas.shape), 0, 255).astype(np.uint8)
    save('calibration/Unlabeled/charuco-5x7-small-tilted.png', image)


charuco_specular()
charuco_occluded()
charuco_small_tilted()
