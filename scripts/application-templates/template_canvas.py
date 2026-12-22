#!/usr/bin/env python3
"""Deterministic grayscale canvas and dependency-free PNG writer for application templates."""

from __future__ import annotations

import binascii
import struct
import zlib
from typing import Callable

WIDTH = 640
HEIGHT = 480
BG = 24
FG = 230


class Canvas:
    """Small deterministic 8-bit grayscale canvas with a dependency-free PNG writer."""

    def __init__(self, background: int = BG, width: int = WIDTH, height: int = HEIGHT) -> None:
        self.width = width
        self.height = height
        self.rows = [bytearray([background]) * width for _ in range(height)]

    def rect(self, x: int, y: int, width: int, height: int, gray: int) -> None:
        x0, y0 = max(0, x), max(0, y)
        x1, y1 = min(self.width, x + width), min(self.height, y + height)
        row = bytes([gray]) * max(0, x1 - x0)
        for yy in range(y0, y1):
            self.rows[yy][x0:x1] = row

    def circle(self, cx: int, cy: int, radius: int, gray: int) -> None:
        rr = radius * radius
        for yy in range(max(0, cy - radius), min(self.height, cy + radius + 1)):
            dy = yy - cy
            span = int((rr - dy * dy) ** 0.5)
            x0, x1 = max(0, cx - span), min(self.width, cx + span + 1)
            self.rows[yy][x0:x1] = bytes([gray]) * (x1 - x0)

    def to_png(self) -> bytes:
        raw = b"".join(b"\x00" + bytes(row) for row in self.rows)
        return b"".join(
            [
                b"\x89PNG\r\n\x1a\n",
                _png_chunk(b"IHDR", struct.pack(">IIBBBBB", self.width, self.height, 8, 0, 0, 0, 0)),
                _png_chunk(b"IDAT", zlib.compress(raw, 9)),
                _png_chunk(b"IEND", b""),
            ]
        )


def _png_chunk(kind: bytes, data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", binascii.crc32(kind + data) & 0xFFFFFFFF)



def _render_png(writer: Callable[[Canvas], None]) -> bytes:
    canvas = Canvas()
    writer(canvas)
    return canvas.to_png()
