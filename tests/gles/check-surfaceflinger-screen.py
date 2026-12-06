"""Test-only host screenshot assertion, never part of GPU presentation."""
import sys
from PIL import Image

image = Image.open(sys.argv[1]).convert("RGB")
# The window includes a small host title bar. Sample well inside each
# quadrant; actual macOS window capture is display-color-managed.
# SurfaceFlingerProbe draws a blue GL scissor at (0,0), the lower-left
# of its actual EGL window. The composed display must keep it lower-left.
assert image.width >= 540 and image.height >= 320, image.size
for y in (.23, .38, .68, .83):
    for x in (.18, .33, .67, .82):
        r, g, b = pixel = image.getpixel((int(image.width * x), int(image.height * y)))
        if x < .5 and y > .5:
            assert b > 180 and b > r + 80 and b > g + 80, (x, y, pixel)
        else:
            assert g > 180 and g > r + 70 and g > b + 70, (x, y, pixel)
print("PASS: actual SurfaceFlinger/HWC/host screenshot, blue bottom-left and green other quadrants")
