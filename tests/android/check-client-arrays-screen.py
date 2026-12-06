"""Mechanical assertion for the synthetic GLES2 client-array fixture only."""
import sys
from PIL import Image

im = Image.open(sys.argv[1]).convert("RGB")
w, h = im.size
for x, y, expected in ((.25, .5, (255, 0, 0)),
                       (.75, .5, (0, 255, 0)),
                       (.5, .09375, (255, 255, 0)),
                       (.0185, .03125, (32, 64, 128))):
    actual = im.getpixel((int(w*x), int(h*y)))
    assert actual == expected, (x, y, actual, expected)
print("PASS: actual WebGPU canvas, client arrays red, sparse EBO green, client indices yellow")
