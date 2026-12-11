#!/usr/bin/env python3
"""Check the actual host-window capture of the 32x32 Vulkan orientation probe."""
import argparse

from PIL import Image

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("image")
parser.add_argument("--surfacecontrol", action="store_true",
                    help="the probe's 540x320 fullscreen SurfaceControl layer")
args = parser.parse_args()
image = Image.open(args.image).convert("RGB")


def is_red(pixel):
    r, g, b = pixel
    return r > 180 and r - max(g, b) > 90


# Exclude native title-bar red controls. The direct Wayland test centers
# the 32x32 content on its 160x160 desktop; the SurfaceControl probe scales
# the same content to the 540x320 Android display.
if args.surfacecontrol:
    width, height = image.width, round(image.width * 320 / 540)
    origin_x, origin_y = 0, image.height - height
    assert origin_y >= 0
    left, right = round(width / 8), round(width * 7 / 8)
    top, bottom = origin_y, image.height
else:
    left, right = image.width // 4, 3 * image.width // 4
    top, bottom = image.height // 4, 3 * image.height // 4

red = [(x, y) for y in range(top, bottom) for x in range(left, right)
       if is_red(image.getpixel((x, y)))]
assert red, "No actual red Vulkan triangle visible"
x0, x1 = min(x for x, _ in red), max(x for x, _ in red)
y0, y1 = min(y for _, y in red), max(y for _, y in red)
assert x1 - x0 >= 16 and y1 - y0 >= 16, (x0, y0, x1, y1)
mid = (y0 + y1) / 2
assert sum(y < mid for _, y in red) > 2 * sum(y > mid for _, y in red), "Triangle is not wide at the top"

if not args.surfacecontrol:
    # Triangle spans image coordinates [4,28); infer the content rectangle
    # from its actual bounds. Sample well away from filtered/scaled edges.
    width, height = (x1 - x0 + 1) * 32 / 24, (y1 - y0 + 1) * 32 / 24
    origin_x, origin_y = x0 - width / 8, y0 - height / 8
for u, v, high in ((.0625, .0625, (2,)), (.9375, .0625, (1,)),
                   (.0625, .9375, (0, 1)), (.9375, .9375, (1, 2))):
    px = image.getpixel((round(origin_x + u * width), round(origin_y + v * height)))
    # Screen capture is display-color-managed, unlike exact PGR1 bytes.
    bright = min(px[i] for i in high)
    dark = max(px[i] for i in range(3) if i not in high)
    assert bright > 180 and bright - dark > 75, (u, v, px)
print("PASS: actual Vulkan window: red triangle wide top, blue/green top, yellow/cyan bottom")
