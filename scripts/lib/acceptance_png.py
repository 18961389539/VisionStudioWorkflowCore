"""Pure-stdlib PNG read/write and JSON helpers for acceptance dataset generation."""
from __future__ import annotations

import json
import math
import pathlib
import shutil
import struct
import zlib

CONDITIONS = [
    "good",
    "defect",
    "boundary",
    "illumination",
    "blur",
    "noise",
    "scale",
    "camera_lens",
]


class Lcg:
    def __init__(self, seed: int) -> None:
        self.state = seed & 0xFFFFFFFF

    def next(self) -> float:
        self.state = (1103515245 * self.state + 12345) & 0x7FFFFFFF
        return self.state / 0x7FFFFFFF


def clamp8(v: float) -> int:
    return max(0, min(255, int(round(v))))


def clamp16(v: float) -> int:
    return max(0, min(65535, int(round(v))))


def png_chunk(tag: bytes, data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)


def write_png_gray8(path: pathlib.Path, rows: list[list[int]]) -> None:
    h, w = len(rows), len(rows[0])
    raw = b"".join(b"\x00" + bytes(row) for row in rows)
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 0, 0, 0, 0)
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + png_chunk(b"IHDR", ihdr) + png_chunk(b"IDAT", zlib.compress(raw, 6)) + png_chunk(b"IEND", b""))


def write_png_rgb8(path: pathlib.Path, rows: list[list[tuple[int, int, int]]]) -> None:
    h, w = len(rows), len(rows[0])
    raw = bytearray()
    for row in rows:
        raw.append(0)
        for r, g, b in row:
            raw.extend((r, g, b))
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + png_chunk(b"IHDR", ihdr) + png_chunk(b"IDAT", zlib.compress(bytes(raw), 6)) + png_chunk(b"IEND", b""))


def write_png_gray16(path: pathlib.Path, rows: list[list[int]]) -> None:
    h, w = len(rows), len(rows[0])
    raw = bytearray()
    for row in rows:
        raw.append(0)
        for val in row:
            raw.extend(struct.pack(">H", val))
    ihdr = struct.pack(">IIBBBBB", w, h, 16, 0, 0, 0, 0)
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + png_chunk(b"IHDR", ihdr) + png_chunk(b"IDAT", zlib.compress(bytes(raw), 6)) + png_chunk(b"IEND", b""))


def read_png_gray(path: pathlib.Path) -> list[list[int]]:
    data = path.read_bytes()
    assert data[:8] == b"\x89PNG\r\n\x1a\n"
    pos = 8
    w = h = bit_depth = color_type = 0
    idat = bytearray()
    while pos < len(data):
        length = struct.unpack(">I", data[pos:pos + 4])[0]
        tag = data[pos + 4:pos + 8]
        chunk = data[pos + 8:pos + 8 + length]
        pos += 12 + length
        if tag == b"IHDR":
            w, h, bit_depth, color_type = struct.unpack(">IIBB", chunk[:10])
        elif tag == b"IDAT":
            idat.extend(chunk)
        elif tag == b"IEND":
            break
    bpp = {0: 1, 2: 3, 6: 4}[color_type] * (bit_depth // 8)
    raw = zlib.decompress(bytes(idat))
    stride = w * bpp
    recon = bytearray(h * stride)
    for y in range(h):
        ftype = raw[y * (stride + 1)]
        row_in = raw[y * (stride + 1) + 1:(y + 1) * (stride + 1)]
        row_out = y * stride
        for i in range(stride):
            a = recon[row_out + i - bpp] if i >= bpp else 0
            b = recon[row_out - stride + i] if y > 0 else 0
            c = recon[row_out - stride + i - bpp] if (y > 0 and i >= bpp) else 0
            x = row_in[i]
            if ftype == 1:
                x = (x + a) & 0xFF
            elif ftype == 2:
                x = (x + b) & 0xFF
            elif ftype == 3:
                x = (x + ((a + b) >> 1)) & 0xFF
            elif ftype == 4:
                p = a + b - c
                pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                pr = a if pa <= pb and pa <= pc else (b if pb <= pc else c)
                x = (x + pr) & 0xFF
            recon[row_out + i] = x
    rows: list[list[int]] = []
    for y in range(h):
        row = []
        base = y * stride
        for x in range(w):
            if color_type == 0:
                row.append(recon[base + x])
            else:
                r, g, b = recon[base + x * bpp], recon[base + x * bpp + 1], recon[base + x * bpp + 2]
                row.append(clamp8(0.299 * r + 0.587 * g + 0.114 * b))
        rows.append(row)
    return rows


def write_json(path: pathlib.Path, obj: object) -> None:
    path.write_text(json.dumps(obj, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def reset_dir(path: pathlib.Path) -> tuple[pathlib.Path, pathlib.Path]:
    if path.exists():
        shutil.rmtree(path)
    imgs = path / "images"
    labels = path / "labels"
    imgs.mkdir(parents=True, exist_ok=True)
    labels.mkdir(parents=True, exist_ok=True)
    return imgs, labels


def seg_dist(x: float, y: float, x1: float, y1: float, x2: float, y2: float) -> float:
    dx, dy = x2 - x1, y2 - y1
    l2 = dx * dx + dy * dy
    t = 0.0 if l2 == 0 else max(0.0, min(1.0, ((x - x1) * dx + (y - y1) * dy) / l2))
    return math.hypot(x - (x1 + t * dx), y - (y1 + t * dy))


def sigmoid_step(pos: float, center: float, width: float = 0.7) -> float:
    return 1.0 / (1.0 + math.exp(-max(-30.0, min(30.0, (pos - center) / width))))
