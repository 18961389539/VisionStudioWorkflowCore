"""Builders for OCR, 3D depth, and ONNX inference acceptance datasets."""
from __future__ import annotations

import pathlib
import shutil

from lib.acceptance_png import (
    CONDITIONS,
    Lcg,
    clamp8,
    clamp16,
    read_png_gray,
    reset_dir,
    write_json,
    write_png_gray8,
    write_png_gray16,
    write_png_rgb8,
)


def build_ocr(datasets: pathlib.Path, samples_images: pathlib.Path) -> None:
    imgs, _ = reset_dir(datasets / "ocr" / "v1")
    samples = []

    def add_sample(sid: str, cond: str, img_file: str, gt_text: str, min_char_acc: float = 0.85, expect_exact: bool = False) -> None:
        lfile = f"labels/{sid}.json"
        exp = {"expectedText": gt_text, "minCharAccuracy": min_char_acc, "expectExactLine": expect_exact}
        write_json(datasets / "ocr" / "v1" / lfile, {"sampleId": sid, "condition": cond, "nodeType": "recognition.ppocr", "image": img_file, "groundTruth": exp})
        samples.append({
            "sampleId": sid, "condition": cond, "imagePath": img_file, "labelPath": lfile,
            "nodeType": "recognition.ppocr",
            "parameters": {"resizeMode": "long", "minScore": 0.3, "threads": 2},
            "repeatCount": 1, "expected": exp
        })

    base_rows = read_png_gray(samples_images / "codes-and-ocr/Unlabeled/ocr-text-lines.png")
    bh, bw = len(base_rows), len(base_rows[0])

    shutil.copy2(samples_images / "codes-and-ocr/Unlabeled/ocr-text-lines.png", imgs / "ocr-good-lines.png")
    add_sample("ocr-good-lines", "good", "images/ocr-good-lines.png", "LOT 20261203\nSN 006731\nSTATUS PASS", min_char_acc=0.90)

    rng = Lcg(602)
    write_png_gray8(imgs / "ocr-defect-blank.png", [[clamp8(242 + (rng.next() - 0.5) * 4) for _ in range(480)] for _ in range(180)])
    add_sample("ocr-defect-blank", "defect", "images/ocr-defect-blank.png", "", min_char_acc=1.0, expect_exact=True)

    y0, y1 = int(bh * 0.58), int(bh * 0.82)
    x0, x1 = int(bw * 0.06), int(bw * 0.52)
    write_png_gray8(imgs / "ocr-boundary-status.png", [row[x0:x1] for row in base_rows[y0:y1]])
    add_sample("ocr-boundary-status", "boundary", "images/ocr-boundary-status.png", "STATUS PASS", min_char_acc=0.90, expect_exact=True)

    shutil.copy2(samples_images / "codes-and-ocr/Unlabeled/ocr-text-lowcontrast.png", imgs / "ocr-illumination-lowcontrast.png")
    add_sample("ocr-illumination-lowcontrast", "illumination", "images/ocr-illumination-lowcontrast.png", "LOT 20261204\nSN 007512\nSTATUS PASS", min_char_acc=0.85)

    blurred = [[clamp8((base_rows[max(0, y - 1)][x] + base_rows[min(bh - 1, y + 1)][x] + base_rows[y][max(0, x - 1)] + base_rows[y][min(bw - 1, x + 1)] + 2 * base_rows[y][x]) / 6.0) for x in range(bw)] for y in range(bh)]
    write_png_gray8(imgs / "ocr-blur.png", blurred)
    add_sample("ocr-blur", "blur", "images/ocr-blur.png", "LOT 20261203\nSN 006731\nSTATUS PASS", min_char_acc=0.85)

    rng = Lcg(606)
    noisy = [[clamp8(base_rows[y][x] + (rng.next() - 0.5) * 24.0) for x in range(bw)] for y in range(bh)]
    write_png_gray8(imgs / "ocr-noise.png", noisy)
    add_sample("ocr-noise", "noise", "images/ocr-noise.png", "LOT 20261203\nSN 006731\nSTATUS PASS", min_char_acc=0.85)

    sw, sh = int(bw * 0.75), int(bh * 0.75)
    scaled = [[base_rows[min(bh - 1, int(y / 0.75))][min(bw - 1, int(x / 0.75))] for x in range(sw)] for y in range(sh)]
    write_png_gray8(imgs / "ocr-scale.png", scaled)
    add_sample("ocr-scale", "scale", "images/ocr-scale.png", "LOT 20261203\nSN 006731\nSTATUS PASS", min_char_acc=0.85)

    rgb_rows = [[(base_rows[y][x], clamp8(base_rows[y][x] * 0.96), clamp8(base_rows[y][x] * 0.90)) for x in range(bw)] for y in range(bh)]
    write_png_rgb8(imgs / "ocr-camera-rgb.png", rgb_rows)
    add_sample("ocr-camera-rgb", "camera_lens", "images/ocr-camera-rgb.png", "LOT 20261203\nSN 006731\nSTATUS PASS", min_char_acc=0.90)

    meta = {
        "datasetId": "ocr-v1", "category": "ocr", "version": "v1",
        "title": "Industrial OCR Acceptance Dataset",
        "description": "Evaluates character accuracy and full-line accuracy for PP-OCRv3 / OCR recognition nodes.",
        "nodeTypes": ["recognition.ppocr", "recognition.ocr"],
        "requiredConditions": CONDITIONS,
        "metrics": ["characterAccuracy", "lineAccuracy"],
    }
    expected = {
        "schemaVersion": 1, "datasetId": "ocr-v1", "category": "ocr",
        "expectedErrorRange": {"minCharacterAccuracy": 0.90, "minLineAccuracy": 0.25},
        "runtimeRangeMs": {"minMs": 0.5, "maxP50Ms": 450.0, "maxP95Ms": 1300.0, "maxSingleMs": 1600.0},
        "memoryLimitMb": {"maxDeltaMb": 256.0, "maxWorkingSetMb": 1536.0},
        "thresholds": {"minCharacterAccuracy": 0.90, "minLineAccuracy": 0.25},
        "windowsResult": {"platform": "Windows", "expectedCharacterAccuracy": 0.96, "expectedLineAccuracy": 0.50},
        "linuxResult": {"platform": "Linux", "expectedCharacterAccuracy": 0.96, "expectedLineAccuracy": 0.50},
        "samples": samples,
    }
    write_json(datasets / "ocr" / "v1" / "metadata.json", meta)
    write_json(datasets / "ocr" / "v1" / "expected.json", expected)


def build_3d(datasets: pathlib.Path) -> None:
    imgs, _ = reset_dir(datasets / "3d" / "v1")
    samples = []

    def gen_depth_16(path: pathlib.Path, w: int, h: int, boss_w: int, boss_h: int, height_mm: float,
                     mm_per_count: float = 0.01, mm_per_px: float = 0.25, base_mm: float = 10.0,
                     dropout_mod: int = 0, noise_mm: float = 0.0, blur: bool = False, seed: int = 700) -> dict:
        rng = Lcg(seed)
        bx0, by0 = (w - boss_w) // 2, (h - boss_h) // 2
        grid = [[base_mm] * w for _ in range(h)]
        for y in range(by0, by0 + boss_h):
            for x in range(bx0, bx0 + boss_w):
                grid[y][x] = base_mm + height_mm
        if blur:
            grid = [[(grid[max(0, y - 1)][x] + grid[min(h - 1, y + 1)][x] + grid[y][max(0, x - 1)] + grid[y][min(w - 1, x + 1)] + 2 * grid[y][x]) / 6.0 for x in range(w)] for y in range(h)]

        rows16 = []
        valid_total = 0
        total_px = w * h
        for y in range(h):
            row = []
            for x in range(w):
                if dropout_mod > 0 and ((x * 13 + y * 29) % dropout_mod == 0):
                    row.append(0)
                else:
                    z = grid[y][x] + (rng.next() - 0.5) * 2 * noise_mm
                    row.append(max(1, clamp16(z / mm_per_count)))
                    valid_total += 1
            rows16.append(row)
        write_png_gray16(path, rows16)
        missing_rate = 1.0 - (valid_total / total_px)
        true_vol = boss_w * boss_h * (mm_per_px ** 2) * height_mm
        return {
            "mmPerCount": mm_per_count,
            "mmPerPixel": mm_per_px,
            "baseHeightMm": base_mm,
            "expectedHeightMm": height_mm,
            "expectedVolumeMm3": round(true_vol, 3),
            "expectedMissingRate": round(missing_rate, 6),
        }

    depth_cases = [
        ("3d-good-step", "good", 320, 240, 100, 80, 5.0, 0.01, 0.25, 10.0, 0, 0.02, False, 0.15, 0.05, 0.02, 701),
        ("3d-defect-dropout", "defect", 320, 240, 100, 80, 5.0, 0.01, 0.25, 10.0, 5, 0.02, False, 0.20, 0.10, 0.25, 702),
        ("3d-boundary-thin", "boundary", 320, 240, 40, 40, 1.2, 0.01, 0.25, 10.0, 0, 0.02, False, 0.15, 0.06, 0.02, 703),
        ("3d-illumination-offset", "illumination", 320, 240, 100, 80, 4.5, 0.01, 0.25, 22.0, 0, 0.02, False, 0.15, 0.05, 0.02, 704),
        ("3d-blur-edge", "blur", 320, 240, 100, 80, 5.0, 0.01, 0.25, 10.0, 0, 0.02, True, 0.25, 0.08, 0.02, 705),
        ("3d-noise-jitter", "noise", 320, 240, 100, 80, 5.0, 0.01, 0.25, 10.0, 97, 0.15, False, 0.25, 0.08, 0.03, 706),
        ("3d-scale-coarse", "scale", 480, 360, 140, 120, 8.0, 0.01, 0.40, 10.0, 0, 0.03, False, 0.20, 0.05, 0.02, 707),
        ("3d-camera-lens-pitch", "camera_lens", 320, 240, 100, 80, 6.0, 0.005, 0.20, 8.0, 101, 0.02, False, 0.15, 0.05, 0.02, 708),
    ]
    for sid, cond, w, h, bw, bh, hmm, mpc, mpp, bmm, drop, nmm, blur, max_herr, max_verr, max_miss, seed in depth_cases:
        img_rel = f"images/{sid}.png"
        gt = gen_depth_16(imgs / f"{sid}.png", w, h, bw, bh, hmm, mpc, mpp, bmm, drop, nmm, blur, seed)
        gt["maxHeightErrorMm"] = max_herr
        gt["maxVolumeErrorRatio"] = max_verr
        gt["maxMissingRate"] = max_miss
        lfile = f"labels/{sid}.json"
        write_json(datasets / "3d" / "v1" / lfile, {"sampleId": sid, "condition": cond, "nodeType": "image.depthScale", "image": img_rel, "groundTruth": gt})
        samples.append({
            "sampleId": sid, "condition": cond, "imagePath": img_rel, "labelPath": lfile,
            "nodeType": "image.depthScale",
            "parameters": {"inputBits": 16, "outputBits": "8", "overflowPolicy": "saturate"},
            "repeatCount": 1, "expected": gt,
        })

    meta = {
        "datasetId": "3d-v1", "category": "3d", "version": "v1",
        "title": "3D Depth Height, Volume & Point-Cloud Missing Rate Benchmark",
        "description": "Validates 16-bit calibrated depth maps across step height error (mm), volume error ratio, and invalid/missing point-cloud pixel rate.",
        "nodeTypes": ["image.depthScale", "calibration.handEye3D"],
        "requiredConditions": CONDITIONS,
        "metrics": ["heightErrorMm", "volumeErrorRatio", "pointCloudMissingRate"],
    }
    expected = {
        "schemaVersion": 1, "datasetId": "3d-v1", "category": "3d",
        "expectedErrorRange": {"maxMeanHeightErrorMm": 0.20, "maxMeanVolumeErrorRatio": 0.06, "maxMeanMissingRate": 0.05},
        "runtimeRangeMs": {"minMs": 0.01, "maxP50Ms": 40.0, "maxP95Ms": 250.0, "maxSingleMs": 400.0},
        "memoryLimitMb": {"maxDeltaMb": 64.0, "maxWorkingSetMb": 1024.0},
        "thresholds": {"maxMeanHeightErrorMm": 0.20, "maxMeanVolumeErrorRatio": 0.06, "maxMeanMissingRate": 0.05},
        "windowsResult": {"platform": "Windows", "expectedHeightErrorMm": 0.02, "expectedVolumeErrorRatio": 0.01},
        "linuxResult": {"platform": "Linux", "expectedHeightErrorMm": 0.02, "expectedVolumeErrorRatio": 0.01},
        "samples": samples,
    }
    write_json(datasets / "3d" / "v1" / "metadata.json", meta)
    write_json(datasets / "3d" / "v1" / "expected.json", expected)


def build_inference(datasets: pathlib.Path, test_fixtures: pathlib.Path) -> None:
    imgs, _ = reset_dir(datasets / "inference" / "v1")
    samples = []

    models_dir = datasets / "inference" / "v1" / "models"
    models_dir.mkdir(parents=True, exist_ok=True)
    for model_name in ("inference-obb.onnx", "inference-pose.onnx", "inference-instance-seg.onnx"):
        shutil.copy2(test_fixtures / model_name, models_dir / model_name)

    cases = [
        ("inf-good-obb", "good", "inference.obb", "models/inference-obb.onnx", 320, 320, 0, 0.0, 801),
        ("inf-defect-pose", "defect", "inference.pose", "models/inference-pose.onnx", 320, 320, 0, 0.0, 802),
        ("inf-boundary-seg", "boundary", "inference.instanceSegmentation", "models/inference-instance-seg.onnx", 320, 320, 0, 0.0, 803),
        ("inf-illumination-obb", "illumination", "inference.obb", "models/inference-obb.onnx", 320, 320, 40, 0.0, 804),
        ("inf-blur-pose", "blur", "inference.pose", "models/inference-pose.onnx", 320, 320, 0, 0.0, 805),
        ("inf-noise-seg", "noise", "inference.instanceSegmentation", "models/inference-instance-seg.onnx", 320, 320, 0, 15.0, 806),
        ("inf-scale-hd-obb", "scale", "inference.obb", "models/inference-obb.onnx", 640, 480, 0, 0.0, 807),
        ("inf-camera-lens-pose", "camera_lens", "inference.pose", "models/inference-pose.onnx", 640, 480, 0, 3.0, 808),
    ]
    for sid, cond, ntype, model_rel, w, h, offset, noise, seed in cases:
        rng = Lcg(seed)
        rows = [[(clamp8(120 + offset + (rng.next() - 0.5) * noise), clamp8(130 + offset), clamp8(140 + offset)) for _ in range(w)] for _ in range(h)]
        write_png_rgb8(imgs / f"{sid}.png", rows)
        params = {
            "modelPath": model_rel,
            "inputWidth": 32,
            "inputHeight": 32,
            "confidenceThreshold": 0.5,
            "nmsThreshold": 0.45,
        }
        if ntype == "inference.pose":
            params["numKeypoints"] = 17
        exp = {"expectCountAtLeast": 1}
        lfile = f"labels/{sid}.json"
        write_json(datasets / "inference" / "v1" / lfile, {"sampleId": sid, "condition": cond, "nodeType": ntype, "image": f"images/{sid}.png", "groundTruth": exp})
        samples.append({
            "sampleId": sid, "condition": cond, "imagePath": f"images/{sid}.png", "labelPath": lfile,
            "nodeType": ntype, "parameters": params, "repeatCount": 5, "expected": exp
        })

    meta = {
        "datasetId": "inference-v1", "category": "inference", "version": "v1",
        "title": "ONNX Inference Latency, Throughput & Memory Benchmark",
        "description": "Benchmarks single-image latency, throughput (FPS), and peak memory delta across ONNX OBB, Pose, and Instance Segmentation nodes.",
        "nodeTypes": ["inference.obb", "inference.pose", "inference.instanceSegmentation"],
        "requiredConditions": CONDITIONS,
        "metrics": ["singleImageLatencyMs", "throughputFps", "peakMemoryMb"],
    }
    expected = {
        "schemaVersion": 1, "datasetId": "inference-v1", "category": "inference",
        "expectedErrorRange": {"minDetectedRate": 1.0},
        "runtimeRangeMs": {"minMs": 0.05, "maxP50Ms": 60.0, "maxP95Ms": 150.0, "maxSingleMs": 400.0},
        "memoryLimitMb": {"maxDeltaMb": 128.0, "maxWorkingSetMb": 1536.0},
        "thresholds": {"maxSingleImageLatencyMs": 100.0, "minThroughputFps": 10.0, "maxPeakMemoryDeltaMb": 128.0},
        "windowsResult": {"platform": "Windows", "expectedLatencyMs": 4.0, "expectedThroughputFps": 250.0},
        "linuxResult": {"platform": "Linux", "expectedLatencyMs": 4.0, "expectedThroughputFps": 250.0},
        "samples": samples,
    }
    write_json(datasets / "inference" / "v1" / "metadata.json", meta)
    write_json(datasets / "inference" / "v1" / "expected.json", expected)
