"""A restored graphics device must not be hidden by the dmabuf fallback."""
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


class WaylandSnapshotLossTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("clang"), "host clang required")
    def test_loss_reaches_egl_for_both_wayland_profiles(self):
        root = Path(__file__).resolve().parents[2]
        guest = root / "graphics" / "guest"
        with tempfile.TemporaryDirectory(prefix="wayland-snapshot-loss-") as out:
            binary = Path(out) / "probe"
            subprocess.run([
                "clang", "-std=c11", "-D__aarch64__", "-D__ANDROID__", "-I", str(guest), "-I", str(guest / "include"),
                str(Path(__file__).with_name("wayland-snapshot-loss.c")),
                "-pthread", "-ldl", "-o", str(binary),
            ], check=True, timeout=60)
            subprocess.run([binary], check=True, timeout=10)


if __name__ == "__main__":
    unittest.main()
