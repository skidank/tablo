#!/usr/bin/env python3
"""Generate windows/src/TabloTV.App/Assets/TabloTV.ico.

No third-party imaging library: PNGs are encoded with zlib and packed into a
Vista-style PNG ICO by hand, so the icon can be regenerated on any machine that
has a stock Python 3.
"""

import math
import os
import struct
import zlib

SIZES = [16, 24, 32, 48, 64, 128, 256]

# The same TV-with-antenna design as the macOS icon (Support/Icon/AppIcon.svg),
# drawn here as signed-distance shapes in that SVG's 1024-unit coordinate space.
# The SVG's 824-unit tile (100..924) is mapped full-bleed onto the ICO, keeping
# a small transparent margin. Coverage comes from the signed distance (analytic
# antialiasing), so one sample per pixel is enough.
TILE_LO, TILE_HI = 100.0, 924.0
MARGIN = 0.04  # fraction of the icon left transparent on each side


def hexrgb(h):
    return tuple(int(h[i:i + 2], 16) for i in (1, 3, 5))


def lerp(a, b, t):
    t = min(max(t, 0.0), 1.0)
    return tuple(a[i] + (b[i] - a[i]) * t for i in range(3))


def sd_round_rect(x, y, left, top, right, bottom, r):
    cx, cy = (left + right) / 2, (top + bottom) / 2
    hx, hy = (right - left) / 2 - r, (bottom - top) / 2 - r
    qx, qy = abs(x - cx) - hx, abs(y - cy) - hy
    outside = math.hypot(max(qx, 0.0), max(qy, 0.0))
    return outside + min(max(qx, qy), 0.0) - r


def sd_circle(x, y, cx, cy, r):
    return math.hypot(x - cx, y - cy) - r


def seg_dist(x, y, ax, ay, bx, by):
    dx, dy = bx - ax, by - ay
    t = min(max(((x - ax) * dx + (y - ay) * dy) / (dx * dx + dy * dy), 0.0), 1.0)
    return math.hypot(x - (ax + dx * t), y - (ay + dy * t))


def sd_capsule(x, y, ax, ay, bx, by, r):
    return seg_dist(x, y, ax, ay, bx, by) - r


def sd_polygon(x, y, pts):
    d = min(seg_dist(x, y, *pts[i], *pts[(i + 1) % len(pts)]) for i in range(len(pts)))
    inside = False
    j = len(pts) - 1
    for i in range(len(pts)):
        (xi, yi), (xj, yj) = pts[i], pts[j]
        if (yi > y) != (yj > y) and x < (xj - xi) * (y - yi) / (yj - yi) + xi:
            inside = not inside
        j = i
    return -d if inside else d


BG_TOP, BG_BOTTOM = hexrgb("#3EA8F5"), hexrgb("#1C5FB8")
WHITE, BODY_BOTTOM = hexrgb("#FFFFFF"), hexrgb("#DCE7F5")
SCREEN_A, SCREEN_B = hexrgb("#1B3158"), hexrgb("#0A1427")
PLAY_TOP, PLAY_BOTTOM = hexrgb("#5BB8FF"), hexrgb("#2A7FE0")
REC = hexrgb("#FF4A4A")
PLAY_TRI = [(468, 494), (468, 654), (600, 574)]


def layers(x, y):
    """Yield (signed distance, rgb, opacity, softness) bottom to top, in SVG units."""
    t = (y - TILE_LO) / (TILE_HI - TILE_LO)
    yield sd_round_rect(x, y, 100, 100, 924, 924, 185), lerp(BG_TOP, BG_BOTTOM, t), 1.0, 0
    # Top sheen (white, fading out by 55% of the height).
    yield sd_round_rect(x, y, 100, 100, 924, 924, 185), WHITE, 0.12 * max(0.0, 1 - t / 0.55), 0
    # Soft drop shadow under the set.
    yield sd_round_rect(x, y - 10, 222, 362, 802, 786, 76), (0, 0, 0), 0.30, 24
    # Rabbit-ear antenna.
    ears = min(
        sd_capsule(x, y, 512, 356, 386, 214, 11),
        sd_capsule(x, y, 512, 356, 650, 200, 11),
        sd_circle(x, y, 386, 214, 22),
        sd_circle(x, y, 650, 200, 22),
        sd_circle(x, y, 512, 362, 34),
    )
    yield ears, WHITE, 1.0, 0
    feet = min(
        sd_round_rect(x, y, 318, 760, 388, 826, 22),
        sd_round_rect(x, y, 636, 760, 706, 826, 22),
    )
    yield feet, BODY_BOTTOM, 1.0, 0
    yield sd_round_rect(x, y, 222, 362, 802, 786, 76), lerp(WHITE, BODY_BOTTOM, (y - 362) / 424), 1.0, 0
    diag = ((x - 262) / 500 + (y - 402) / 344) / 2
    yield sd_round_rect(x, y, 262, 402, 762, 746, 46), lerp(SCREEN_A, SCREEN_B, diag), 1.0, 0
    # Play glyph: the triangle with a 9-unit round stroke, as in the SVG.
    yield sd_polygon(x, y, PLAY_TRI) - 9, lerp(PLAY_TOP, PLAY_BOTTOM, (y - 485) / 178), 1.0, 0
    yield sd_circle(x, y, 712, 448, 17), REC, 1.0, 0


def render(size):
    """Return straight-alpha RGBA bytes for one icon size."""
    k = size * (1 - 2 * MARGIN) / (TILE_HI - TILE_LO)  # pixels per SVG unit
    out = bytearray(size * size * 4)
    for py in range(size):
        for px in range(size):
            x = (px + 0.5 - size * MARGIN) / k + TILE_LO
            y = (py + 0.5 - size * MARGIN) / k + TILE_LO
            r = g = b = a = 0.0  # premultiplied
            for d, rgb, opacity, soft in layers(x, y):
                if soft:
                    cov = min(max(0.5 - d / (2 * soft), 0.0), 1.0)
                else:
                    cov = min(max(0.5 - d * k, 0.0), 1.0)
                sa = cov * opacity
                if sa <= 0:
                    continue
                r = rgb[0] * sa + r * (1 - sa)
                g = rgb[1] * sa + g * (1 - sa)
                b = rgb[2] * sa + b * (1 - sa)
                a = sa + a * (1 - sa)
            if a <= 0:
                continue
            o = (py * size + px) * 4
            out[o] = round(r / a)
            out[o + 1] = round(g / a)
            out[o + 2] = round(b / a)
            out[o + 3] = round(a * 255)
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
