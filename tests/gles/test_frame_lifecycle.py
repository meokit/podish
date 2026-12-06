"""Synthetic parser tests, not runtime acceptance."""
import importlib.util
from pathlib import Path
from unittest import TestCase

spec = importlib.util.spec_from_file_location("frame_lifecycle", Path(__file__).with_name("run-android-frame-lifecycle.py"))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class FrameLifecycleParser(TestCase):
    def test_only_verified_consecutive_readbacks(self):
        lines = []
        ns=0
        for phase,count in module.LIMITS.items():
            for seq in range(1,count+1):
                ns += 100
                color = ",".join(map(str,module.colors(phase,seq)))
                lines.append(f"FRAME phase={phase} seq={seq} rgb={color} expected={color} ns={ns}")
        rows = module.decoded_frames("\n".join(lines))
        self.assertEqual(len(rows),121)
        self.assertTrue(all(v["consecutive"] and v["strict_monotonic"] for v in module.evaluate_frames(rows).values()))
        self.assertFalse(module.evaluate_frames(rows[1:])["1"]["consecutive"])
        self.assertFalse(module.evaluate_frames([rows[0],rows[0],*rows[2:]])["1"]["strict_monotonic"])
        self.assertEqual(module.decoded_frames("SurfaceFlinger display refresh 16666666"),[])

    def test_wrong_color_rejected(self):
        with self.assertRaises(ValueError):
            module.decoded_frames("FRAME phase=1 seq=1 rgb=0,0,0 expected=78,63,141 ns=100")
