"""Browser game and Android probe geometry from the canonical device contract."""
import json
from pathlib import Path

_POLICY = json.loads((Path(__file__).resolve().parents[3] / "spec/android/device-v1.json").read_text())
_GEOMETRY = _POLICY["browser"]["orientations"][_POLICY["defaults"]["orientation"]]
BROWSER_WIDTH, BROWSER_HEIGHT = _GEOMETRY["width"], _GEOMETRY["height"]
BROWSER_SIZE = (BROWSER_WIDTH, BROWSER_HEIGHT)
BROWSER_WM_SIZE = f"{BROWSER_WIDTH}x{BROWSER_HEIGHT}"


def browser_guest_geometry(script):
    """Adapt a shared fixed-size Native fixture only in its Browser copy."""
    return (script.replace("Physical size: 540x320", f"Physical size: {BROWSER_WM_SIZE}")
            .replace('[ "$x" -lt 540 ]', f'[ "$x" -lt {BROWSER_WIDTH} ]')
            .replace('[ "$y" -lt 320 ]', f'[ "$y" -lt {BROWSER_HEIGHT} ]'))
