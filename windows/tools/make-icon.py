#!/usr/bin/env python3
"""Generate windows/src/TabloTV.App/Assets/TabloTV.ico.

No third-party imaging library: PNGs are encoded with zlib and packed into a
Vista-style PNG ICO by hand, so the icon can be regenerated on any machine that
has a stock Python 3. Shapes are supersampled 4x and box-filtered for antialiasing.
"""

import math
import os
import struct
import zlib

SIZES = [16, 24, 32, 48, 64, 128, 256]
SS = 4  # supersampling factor

# Rounded-square screen in the app's accent blue, with a white play triangle.
BG_TOP = (0x3E, 0xA8, 0xF5)
BG_BOTTOM = (0x1C, 0x6F, 0xC4)
GLYPH = (0xFF, 0xFF, 0xFF)


def rounded_rect(x, y, left, top, right, bottom, radius):
    """Signed containment test for a rounded rectangle."""
    if x < left or x > right or y < top or y > bottom:
        return False
    cx = min(max(x, left + radius), right - radius)
    cy = min(max(y, top + radius), bottom - radius)
    return math.hypot(x - cx, y - cy) <= radius


def in_triangle(x, y, pts):
    def sign(ax, ay, bx, by, cx, cy):
        return (ax - cx) * (by - cy) - (bx - cx) * (ay - cy)

    d1 = sign(x, y, *pts[0], *pts[1])
    d2 = sign(x, y, *pts[1], *pts[2])
    d3 = sign(x, y, *pts[2], *pts[0])
    has_neg = (d1 < 0) or (d2 < 0) or (d3 < 0)
    has_pos = (d1 > 0) or (d2 > 0) or (d3 > 0)
    return not (has_neg and has_pos)


def render(size):
    """Return RGBA bytes for one icon size."""
    n = size * SS
    # Geometry in supersampled space.
    margin = n * 0.06
    left, top, right, bottom = margin, margin, n - margin, n - margin
    radius = n * 0.22

    # Play triangle, optically centred (nudged right of true centre).
    tw = n * 0.30
    th = n * 0.34
    cx = n * 0.53
    cy = n * 0.5
    tri = [
        (cx - tw / 2, cy - th / 2),
        (cx - tw / 2, cy + th / 2),
        (cx + tw / 2, cy),
    ]

    # Accumulate coverage per output pixel.
    out = bytearray(size * size * 4)
    for py in range(size):
        for px in range(size):
            bg_hits = 0
            glyph_hits = 0
            shade = 0.0
            for sy in range(SS):
                for sx in range(SS):
                    x = px * SS + sx + 0.5
                    y = py * SS + sy + 0.5
                    if not rounded_rect(x, y, left, top, right, bottom, radius):
                        continue
                    bg_hits += 1
                    shade += y / n
                    if in_triangle(x, y, tri):
                        glyph_hits += 1

            total = SS * SS
            alpha = bg_hits / total
            if alpha == 0:
                continue

            t = (shade / bg_hits) if bg_hits else 0.5
            base = tuple(
                round(BG_TOP[i] + (BG_BOTTOM[i] - BG_TOP[i]) * t) for i in range(3)
            )
            g = glyph_hits / total
            # Composite the glyph over the background by its own coverage.
            colour = tuple(round(base[i] * (1 - g) + GLYPH[i] * g) for i in range(3))

            o = (py * size + px) * 4
            out[o] = colour[0]
            out[o + 1] = colour[1]
            out[o + 2] = colour[2]
            out[o + 3] = round(alpha * 255)
    return bytes(out)


def png(size, rgba):
    """Minimal RGBA PNG encoder."""

    def chunk(tag, data):
        body = tag + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body))

    raw = bytearray()
    stride = size * 4
    for y in range(size):
        raw.append(0)  # filter type 0 (None)
        raw += rgba[y * stride:(y + 1) * stride]

    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
        + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
        + chunk(b"IEND", b"")
    )


def main():
    images = [(size, png(size, render(size))) for size in SIZES]

    header = struct.pack("<HHH", 0, 1, len(images))
    offset = len(header) + 16 * len(images)
    entries = b""
    for size, data in images:
        entries += struct.pack(
            "<BBBBHHII",
            size if size < 256 else 0,
            size if size < 256 else 0,
            0,
            0,
            1,
            32,
            len(data),
            offset,
        )
        offset += len(data)

    out_path = os.path.join(
        os.path.dirname(os.path.abspath(__file__)),
        "..", "src", "TabloTV.App", "Assets", "TabloTV.ico",
    )
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    with open(out_path, "wb") as f:
        f.write(header + entries + b"".join(data for _, data in images))
    print(f"wrote {os.path.normpath(out_path)} ({offset} bytes, {len(images)} sizes)")


if __name__ == "__main__":
    main()
