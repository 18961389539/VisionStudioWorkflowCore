#!/usr/bin/env python3
"""Generate deterministic algorithm acceptance datasets under datasets/<category>/v1/.

Pure Python standard library (zero external packages). Generates real PNG images
(8-bit gray, 8-bit RGB, and 16-bit gray), per-sample labels/*.json, expected.json,
and metadata.json covering all 8 industrial conditions:
  good, defect, boundary, illumination, blur, noise, scale, camera_lens
plus Windows/Linux result baselines, expected error ranges, runtime budgets,
and memory limits, with a dedicated fixed benchmark set for Caliper 2.0.
"""
from __future__ import annotations

import json
import math
import pathlib
import shutil
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
from lib.acceptance_builders_extra import build_3d, build_inference, build_ocr
from lib.acceptance_png import (
    CONDITIONS,
    Lcg,
    clamp8,
    clamp16,
    reset_dir,
    seg_dist,
    sigmoid_step,
    write_json,
    write_png_gray8,
    write_png_gray16,
    write_png_rgb8,
)

ROOT = pathlib.Path(__file__).resolve().parent.parent
DATASETS = ROOT / "datasets"
SAMPLES_IMAGES = ROOT / "samples" / "test_images"
TEST_FIXTURES = ROOT / "backend" / "tests" / "VisionStudio.Engine.Tests" / "Fixtures"


# ── 1. Caliper 2.0 Fixed Benchmark (datasets/caliper/v1) ─────────────────────
def build_caliper() -> None:
    imgs, labels = reset_dir(DATASETS / "caliper" / "v1")
    samples = []

    def add_sample(sid: str, cond: str, node_type: str, params: dict, exp: dict, img_file: str, repeat: int = 1) -> None:
        label_file = f"labels/{sid}.json"
        write_json(DATASETS / "caliper" / "v1" / label_file, {
            "sampleId": sid, "condition": cond, "nodeType": node_type, "image": img_file, "groundTruth": exp
        })
        samples.append({
            "sampleId": sid,
            "condition": cond,
            "imagePath": img_file,
            "labelPath": label_file,
            "nodeType": node_type,
            "parameters": params,
            "repeatCount": repeat,
            "expected": exp,
        })

    # 1. good: clean ESF subpixel step
    rng = Lcg(101)
    write_png_gray8(imgs / "caliper-good-step.png", [
        [clamp8(40 + 180 * sigmoid_step(x, 312.4, 0.7) + (rng.next() - 0.5) * 3) for x in range(640)]
        for _ in range(480)
    ])
    add_sample("caliper-good-step", "good", "measure.caliper",
               {"startX": 180, "startY": 240, "endX": 460, "endY": 240, "sampleWidth": 9, "edgeThreshold": 20, "polarity": "rising", "refine": "esf"},
               {"found": True, "x": 312.4, "y": 240.0, "maxPositionErrorPx": 0.30},
               "images/caliper-good-step.png", repeat=3)

    # 2. good: caliperWidth bright strip
    rng = Lcg(102)
    write_png_gray8(imgs / "caliper-good-width.png", [
        [clamp8(35 + 185 * sigmoid_step(x, 240.25, 0.6) * (1.0 - sigmoid_step(x, 320.75, 0.6)) + (rng.next() - 0.5) * 3) for x in range(640)]
        for _ in range(480)
    ])
    add_sample("caliper-good-width", "good", "measure.caliperWidth",
               {"startX": 140, "startY": 240, "endX": 440, "endY": 240, "sampleWidth": 7, "edgeThreshold": 20, "polarity": "bright", "direction": "strongest"},
               {"found": True, "width": 80.50, "maxWidthErrorPx": 0.45},
               "images/caliper-good-width.png", repeat=3)

    # 3. defect: missing edge (flat uniform surface -> expect found=False)
    rng = Lcg(103)
    write_png_gray8(imgs / "caliper-defect-missing-edge.png", [
        [clamp8(120 + (rng.next() - 0.5) * 4) for _ in range(640)]
        for _ in range(480)
    ])
    add_sample("caliper-defect-missing-edge", "defect", "measure.caliper",
               {"startX": 120, "startY": 240, "endX": 520, "endY": 240, "sampleWidth": 7, "edgeThreshold": 20, "polarity": "any", "refine": "esf"},
               {"found": False},
               "images/caliper-defect-missing-edge.png", repeat=2)

    # 4. boundary: edge near right image margin with clamped search line
    rng = Lcg(104)
    write_png_gray8(imgs / "caliper-boundary-margin.png", [
        [clamp8(40 + 180 * sigmoid_step(x, 618.3, 0.65) + (rng.next() - 0.5) * 3) for x in range(640)]
        for _ in range(480)
    ])
    add_sample("caliper-boundary-margin", "boundary", "measure.caliper",
               {"startX": 520, "startY": 240, "endX": 660, "endY": 240, "sampleWidth": 5, "edgeThreshold": 20, "polarity": "rising", "refine": "parabolic"},
               {"found": True, "x": 618.3, "y": 240.0, "maxPositionErrorPx": 0.35},
               "images/caliper-boundary-margin.png")

    # 5. illumination: low contrast + uneven gradient
    rng = Lcg(105)
    write_png_gray8(imgs / "caliper-illumination-gradient.png", [
        [clamp8(30 + 0.08 * x + 48 * sigmoid_step(x, 295.6, 0.7) + (rng.next() - 0.5) * 3) for x in range(640)]
        for _ in range(480)
    ])
    add_sample("caliper-illumination-gradient", "illumination", "measure.caliper",
               {"startX": 180, "startY": 240, "endX": 420, "endY": 240, "sampleWidth": 9, "edgeThreshold": 10, "polarity": "rising", "refine": "esf"},
               {"found": True, "x": 295.6, "y": 240.0, "maxPositionErrorPx": 0.45},
               "images/caliper-illumination-gradient.png")

    # 6. blur: wide defocused transition
    rng = Lcg(106)
    write_png_gray8(imgs / "caliper-blur-defocus.png", [
        [clamp8(40 + 180 * sigmoid_step(x, 340.5, 2.2) + (rng.next() - 0.5) * 3) for x in range(640)]
        for _ in range(480)
    ])
    add_sample("caliper-blur-defocus", "blur", "measure.caliper",
               {"startX": 200, "startY": 240, "endX": 480, "endY": 240, "sampleWidth": 9, "edgeThreshold": 12, "polarity": "rising", "refine": "esf"},
               {"found": True, "x": 340.5, "y": 240.0, "maxPositionErrorPx": 0.50},
               "images/caliper-blur-defocus.png")

    # 7. noise: RANSAC + Huber line fit under noise + 2 localized outliers
    rng = Lcg(107)
    rows = []
    for y in range(480):
        row = []
        for x in range(640):
            base = 40 + 180 * sigmoid_step(y, 240.35, 0.7)
            if (240 <= x <= 255 and 190 <= y <= 215) or (380 <= x <= 395 and 180 <= y <= 205):
                base = 230
            row.append(clamp8(base + (rng.next() - 0.5) * 16))
        rows.append(row)
    write_png_gray8(imgs / "caliper-noise-ransac-line.png", rows)
    add_sample("caliper-noise-ransac-line", "noise", "measure.caliperLine",
               {"startX": 320, "startY": 140, "endX": 320, "endY": 340, "edgeLength": 240, "caliperCount": 13, "sampleWidth": 5, "minContrast": 15, "polarity": "rising", "refine": "parabolic", "maxFitOutliers": 4, "fitOutlierThreshold": 1.0},
               {"found": True, "centerX": 320.0, "centerY": 240.35, "angleDeg": 0.0, "maxPositionErrorPx": 0.55, "maxAngleErrorDeg": 0.50},
               "images/caliper-noise-ransac-line.png")

    # 8. scale: 1280x960 CaliperArray multi-station width
    rng = Lcg(108)
    write_png_gray8(imgs / "caliper-scale-array-1280.png", [
        [clamp8(35 + 185 * sigmoid_step(x, 560.2, 0.7) * (1.0 - sigmoid_step(x, 720.8, 0.7)) + (rng.next() - 0.5) * 4) for x in range(1280)]
        for _ in range(960)
    ])
    add_sample("caliper-scale-array-1280", "scale", "measure.caliperArray",
               {"startX": 420, "startY": 480, "endX": 860, "endY": 480, "edgeLength": 200, "caliperCount": 9, "minValidCalipers": 7, "sampleWidth": 5, "edgeThreshold": 20, "polarity": "bright"},
               {"found": True, "width": 160.6, "maxWidthErrorPx": 0.55},
               "images/caliper-scale-array-1280.png")

    # 9. camera_lens: 16-bit camera sensor image (CV_16UC1)
    rng = Lcg(109)
    write_png_gray16(imgs / "caliper-camera-16bit.png", [
        [clamp16(6000 + 44000 * sigmoid_step(x, 305.5, 0.7) + (rng.next() - 0.5) * 400) for x in range(640)]
        for _ in range(480)
    ])
    add_sample("caliper-camera-16bit", "camera_lens", "measure.caliper",
               {"startX": 180, "startY": 240, "endX": 460, "endY": 240, "sampleWidth": 7, "edgeThreshold": 20, "polarity": "rising", "refine": "esf", "inputBitDepth": 16},
               {"found": True, "x": 305.5, "y": 240.0, "maxPositionErrorPx": 0.35},
               "images/caliper-camera-16bit.png")

    # 10. defect (contamination outlier): ring with local arc contamination -> CaliperCircle outlier rejection
    rng = Lcg(110)
    ring_rows = []
    for y in range(480):
        row = []
        for x in range(640):
            dist = math.hypot(x - 319.6, y - 240.3)
            ang = math.degrees(math.atan2(y - 240.3, x - 319.6)) % 360.0
            r_eff = 120.5 + (6.0 if 35.0 <= ang <= 55.0 else 0.0)
            val = 40 + 185 * math.exp(-(((dist - r_eff) / 1.15) ** 2)) + (rng.next() - 0.5) * 4
            row.append(clamp8(val))
        ring_rows.append(row)
    write_png_gray8(imgs / "caliper-circle-outlier-ring.png", ring_rows)
    add_sample("caliper-circle-outlier-ring", "defect", "measure.caliperCircle",
               {"centerX": 320, "centerY": 240, "radius": 120, "angleStartDeg": 0, "angleEndDeg": 360, "caliperCount": 24, "radialBand": 12, "minContrast": 18, "sampleWidth": 5, "refine": "parabolic", "maxFitOutliers": 4, "fitOutlierThreshold": 1.0},
               {"found": True, "centerX": 319.6, "centerY": 240.3, "radius": 120.5, "maxPositionErrorPx": 0.55, "maxRadiusErrorPx": 0.50},
               "images/caliper-circle-outlier-ring.png")

    meta = {
        "datasetId": "caliper-v1",
        "category": "caliper",
        "version": "v1",
        "title": "Caliper 2.0 Edge, Width, Line & Circle Benchmark",
        "description": "Fixed regression & acceptance benchmark for Caliper 2.0 (ESF/parabolic subpixel edge, pair width, RANSAC+Huber line fit, outlier-resistant circle fit).",
        "nodeTypes": ["measure.caliper", "measure.caliperWidth", "measure.caliperArray", "measure.caliperLine", "measure.caliperCircle"],
        "requiredConditions": CONDITIONS,
        "metrics": ["positionErrorPx", "repeatabilityPx", "missRate", "falseDetectionRate"],
        "caliper2Benchmark": True,
    }
    expected = {
        "schemaVersion": 1,
        "datasetId": "caliper-v1",
        "category": "caliper",
        "expectedErrorRange": {"maxMeanPositionErrorPx": 0.35, "maxSamplePositionErrorPx": 0.60, "maxRepeatabilityPx": 0.05},
        "runtimeRangeMs": {"minMs": 0.01, "maxP50Ms": 120.0, "maxP95Ms": 600.0, "maxSingleMs": 1200.0},
        "memoryLimitMb": {"maxDeltaMb": 64.0, "maxWorkingSetMb": 1024.0},
        "thresholds": {"maxMissRate": 0.0, "maxFalseDetectionRate": 0.0, "maxMeanPositionErrorPx": 0.35, "maxRepeatabilityPx": 0.05},
        "windowsResult": {"platform": "Windows", "expectedMeanPositionErrorPx": 0.12, "expectedMissRate": 0.0, "expectedFalseDetectionRate": 0.0, "toleranceDeltaPx": 0.02},
        "linuxResult": {"platform": "Linux", "expectedMeanPositionErrorPx": 0.12, "expectedMissRate": 0.0, "expectedFalseDetectionRate": 0.0, "toleranceDeltaPx": 0.02},
        "samples": samples,
    }
    write_json(DATASETS / "caliper" / "v1" / "metadata.json", meta)
    write_json(DATASETS / "caliper" / "v1" / "expected.json", expected)


# ── 2. Fitting (datasets/fitting/v1) ─────────────────────────────────────────
def build_fitting() -> None:
    imgs, labels = reset_dir(DATASETS / "fitting" / "v1")
    samples = []

    def make_ellipse_img(path: pathlib.Path, w: int, h: int, cx: float, cy: float, a: float, b: float, ang_deg: float,
                         bg: float = 35, fg: float = 210, grad: float = 0.0, blur: bool = False, noise: float = 3.0, color: bool = False, seed: int = 200) -> None:
        rng = Lcg(seed)
        rad = math.radians(ang_deg)
        ca, sa = math.cos(rad), math.sin(rad)
        raw = [[0.0] * w for _ in range(h)]
        for y in range(h):
            for x in range(w):
                dx, dy = x - cx, y - cy
                rx = dx * ca + dy * sa
                ry = -dx * sa + dy * ca
                norm = math.hypot(rx / a, ry / b)
                raw[y][x] = bg + (fg - bg) * sigmoid_step(1.0, norm, 0.02)
        if blur:
            raw = [[(raw[max(0, y - 1)][x] + raw[min(h - 1, y + 1)][x] + raw[y][max(0, x - 1)] + raw[y][min(w - 1, x + 1)] + 2 * raw[y][x]) / 6.0 for x in range(w)] for y in range(h)]
        if color:
            rows_rgb = [[(clamp8(raw[y][x] + grad * x + (rng.next() - 0.5) * noise),
                          clamp8(raw[y][x] * 0.95 + grad * x + (rng.next() - 0.5) * noise),
                          clamp8(raw[y][x] * 0.90 + grad * x + (rng.next() - 0.5) * noise)) for x in range(w)] for y in range(h)]
            write_png_rgb8(path, rows_rgb)
        else:
            rows_g = [[clamp8(raw[y][x] + grad * x + (rng.next() - 0.5) * noise) for x in range(w)] for y in range(h)]
            write_png_gray8(path, rows_g)

    def add_sample(sid: str, cond: str, node_type: str, params: dict, exp: dict, img_file: str) -> None:
        label_file = f"labels/{sid}.json"
        write_json(DATASETS / "fitting" / "v1" / label_file, {
            "sampleId": sid, "condition": cond, "nodeType": node_type, "image": img_file, "groundTruth": exp
        })
        samples.append({
            "sampleId": sid, "condition": cond, "imagePath": img_file, "labelPath": label_file,
            "nodeType": node_type, "parameters": params, "repeatCount": 1, "expected": exp
        })

    # good: tilted line
    rng = Lcg(201)
    write_png_gray8(imgs / "fit-good-line.png", [
        [clamp8(40 + 180 * sigmoid_step(y, 240.0 + 0.15 * (x - 320.0), 0.7) + (rng.next() - 0.5) * 3) for x in range(640)]
        for y in range(480)
    ])
    add_sample("fit-good-line", "good", "measure.caliperLine",
               {"startX": 320, "startY": 140, "endX": 320, "endY": 340, "edgeLength": 200, "caliperCount": 11, "sampleWidth": 5, "minContrast": 18, "polarity": "rising"},
               {"found": True, "centerX": 320.0, "centerY": 240.0, "angleDeg": math.degrees(math.atan(0.15)), "maxGeometryErrorPx": 1.25},
               "images/fit-good-line.png")

    # good: ellipse
    make_ellipse_img(imgs / "fit-good-ellipse.png", 640, 480, 320.0, 240.0, 110.0, 60.0, 25.0, seed=202)
    add_sample("fit-good-ellipse", "good", "feature.ellipse",
               {"cannyLow": 40, "cannyHigh": 120, "minArea": 500, "maxArea": 500000, "minAspectRatio": 0.3, "maxAspectRatio": 1.0},
               {"found": True, "centerX": 320.0, "centerY": 240.0, "majorAxis": 220.0, "minorAxis": 120.0, "maxGeometryErrorPx": 2.5},
               "images/fit-good-ellipse.png")

    # defect: degenerate blank frame (expect found=False)
    rng = Lcg(203)
    write_png_gray8(imgs / "fit-defect-empty.png", [[clamp8(100 + (rng.next() - 0.5) * 4) for _ in range(640)] for _ in range(480)])
    add_sample("fit-defect-empty", "defect", "feature.ellipse",
               {"cannyLow": 50, "cannyHigh": 150, "minArea": 500, "maxArea": 500000, "minAspectRatio": 0.3, "maxAspectRatio": 1.0},
               {"found": False},
               "images/fit-defect-empty.png")

    # boundary: partial 180-deg arc circle
    rng = Lcg(204)
    write_png_gray8(imgs / "fit-boundary-arc.png", [
        [clamp8(40 + 185 * math.exp(-(((math.hypot(x - 320.0, y - 240.0) - 100.0) / 1.1) ** 2)) + (rng.next() - 0.5) * 3) for x in range(640)]
        for y in range(480)
    ])
    add_sample("fit-boundary-arc", "boundary", "measure.caliperCircle",
               {"centerX": 320, "centerY": 240, "radius": 100, "angleStartDeg": 0, "angleEndDeg": 180, "caliperCount": 14, "radialBand": 8, "minContrast": 18, "sampleWidth": 5},
               {"found": True, "centerX": 320.0, "centerY": 240.0, "radius": 100.0, "maxGeometryErrorPx": 1.80},
               "images/fit-boundary-arc.png")

    # illumination: uneven ellipse
    make_ellipse_img(imgs / "fit-illumination-ellipse.png", 640, 480, 318.5, 241.5, 100.0, 55.0, -15.0, bg=30, fg=165, grad=0.09, seed=205)
    add_sample("fit-illumination-ellipse", "illumination", "feature.ellipse",
               {"cannyLow": 30, "cannyHigh": 90, "minArea": 500, "maxArea": 500000, "minAspectRatio": 0.3, "maxAspectRatio": 1.0},
               {"found": True, "centerX": 318.5, "centerY": 241.5, "majorAxis": 200.0, "minorAxis": 110.0, "maxGeometryErrorPx": 3.0},
               "images/fit-illumination-ellipse.png")

    # blur: blurred ellipse
    make_ellipse_img(imgs / "fit-blur-ellipse.png", 640, 480, 320.0, 240.0, 105.0, 62.0, 12.0, blur=True, seed=206)
    add_sample("fit-blur-ellipse", "blur", "feature.ellipse",
               {"cannyLow": 30, "cannyHigh": 100, "minArea": 500, "maxArea": 500000, "minAspectRatio": 0.3, "maxAspectRatio": 1.0},
               {"found": True, "centerX": 320.0, "centerY": 240.0, "majorAxis": 210.0, "minorAxis": 124.0, "maxGeometryErrorPx": 3.0},
               "images/fit-blur-ellipse.png")

    # noise: line with outliers
    rng = Lcg(207)
    lrows = []
    for y in range(480):
        row = []
        for x in range(640):
            v = 40 + 180 * sigmoid_step(y, 240.0, 0.7)
            if 260 <= x <= 275 and 195 <= y <= 215:
                v = 230
            row.append(clamp8(v + (rng.next() - 0.5) * 18))
        lrows.append(row)
    write_png_gray8(imgs / "fit-noise-line.png", lrows)
    add_sample("fit-noise-line", "noise", "measure.caliperLine",
               {"startX": 320, "startY": 140, "endX": 320, "endY": 340, "edgeLength": 220, "caliperCount": 13, "sampleWidth": 5, "minContrast": 15, "polarity": "rising", "maxFitOutliers": 3, "fitOutlierThreshold": 1.0},
               {"found": True, "centerX": 320.0, "centerY": 240.0, "angleDeg": 0.0, "maxGeometryErrorPx": 0.85},
               "images/fit-noise-line.png")

    # scale: 960x720 ellipse
    make_ellipse_img(imgs / "fit-scale-ellipse.png", 960, 720, 480.0, 360.0, 150.0, 80.0, 30.0, seed=208)
    add_sample("fit-scale-ellipse", "scale", "feature.ellipse",
               {"cannyLow": 40, "cannyHigh": 120, "minArea": 1000, "maxArea": 800000, "minAspectRatio": 0.3, "maxAspectRatio": 1.0},
               {"found": True, "centerX": 480.0, "centerY": 360.0, "majorAxis": 300.0, "minorAxis": 160.0, "maxGeometryErrorPx": 3.5},
               "images/fit-scale-ellipse.png")

    # camera_lens: color BGR camera ellipse
    make_ellipse_img(imgs / "fit-camera-color-ellipse.png", 640, 480, 315.0, 245.0, 95.0, 52.5, 10.0, color=True, seed=209)
    add_sample("fit-camera-color-ellipse", "camera_lens", "feature.ellipse",
               {"cannyLow": 40, "cannyHigh": 120, "minArea": 500, "maxArea": 500000, "minAspectRatio": 0.3, "maxAspectRatio": 1.0},
               {"found": True, "centerX": 315.0, "centerY": 245.0, "majorAxis": 190.0, "minorAxis": 105.0, "maxGeometryErrorPx": 3.0},
               "images/fit-camera-color-ellipse.png")

    meta = {
        "datasetId": "fitting-v1", "category": "fitting", "version": "v1",
        "title": "Line, Circle & Ellipse Geometric Fitting Benchmark",
        "description": "Validates geometric error, outlier ratio, and fit failure rate across line, circle, and ellipse fitting nodes.",
        "nodeTypes": ["measure.caliperLine", "measure.caliperCircle", "feature.ellipse"],
        "requiredConditions": CONDITIONS,
        "metrics": ["geometryErrorPx", "outlierRatio", "fitFailureRate"],
    }
    expected = {
        "schemaVersion": 1, "datasetId": "fitting-v1", "category": "fitting",
        "expectedErrorRange": {"maxMeanGeometryErrorPx": 2.0, "maxSampleGeometryErrorPx": 3.5},
        "runtimeRangeMs": {"minMs": 0.01, "maxP50Ms": 120.0, "maxP95Ms": 550.0, "maxSingleMs": 800.0},
        "memoryLimitMb": {"maxDeltaMb": 64.0, "maxWorkingSetMb": 1024.0},
        "thresholds": {"maxMeanGeometryErrorPx": 2.0, "maxOutlierRatio": 0.25, "maxFitFailureRate": 0.0},
        "windowsResult": {"platform": "Windows", "expectedMeanGeometryErrorPx": 0.85, "expectedFitFailureRate": 0.0},
        "linuxResult": {"platform": "Linux", "expectedMeanGeometryErrorPx": 0.85, "expectedFitFailureRate": 0.0},
        "samples": samples,
    }
    write_json(DATASETS / "fitting" / "v1" / "metadata.json", meta)
    write_json(DATASETS / "fitting" / "v1" / "expected.json", expected)


# ── 3. Scratch Detection (datasets/scratch/v1) ───────────────────────────────
def build_scratch() -> None:
    imgs, labels = reset_dir(DATASETS / "scratch" / "v1")
    samples = []

    def gen_surface(w: int, h: int, scratches: list[tuple[float, float, float, float, float, float]],
                    noise: float = 5.0, grad: float = 0.0, blur: bool = False, color: bool = False, seed: int = 300) -> list:
        rng = Lcg(seed)
        grid = [[0.0] * w for _ in range(h)]
        for y in range(h):
            for x in range(w):
                base = 112.0 + 6.0 * math.sin(x / 11.0) + 4.0 * math.sin(y / 9.0) + grad * x
                for x1, y1, x2, y2, sw, amp in scratches:
                    d = seg_dist(x, y, x1, y1, x2, y2)
                    base -= amp * math.exp(-((d / sw) ** 2))
                grid[y][x] = base
        if blur:
            grid = [[(grid[max(0, y - 1)][x] + grid[min(h - 1, y + 1)][x] + grid[y][max(0, x - 1)] + grid[y][min(w - 1, x + 1)] + 2 * grid[y][x]) / 6.0 for x in range(w)] for y in range(h)]
        if color:
            return [[(clamp8(grid[y][x] + (rng.next() - 0.5) * noise),
                      clamp8(grid[y][x] * 0.96 + (rng.next() - 0.5) * noise),
                      clamp8(grid[y][x] * 0.92 + (rng.next() - 0.5) * noise)) for x in range(w)] for y in range(h)]
        return [[clamp8(grid[y][x] + (rng.next() - 0.5) * noise) for x in range(w)] for y in range(h)]

    def add_sample(sid: str, cond: str, params: dict, exp: dict, img_file: str) -> None:
        label_file = f"labels/{sid}.json"
        write_json(DATASETS / "scratch" / "v1" / label_file, {
            "sampleId": sid, "condition": cond, "nodeType": "defect.scratch", "image": img_file, "groundTruth": exp
        })
        samples.append({
            "sampleId": sid, "condition": cond, "imagePath": img_file, "labelPath": label_file,
            "nodeType": "defect.scratch", "parameters": params, "repeatCount": 1, "expected": exp
        })

    base_params = {"low": 4.0, "high": 10.0, "minLength": 20, "minCount": 1, "light": False}

    # good clean 1 & 2
    write_png_gray8(imgs / "scratch-good-clean.png", gen_surface(640, 480, [], seed=301))
    add_sample("scratch-good-clean", "good", base_params, {"isPositive": False, "found": False, "expectedCount": 0}, "images/scratch-good-clean.png")

    write_png_gray8(imgs / "scratch-good-texture.png", gen_surface(640, 480, [], noise=7.0, seed=302))
    add_sample("scratch-good-texture", "good", base_params, {"isPositive": False, "found": False, "expectedCount": 0}, "images/scratch-good-texture.png")

    # defect: 3 scratches
    write_png_gray8(imgs / "scratch-defect-multi.png", gen_surface(640, 480, [(120, 140, 340, 240, 1.3, 85), (180, 330, 300, 300, 1.2, 85), (430, 110, 470, 350, 1.4, 88)], seed=303))
    add_sample("scratch-defect-multi", "defect", base_params, {"isPositive": True, "found": True, "expectedCount": 3, "minCount": 2}, "images/scratch-defect-multi.png")

    # boundary: short scratch near minLength=20
    write_png_gray8(imgs / "scratch-boundary-short.png", gen_surface(640, 480, [(280, 230, 325, 245, 1.3, 80)], seed=304))
    add_sample("scratch-boundary-short", "boundary", base_params, {"isPositive": True, "found": True, "expectedCount": 1, "minCount": 1}, "images/scratch-boundary-short.png")

    # illumination
    write_png_gray8(imgs / "scratch-illumination.png", gen_surface(640, 480, [(150, 160, 330, 220, 1.3, 85), (380, 260, 510, 350, 1.3, 85)], grad=0.10, seed=305))
    add_sample("scratch-illumination", "illumination", base_params, {"isPositive": True, "found": True, "expectedCount": 2, "minCount": 1}, "images/scratch-illumination.png")

    # blur
    write_png_gray8(imgs / "scratch-blur.png", gen_surface(640, 480, [(180, 200, 440, 280, 1.6, 90)], blur=True, seed=306))
    add_sample("scratch-blur", "blur", {"low": 3.0, "high": 8.0, "minLength": 20, "minCount": 1, "light": False}, {"isPositive": True, "found": True, "expectedCount": 1, "minCount": 1}, "images/scratch-blur.png")

    # noise
    write_png_gray8(imgs / "scratch-noise.png", gen_surface(640, 480, [(160, 150, 360, 260, 1.4, 90), (220, 340, 460, 330, 1.4, 90)], noise=14.0, seed=307))
    add_sample("scratch-noise", "noise", base_params, {"isPositive": True, "found": True, "expectedCount": 2, "minCount": 1}, "images/scratch-noise.png")

    # scale: 960x720
    write_png_gray8(imgs / "scratch-scale-960.png", gen_surface(960, 720, [(200, 220, 520, 380, 1.5, 88), (580, 180, 720, 520, 1.5, 88)], seed=308))
    add_sample("scratch-scale-960", "scale", base_params, {"isPositive": True, "found": True, "expectedCount": 2, "minCount": 1}, "images/scratch-scale-960.png")

    # camera_lens: BGR 3-channel color camera
    write_png_rgb8(imgs / "scratch-camera-bgr.png", gen_surface(640, 480, [(190, 180, 450, 310, 1.4, 88)], color=True, seed=309))
    add_sample("scratch-camera-bgr", "camera_lens", base_params, {"isPositive": True, "found": True, "expectedCount": 1, "minCount": 1}, "images/scratch-camera-bgr.png")

    meta = {
        "datasetId": "scratch-v1", "category": "scratch", "version": "v1",
        "title": "Linear Scratch Detection Benchmark",
        "description": "Evaluates defect.scratch Precision, Recall, F1, and False Alarm Rate across clean and scratched surfaces.",
        "nodeTypes": ["defect.scratch"],
        "requiredConditions": CONDITIONS,
        "metrics": ["precision", "recall", "f1", "falseAlarmRate"],
    }
    expected = {
        "schemaVersion": 1, "datasetId": "scratch-v1", "category": "scratch",
        "expectedErrorRange": {"minPrecision": 0.90, "minRecall": 0.90, "minF1": 0.90, "maxFalseAlarmRate": 0.10},
        "runtimeRangeMs": {"minMs": 0.05, "maxP50Ms": 350.0, "maxP95Ms": 650.0, "maxSingleMs": 900.0},
        "memoryLimitMb": {"maxDeltaMb": 256.0, "maxWorkingSetMb": 1536.0},
        "thresholds": {"minPrecision": 0.90, "minRecall": 0.90, "minF1": 0.90, "maxFalseAlarmRate": 0.10},
        "windowsResult": {"platform": "Windows", "expectedPrecision": 1.0, "expectedRecall": 1.0, "expectedF1": 1.0, "expectedFalseAlarmRate": 0.0},
        "linuxResult": {"platform": "Linux", "expectedPrecision": 1.0, "expectedRecall": 1.0, "expectedF1": 1.0, "expectedFalseAlarmRate": 0.0},
        "samples": samples,
    }
    write_json(DATASETS / "scratch" / "v1" / "metadata.json", meta)
    write_json(DATASETS / "scratch" / "v1" / "expected.json", expected)


# ── 4. Defect Reference Compare (datasets/defect/v1) ─────────────────────────
def build_defect() -> None:
    imgs, labels = reset_dir(DATASETS / "defect" / "v1")
    samples = []

    def make_part(w: int, h: int, shift_x: int = 0, defect_rect: tuple[int, int, int, int, int] | None = None,
                  gain: float = 1.0, offset: float = 0.0, blur: bool = False, hot_pixels: bool = False, seed: int = 400) -> list[list[int]]:
        rng = Lcg(seed)
        grid = [[100.0] * w for _ in range(h)]
        cx, cy = w // 2 + shift_x, h // 2
        for y in range(h):
            for x in range(w):
                if abs(x - cx) <= w // 4 and abs(y - cy) <= h // 4:
                    grid[y][x] = 170.0
                if abs(x - cx) <= w // 8 and abs(y - cy) <= h // 8:
                    grid[y][x] = 85.0
        if defect_rect is not None:
            dx0, dy0, dw, dh, val = defect_rect
            for y in range(dy0, min(h, dy0 + dh)):
                for x in range(dx0, min(w, dx0 + dw)):
                    grid[y][x] = float(val)
        if blur:
            grid = [[(grid[max(0, y - 1)][x] + grid[min(h - 1, y + 1)][x] + grid[y][max(0, x - 1)] + grid[y][min(w - 1, x + 1)] + 2 * grid[y][x]) / 6.0 for x in range(w)] for y in range(h)]
        out = []
        for y in range(h):
            row = []
            for x in range(w):
                v = grid[y][x] * gain + offset + (rng.next() - 0.5) * 3.0
                if hot_pixels and (x * 37 + y * 53) % 997 == 0:
                    v = 240.0
                row.append(clamp8(v))
            out.append(row)
        return out

    write_png_gray8(imgs / "defect-ref-640.png", make_part(640, 480, seed=400))
    write_png_gray8(imgs / "defect-ref-960.png", make_part(960, 720, seed=401))
    write_png_gray16(imgs / "defect-ref-16bit.png", [[v * 200 for v in row] for row in make_part(640, 480, seed=402)])

    def add_sample(sid: str, cond: str, ref_file: str, img_file: str, params: dict, exp: dict) -> None:
        label_file = f"labels/{sid}.json"
        write_json(DATASETS / "defect" / "v1" / label_file, {
            "sampleId": sid, "condition": cond, "nodeType": "defect.referenceCompare",
            "image": img_file, "reference": ref_file, "groundTruth": exp
        })
        samples.append({
            "sampleId": sid, "condition": cond, "imagePath": img_file, "referencePath": ref_file,
            "labelPath": label_file, "nodeType": "defect.referenceCompare", "parameters": params, "repeatCount": 1, "expected": exp
        })

    p_std = {"polarity": "both", "threshold": 25, "minArea": 16, "registrationTolerance": 3, "edgeMarginPx": 6}

    write_png_gray8(imgs / "defect-good-aligned.png", make_part(640, 480, seed=410))
    add_sample("defect-good-aligned", "good", "images/defect-ref-640.png", "images/defect-good-aligned.png", p_std, {"isPositive": False, "found": False})

    write_png_gray8(imgs / "defect-good-shifted.png", make_part(640, 480, shift_x=2, seed=411))
    add_sample("defect-good-shifted", "good", "images/defect-ref-640.png", "images/defect-good-shifted.png",
               {**p_std, "registrationMode": "euclidean"}, {"isPositive": False, "found": False})

    write_png_gray8(imgs / "defect-bad-chip.png", make_part(640, 480, defect_rect=(260, 200, 14, 14, 240), seed=412))
    add_sample("defect-bad-chip", "defect", "images/defect-ref-640.png", "images/defect-bad-chip.png", p_std, {"isPositive": True, "found": True, "minCount": 1})

    write_png_gray8(imgs / "defect-boundary-small.png", make_part(640, 480, defect_rect=(250, 190, 5, 5, 240), seed=413))
    add_sample("defect-boundary-small", "boundary", "images/defect-ref-640.png", "images/defect-boundary-small.png", p_std, {"isPositive": True, "found": True, "minCount": 1})

    write_png_gray8(imgs / "defect-illumination-gain.png", make_part(640, 480, defect_rect=(90, 90, 16, 16, 20), gain=1.12, offset=15, seed=414))
    add_sample("defect-illumination-gain", "illumination", "images/defect-ref-640.png", "images/defect-illumination-gain.png",
               {**p_std, "normalization": "meanStd"}, {"isPositive": True, "found": True, "minCount": 1})

    write_png_gray8(imgs / "defect-blur-stain.png", make_part(640, 480, defect_rect=(260, 200, 14, 14, 240), blur=True, seed=415))
    add_sample("defect-blur-stain", "blur", "images/defect-ref-640.png", "images/defect-blur-stain.png", p_std, {"isPositive": True, "found": True, "minCount": 1})

    write_png_gray8(imgs / "defect-noise-hotpixels.png", make_part(640, 480, hot_pixels=True, seed=416))
    add_sample("defect-noise-hotpixels", "noise", "images/defect-ref-640.png", "images/defect-noise-hotpixels.png",
               {**p_std, "morphologyOpen": 3}, {"isPositive": False, "found": False})

    write_png_gray8(imgs / "defect-scale-960.png", make_part(960, 720, defect_rect=(380, 300, 18, 18, 245), seed=417))
    add_sample("defect-scale-960", "scale", "images/defect-ref-960.png", "images/defect-scale-960.png", p_std, {"isPositive": True, "found": True, "minCount": 1})

    write_png_gray16(imgs / "defect-camera-16bit.png", [[v * 200 for v in row] for row in make_part(640, 480, defect_rect=(260, 200, 12, 12, 245), seed=418)])
    add_sample("defect-camera-16bit", "camera_lens", "images/defect-ref-16bit.png", "images/defect-camera-16bit.png",
               {"polarity": "both", "threshold": 4000, "minArea": 16, "registrationTolerance": 2, "edgeMarginPx": 6}, {"isPositive": True, "found": True, "minCount": 1})

    meta = {
        "datasetId": "defect-v1", "category": "defect", "version": "v1",
        "title": "Reference Comparison Defect Detection Benchmark",
        "description": "Evaluates defect.referenceCompare Precision, Recall, F1, and False Alarm Rate with registration, illumination compensation, noise suppression, and 16-bit cameras.",
        "nodeTypes": ["defect.referenceCompare"],
        "requiredConditions": CONDITIONS,
        "metrics": ["precision", "recall", "f1", "falseAlarmRate"],
    }
    expected = {
        "schemaVersion": 1, "datasetId": "defect-v1", "category": "defect",
        "expectedErrorRange": {"minPrecision": 0.90, "minRecall": 0.90, "minF1": 0.90, "maxFalseAlarmRate": 0.10},
        "runtimeRangeMs": {"minMs": 0.05, "maxP50Ms": 250.0, "maxP95Ms": 650.0, "maxSingleMs": 900.0},
        "memoryLimitMb": {"maxDeltaMb": 256.0, "maxWorkingSetMb": 1536.0},
        "thresholds": {"minPrecision": 0.90, "minRecall": 0.90, "minF1": 0.90, "maxFalseAlarmRate": 0.10},
        "windowsResult": {"platform": "Windows", "expectedPrecision": 1.0, "expectedRecall": 1.0, "expectedF1": 1.0, "expectedFalseAlarmRate": 0.0},
        "linuxResult": {"platform": "Linux", "expectedPrecision": 1.0, "expectedRecall": 1.0, "expectedF1": 1.0, "expectedFalseAlarmRate": 0.0},
        "samples": samples,
    }
    write_json(DATASETS / "defect" / "v1" / "metadata.json", meta)
    write_json(DATASETS / "defect" / "v1" / "expected.json", expected)


# ── 5. Calibration (datasets/calibration/v1) ──────────────────────────────────
def build_calibration() -> None:
    imgs, labels = reset_dir(DATASETS / "calibration" / "v1")
    samples = []

    # Copy representative real calibration images from samples/test_images/calibration when available
    real_boards = [
        ("cal-board-good", "good", "calibration/Unlabeled/charuco-5x7.png", "calibration.charuco", {"columns": 5, "rows": 7, "squareLengthMm": 20, "markerLengthMm": 15, "dictionary": "Dict6X6_250"}, {"expectFound": True, "minCorners": 24}),
        ("cal-board-boundary", "boundary", "calibration/Unlabeled/charuco-5x7-occluded.png", "calibration.charuco", {"columns": 5, "rows": 7, "squareLengthMm": 20, "markerLengthMm": 15, "dictionary": "Dict6X6_250"}, {"expectFound": True, "minCorners": 12}),
        ("cal-board-illumination", "illumination", "calibration/Unlabeled/charuco-5x7-specular.png", "calibration.charuco", {"columns": 5, "rows": 7, "squareLengthMm": 20, "markerLengthMm": 15, "dictionary": "Dict6X6_250"}, {"expectFound": True, "minCorners": 12}),
        ("cal-board-scale", "scale", "calibration/Unlabeled/charuco-5x7-small-tilted.png", "calibration.charuco", {"columns": 5, "rows": 7, "squareLengthMm": 20, "markerLengthMm": 15, "dictionary": "Dict6X6_250"}, {"expectFound": True, "minCorners": 18}),
    ]
    for sid, cond, src_rel, ntype, params, exp in real_boards:
        src = SAMPLES_IMAGES / src_rel
        dst_name = f"{sid}.png"
        shutil.copy2(src, imgs / dst_name)
        lfile = f"labels/{sid}.json"
        write_json(DATASETS / "calibration" / "v1" / lfile, {"sampleId": sid, "condition": cond, "nodeType": ntype, "image": f"images/{dst_name}", "groundTruth": exp})
        samples.append({"sampleId": sid, "condition": cond, "imagePath": f"images/{dst_name}", "labelPath": lfile, "nodeType": ntype, "parameters": params, "repeatCount": 1, "expected": exp})

    # Planar homography + scaleCheck + held-out verification samples covering defect/blur/noise/camera_lens
    def make_planar_payload(px_per_mm: float, jitter_px: float = 0.0, outlier: bool = False, seed: int = 500) -> dict:
        rng = Lcg(seed)
        pairs = []
        holdout = []
        ang = math.radians(12.0)
        ca, sa = math.cos(ang), math.sin(ang)
        for gy in range(4):
            for gx in range(4):
                wx, wy = gx * 25.0, gy * 25.0
                ix = 120.0 + px_per_mm * (wx * ca - wy * sa) + (rng.next() - 0.5) * 2 * jitter_px
                iy = 90.0 + px_per_mm * (wx * sa + wy * ca) + (rng.next() - 0.5) * 2 * jitter_px
                if (gx, gy) in [(1, 1), (2, 2)]:
                    holdout.append({"imageX": ix, "imageY": iy, "worldX": wx, "worldY": wy})
                else:
                    if outlier and (gx, gy) == (0, 3):
                        ix += 18.0
                    pairs.append({"imageX": ix, "imageY": iy, "worldX": wx, "worldY": wy})
        scale_checks = [{"imageAx": holdout[0]["imageX"], "imageAy": holdout[0]["imageY"], "imageBx": holdout[1]["imageX"], "imageBy": holdout[1]["imageY"], "knownLength": round(math.hypot(25.0, 25.0), 6)}]
        return {"pairs": pairs, "holdout": holdout, "scaleChecks": scale_checks}

    planar_cases = [
        ("cal-planar-good", "good", 4.0, 0.05, False, 0.25, 0.01, 0.25, 501),
        ("cal-planar-defect-outlier", "defect", 4.0, 0.05, True, 5.0, 0.25, 5.0, 502),
        ("cal-planar-blur-jitter", "blur", 4.0, 0.25, False, 0.40, 0.02, 0.45, 503),
        ("cal-planar-noise-jitter", "noise", 4.0, 0.35, False, 0.50, 0.03, 0.55, 504),
        ("cal-planar-camera-lens", "camera_lens", 6.25, 0.08, False, 0.25, 0.01, 0.25, 505),
    ]
    for sid, cond, scale_px, jitter, is_outlier, max_rmse, max_scale_err, max_holdout, seed in planar_cases:
        # Synthetic dark placeholder board PNG matching imagePath requirement
        write_png_gray8(imgs / f"{sid}.png", [[40 if ((x // 40 + y // 40) % 2 == 0) else 210 for x in range(320)] for y in range(240)])
        payload = make_planar_payload(scale_px, jitter, is_outlier, seed)
        lfile = f"labels/{sid}.json"
        exp = {
            "expectFound": True,
            "holdoutPairs": payload["holdout"],
            "maxReprojectionErrorMm": max_rmse,
            "maxScaleErrorRatio": max_scale_err,
            "maxHoldoutErrorMm": max_holdout,
            "isFaultInjection": is_outlier,
        }
        write_json(DATASETS / "calibration" / "v1" / lfile, {"sampleId": sid, "condition": cond, "nodeType": "calibration.planar", "image": f"images/{sid}.png", "groundTruth": exp})
        samples.append({
            "sampleId": sid, "condition": cond, "imagePath": f"images/{sid}.png", "labelPath": lfile,
            "nodeType": "calibration.planar",
            "parameters": {
                "pairsJson": json.dumps(payload["pairs"]),
                "scaleCheckJson": json.dumps(payload["scaleChecks"]),
                "sourceFrame": "ImagePixel", "targetFrame": "Workpiece", "targetUnit": "mm",
            },
            "repeatCount": 1,
            "expected": exp,
        })

    meta = {
        "datasetId": "calibration-v1", "category": "calibration", "version": "v1",
        "title": "Camera & Planar Calibration Acceptance Dataset",
        "description": "Validates board corner detection, reprojection error, physical scale check error, and held-out point accuracy.",
        "nodeTypes": ["calibration.charuco", "calibration.planar"],
        "requiredConditions": CONDITIONS,
        "metrics": ["reprojectionError", "scaleError", "holdoutError"],
    }
    expected = {
        "schemaVersion": 1, "datasetId": "calibration-v1", "category": "calibration",
        "expectedErrorRange": {"maxMeanReprojectionError": 0.45, "maxScaleErrorRatio": 0.03, "maxHoldoutError": 0.55},
        "runtimeRangeMs": {"minMs": 0.01, "maxP50Ms": 90.0, "maxP95Ms": 450.0, "maxSingleMs": 700.0},
        "memoryLimitMb": {"maxDeltaMb": 96.0, "maxWorkingSetMb": 1024.0},
        "thresholds": {"maxMeanReprojectionError": 0.45, "maxScaleErrorRatio": 0.03, "maxHoldoutError": 0.55},
        "windowsResult": {"platform": "Windows", "expectedReprojectionError": 0.10, "expectedScaleErrorRatio": 0.005},
        "linuxResult": {"platform": "Linux", "expectedReprojectionError": 0.10, "expectedScaleErrorRatio": 0.005},
        "samples": samples,
    }
    write_json(DATASETS / "calibration" / "v1" / "metadata.json", meta)
    write_json(DATASETS / "calibration" / "v1" / "expected.json", expected)


def build_readme() -> None:
    (DATASETS / "README.md").write_text(
        "# VisionStudio 算法样本级验收数据集\n\n"
        "每个算法大类按 `datasets/<category>/<version>/` 组织：\n"
        "- `images/`：固定测试图像（不随被测代码动态修改）\n"
        "- `labels/`：逐样本真值标注 JSON\n"
        "- `expected.json`：期望误差范围、Windows/Linux 基线结果、运行时间范围、内存上限与验收指标阈值\n"
        "- `metadata.json`：算法族、覆盖节点类型与 8 类工况声明（良品/缺陷/边界/光照/模糊/噪声/尺寸/相机镜头）\n\n"
        "## 包含数据集\n"
        "- `caliper/v1`：**Caliper 2.0 固定基准集**（位置误差、重复性、漏检率、误检率）\n"
        "- `fitting/v1`：直线、圆、椭圆拟合（几何误差、离群点比例、拟合失败率）\n"
        "- `scratch/v1`：划痕检测（Precision、Recall、F1、误报率）\n"
        "- `defect/v1`：参考比对缺陷检测（Precision、Recall、F1、误报率）\n"
        "- `calibration/v1`：标定（重投影误差、尺度误差、留出集误差）\n"
        "- `ocr/v1`：OCR 识别（字符准确率、整行准确率）\n"
        "- `3d/v1`：3D 深度测量（高度误差、体积误差、点云缺失率）\n"
        "- `inference/v1`：ONNX 推理节点（单张耗时、吞吐量、峰值内存）\n\n"
        "## 生成与运行\n"
        "```powershell\n"
        "py scripts/generate-acceptance-datasets.py\n"
        "pwsh scripts/run-dataset-acceptance.ps1\n"
        "```\n",
        encoding="utf-8",
    )


def main() -> None:
    DATASETS.mkdir(parents=True, exist_ok=True)
    build_caliper()
    build_fitting()
    build_scratch()
    build_defect()
    build_calibration()
    build_ocr(DATASETS, SAMPLES_IMAGES)
    build_3d(DATASETS)
    build_inference(DATASETS, TEST_FIXTURES)
    build_readme()
    print("Generated all acceptance datasets under", DATASETS)


if __name__ == "__main__":
    main()
