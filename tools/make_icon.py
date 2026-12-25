#!/usr/bin/env python3
"""Generate the Moddeck app icon (assets/app.ico + web/assets/favicon-256.png).

Pure standard library: rasterizes the mark with supersampling and packs PNGs
into a Windows .ico file.
"""

from __future__ import annotations

import math
import struct
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def lerp(a: float, b: float, t: float) -> float:
    return a + (b - a) * t


def rounded_rect_sdf(x: float, y: float, cx: float, cy: float, hw: float, hh: float, r: float) -> float:
    qx = abs(x - cx) - (hw - r)
    qy = abs(y - cy) - (hh - r)
    return math.hypot(max(qx, 0.0), max(qy, 0.0)) + min(max(qx, qy), 0.0) - r


def point_in_poly(x: float, y: float, pts: list[tuple[float, float]]) -> bool:
    inside = False
    j = len(pts) - 1
    for i in range(len(pts)):
        xi, yi = pts[i]
        xj, yj = pts[j]
        if ((yi > y) != (yj > y)) and (x < (xj - xi) * (y - yi) / (yj - yi + 1e-12) + xi):
            inside = not inside
        j = i
    return inside


def dist_to_segment(px: float, py: float, ax: float, ay: float, bx: float, by: float) -> float:
    dx, dy = bx - ax, by - ay
    t = max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / (dx * dx + dy * dy + 1e-12)))
    return math.hypot(px - (ax + t * dx), py - (ay + t * dy))


def in_stroke(x: float, y: float, pts: list[tuple[float, float]], width: float) -> bool:
    return any(dist_to_segment(x, y, *pts[i], *pts[i + 1]) <= width / 2 for i in range(len(pts) - 1))


def render(size: int) -> list[tuple[int, int, int, int]]:
    ss = 4
    n = size * ss
    out_a = [0.0] * (size * size)
    out_r = [0.0] * (size * size)
    out_g = [0.0] * (size * size)
    out_b = [0.0] * (size * size)

    # Geometry in 0..1 space.
    top = [(0.5, 0.17), (0.86, 0.355), (0.5, 0.54), (0.14, 0.355)]
    mid = [(0.14, 0.49), (0.5, 0.675), (0.86, 0.49)]
    low = [(0.14, 0.635), (0.5, 0.82), (0.86, 0.635)]

    for sy in range(n):
        y = (sy + 0.5) / n
        for sx in range(n):
            x = (sx + 0.5) / n
            # Background rounded square (margin 2.5%).
            d = rounded_rect_sdf(x, y, 0.5, 0.5, 0.475, 0.475, 0.225)
            if d > 0:
                continue
            # Soft lime gradient, slightly warmer toward bottom.
            t = max(0.0, min(1.0, (x * 0.35 + y * 0.8)))
            r = lerp(226, 176, t)
            g = lerp(255, 240, t)
            b = lerp(132, 70, t)
            # Glow highlight top-left.
            hl = max(0.0, 1.0 - math.hypot(x - 0.28, y - 0.2) / 0.55) ** 2
            r, g, b = lerp(r, 246, hl * 0.45), lerp(g, 255, hl * 0.45), lerp(b, 180, hl * 0.45)

            ink = (12.0, 16.0, 7.0)
            a = 1.0
            dark = False
            # Top diamond filled.
            if point_in_poly(x, y, top):
                dark = True
            # Chevron strokes (outer edges + inner V).
            w = 0.092 if size >= 32 else 0.11
            if in_stroke(x, y, mid, w) or in_stroke(x, y, low, w):
                dark = True
            if dark:
                r, g, b = ink

            idx = (sy // ss) * size + (sx // ss)
            out_a[idx] += 1.0
            out_r[idx] += r
            out_g[idx] += g
            out_b[idx] += b

    total = float(ss * ss)
    pixels = []
    for i in range(size * size):
        if out_a[i] <= 0:
            pixels.append((0, 0, 0, 0))
        else:
            cnt = out_a[i]
            pixels.append((
                int(round(out_r[i] / cnt)),
                int(round(out_g[i] / cnt)),
                int(round(out_b[i] / cnt)),
                int(round(255 * cnt / total)),
            ))
    return pixels


def png_bytes(size: int, pixels: list[tuple[int, int, int, int]]) -> bytes:
    raw = bytearray()
    for y in range(size):
        raw.append(0)
        for x in range(size):
            r, g, b, a = pixels[y * size + x]
            raw.extend((r, g, b, a))

    def chunk(tag: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
        + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
        + chunk(b"IEND", b"")
    )


def main() -> None:
    sizes = [16, 24, 32, 48, 64, 128, 256]
    images = {}
    for size in sizes:
        pixels = render(size)
        images[size] = (pixels, png_bytes(size, pixels))
    icon_dir = ROOT / "desktop" / "ModdeckDesktop" / "Assets"
    icon_dir.mkdir(parents=True, exist_ok=True)
    entries = []
    blobs = []
    offset = 6 + 16 * len(sizes)
    for size in sizes:
        blob = images[size][1]
        entries.append(struct.pack("<BBBBHHII", size if size < 256 else 0, size if size < 256 else 0, 0, 0, 1, 32, len(blob), offset))
        blobs.append(blob)
        offset += len(blob)
    ico = struct.pack("<HHH", 0, 1, len(sizes)) + b"".join(entries) + b"".join(blobs)
    (icon_dir / "app.ico").write_bytes(ico)
    web_assets = ROOT / "web" / "assets"
    (web_assets / "favicon-256.png").write_bytes(images[256][1])
    (web_assets / "favicon-32.png").write_bytes(images[32][1])
    print(f"Wrote {icon_dir / 'app.ico'} ({len(ico)} bytes) and web favicons")


if __name__ == "__main__":
    main()
