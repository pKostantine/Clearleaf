"""Generates Clearleaf's icon set from one drawing.

A frosted-glass leaf on a green-to-teal tile. The leaf's veins are drawn as short rounded strokes,
so at a glance they read as lines of text on a page: a leaf, and a leaf of paper.

Windows icons are full-bleed (the artwork fills the frame). Small sizes use a simplified drawing
with fewer, heavier veins so they stay legible at 16 and 24 px.

Outputs: assets/Clearleaf.ico, logo.png (1024), src/Clearleaf/Assets/Clearleaf.ico
"""
import io
import math
import os
import sys

import cairocffi as cairo
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def rounded_rect(ctx, x, y, w, h, r):
    ctx.new_sub_path()
    ctx.arc(x + w - r, y + r, r, -math.pi / 2, 0)
    ctx.arc(x + w - r, y + h - r, r, 0, math.pi / 2)
    ctx.arc(x + r, y + h - r, r, math.pi / 2, math.pi)
    ctx.arc(x + r, y + r, r, math.pi, 3 * math.pi / 2)
    ctx.close_path()


def leaf_path(ctx, length, width):
    """A leaf along +x from (0,0) to (length,0): fuller near the base, finer at the tip."""
    L, W = length, width
    ctx.move_to(0, 0)
    ctx.curve_to(L * 0.18, -W * 0.62, L * 0.62, -W * 0.58, L, 0)
    ctx.curve_to(L * 0.62, W * 0.58, L * 0.18, W * 0.62, 0, 0)
    ctx.close_path()


def draw(size, simple=False):
    s = size
    surf = cairo.ImageSurface(cairo.FORMAT_ARGB32, s, s)
    ctx = cairo.Context(surf)
    ctx.set_antialias(cairo.ANTIALIAS_BEST)
    k = s / 1024.0

    # Tile: fills the frame, softly rounded.
    radius = 200 * k
    rounded_rect(ctx, 0, 0, s, s, radius)
    g = cairo.LinearGradient(0, 0, s, s)
    g.add_color_stop_rgb(0.0, 0x34 / 255, 0xD3 / 255, 0x99 / 255)
    g.add_color_stop_rgb(0.55, 0x12 / 255, 0xA4 / 255, 0x8E / 255)
    g.add_color_stop_rgb(1.0, 0x0A / 255, 0x6E / 255, 0x8A / 255)
    ctx.set_source(g)
    ctx.fill_preserve()
    # A gentle sheen across the top makes the tile read as glass.
    sheen = cairo.RadialGradient(s * 0.3, -s * 0.15, 0, s * 0.3, -s * 0.15, s * 1.05)
    sheen.add_color_stop_rgba(0, 1, 1, 1, 0.30)
    sheen.add_color_stop_rgba(0.6, 1, 1, 1, 0.06)
    sheen.add_color_stop_rgba(1, 1, 1, 1, 0.0)
    ctx.set_source(sheen)
    ctx.fill()

    # Leaf, from lower-left to upper-right.
    cx, cy = 238 * k, 790 * k
    angle = -math.pi / 4
    length = 790 * k
    width = 470 * k

    ctx.save()
    ctx.translate(cx, cy)
    ctx.rotate(angle)

    # Shadow under the leaf.
    if not simple:
        for i, a in enumerate((0.10, 0.07, 0.05)):
            ctx.save()
            ctx.translate(14 * k * (i + 1), 16 * k * (i + 1))
            leaf_path(ctx, length, width)
            ctx.set_source_rgba(0.02, 0.25, 0.28, a)
            ctx.fill()
            ctx.restore()

    # Frosted body.
    leaf_path(ctx, length, width)
    body = cairo.LinearGradient(0, -width / 2, 0, width / 2)
    body.add_color_stop_rgba(0, 1, 1, 1, 0.98)
    body.add_color_stop_rgba(1, 0.90, 0.98, 0.96, 0.92)
    ctx.set_source(body)
    ctx.fill_preserve()
    ctx.set_line_width(max(1.0, 6 * k))
    ctx.set_source_rgba(1, 1, 1, 0.9)
    ctx.stroke()

    ink = (0x0E / 255, 0x8C / 255, 0x7E / 255)

    # Midrib, running out past the base as the stem.
    ctx.set_line_cap(cairo.LINE_CAP_ROUND)
    rib_w = (34 if simple else 20) * k
    ctx.set_line_width(max(1.2, rib_w))
    ctx.set_source_rgba(*ink, 0.95)
    ctx.move_to(-70 * k, 34 * k)
    ctx.curve_to(-30 * k, 10 * k, 40 * k, 0, 120 * k, 0)
    ctx.line_to(length * 0.86, 0)
    ctx.stroke()

    # Veins as lines of text: parallel, leaning toward the tip, shorter near the ends.
    veins = [(0.30, 0.78), (0.48, 0.70), (0.66, 0.52)] if simple else \
            [(0.22, 0.74), (0.36, 0.82), (0.50, 0.74), (0.64, 0.58), (0.77, 0.38)]
    vw = (30 if simple else 17) * k
    ctx.set_line_width(max(1.0, vw))
    for side in (-1, 1):
        for t, frac in veins:
            x0 = length * t
            half = width * 0.5 * (1 - abs(2 * t - 0.82) ** 1.6) * 0.95
            reach = max(0.0, half - 34 * k) * frac
            ctx.move_to(x0 + 14 * k, side * 22 * k)
            ctx.line_to(x0 + 14 * k + reach * 0.62, side * (22 * k + reach))
            ctx.set_source_rgba(*ink, 0.55 if not simple else 0.7)
            ctx.stroke()
    ctx.restore()

    # Specular highlight on the upper edge of the leaf.
    if not simple:
        ctx.save()
        ctx.translate(cx, cy)
        ctx.rotate(angle)
        leaf_path(ctx, length, width)
        ctx.clip()
        ctx.move_to(length * 0.12, -width * 0.30)
        ctx.curve_to(length * 0.30, -width * 0.42, length * 0.56, -width * 0.40, length * 0.82, -width * 0.14)
        ctx.set_line_width(12 * k)
        ctx.set_line_cap(cairo.LINE_CAP_ROUND)
        ctx.set_source_rgba(1, 1, 1, 0.85)
        ctx.stroke()
        ctx.restore()

    buf = io.BytesIO()
    surf.write_to_png(buf)
    buf.seek(0)
    return Image.open(buf).convert("RGBA")


def main():
    big = draw(1024)
    big.save(os.path.join(ROOT, "logo.png"))
    frames = []
    for sz in (256, 128, 96, 64, 48, 40, 32, 24, 20, 16):
        if sz <= 32:
            img = draw(sz * 4, simple=True).resize((sz, sz), Image.LANCZOS)
        else:
            img = draw(sz * 2).resize((sz, sz), Image.LANCZOS)
        frames.append(img)
    for out in (os.path.join(ROOT, "assets", "Clearleaf.ico"), os.path.join(ROOT, "src", "Clearleaf", "Assets", "Clearleaf.ico")):
        os.makedirs(os.path.dirname(out), exist_ok=True)
        frames[0].save(out, format="ICO", sizes=[(f.width, f.height) for f in frames], append_images=frames[1:])
    # Preview sheet for review.
    if len(sys.argv) > 1:
        sheet = Image.new("RGBA", (1024 + 40 + 256 + 20 + 128 + 20 + 64 + 20 + 32 + 20 + 16 + 40, 1064), (236, 236, 238, 255))
        x = 20
        sheet.paste(big, (x, 20), big); x += 1044
        for f in frames:
            if f.width in (256, 128, 64, 32, 16):
                sheet.paste(f, (x, 532 - f.height // 2), f); x += f.width + 20
        sheet.save(sys.argv[1])


if __name__ == "__main__":
    main()
