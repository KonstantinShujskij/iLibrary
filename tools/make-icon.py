"""Draws the app icon (open book on a gradient tile) into src/Books/Assets.

Usage: python tools/make-icon.py   (needs Pillow)
"""
from pathlib import Path

from PIL import Image, ImageDraw

S = 1024  # drawing size; downscaled for smooth edges
ASSETS = Path(__file__).resolve().parent.parent / "src" / "Books" / "Assets"


def lerp(a, b, t):
    return tuple(round(x + (y - x) * t) for x, y in zip(a, b))


def gradient_tile():
    top_left, bottom_right = (79, 70, 229), (139, 92, 246)
    tile = Image.new("RGBA", (S, S))
    px = tile.load()
    for y in range(S):
        for x in range(S):
            px[x, y] = lerp(top_left, bottom_right, (x + y) / (2 * S)) + (255,)
    mask = Image.new("L", (S, S), 0)
    margin = round(S * 0.06)
    ImageDraw.Draw(mask).rounded_rectangle((margin, margin, S - margin, S - margin), radius=round(S * 0.22), fill=255)
    tile.putalpha(mask)
    return tile


def curve(x0, x1, y, sag, steps=48):
    """Points along a page edge that dips towards the spine."""
    pts = []
    for i in range(steps + 1):
        t = i / steps
        x = x0 + (x1 - x0) * t
        pts.append((x, y + sag * t * t))
    return pts


def page(draw, outer_x, spine_x, top, bottom, sag, fill):
    top_edge = curve(outer_x, spine_x, top, sag)
    bottom_edge = curve(outer_x, spine_x, bottom, sag * 0.6)
    draw.polygon(top_edge + bottom_edge[::-1], fill=fill)


def book(img):
    layer = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    spine = S / 2
    # Cover peeking out under the pages
    page(d, 176, spine, 330, 778, 40, (255, 255, 255, 90))
    page(d, S - 176, spine, 330, 778, 40, (255, 255, 255, 90))
    # Pages
    page(d, 206, spine - 8, 300, 742, 44, (255, 255, 255, 255))
    page(d, S - 206, spine + 8, 300, 742, 44, (246, 244, 255, 255))
    # Text lines
    for i in range(5):
        y = 392 + i * 64
        for x0, x1 in ((262, spine - 64), (S - 262, spine + 64)):
            pts = curve(x0, x1, y, 34)
            d.line(pts, fill=(124, 108, 240, 150), width=18, joint="curve")
    # Spine
    d.line([(spine, 330), (spine, 790)], fill=(91, 78, 214, 255), width=10)
    img.alpha_composite(layer)


def main():
    ASSETS.mkdir(parents=True, exist_ok=True)
    img = gradient_tile()
    book(img)
    sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
    img.resize((256, 256), Image.LANCZOS).save(ASSETS / "AppIcon.ico", sizes=[(s, s) for s in sizes])
    img.resize((64, 64), Image.LANCZOS).save(ASSETS / "AppIcon.png")
    img.resize((256, 256), Image.LANCZOS).save(ASSETS / "AppIcon-256.png")
    print("Icons written to", ASSETS)


if __name__ == "__main__":
    main()
