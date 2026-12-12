"""Snapshot-loss regression: real guest EGL frontend, mocked device wire."""
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


class NativeEglSnapshotLossTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("clang"), "host clang required")
    def test_context_loss_reaches_calling_thread_and_allows_cleanup(self):
        guest = Path(__file__).resolve().parents[2] / "graphics" / "guest"
        source = Path(__file__).with_name("native-egl-snapshot-loss.c")
        with tempfile.TemporaryDirectory(prefix="egl-snapshot-loss-") as out:
            binary = Path(out) / "probe"
            subprocess.run([
                "clang", "-std=c11", "-D__ANDROID__", "-D__aarch64__",
                "-DPODISH_ANDROID_WINDOW=1", "-D_POSIX_C_SOURCE=200809L",
                "-I", str(guest), "-I", str(guest / "include"), "-pthread",
                str(guest / "egl.c"), str(source), "-ldl", "-o", str(binary),
            ], check=True, timeout=60)
            result = subprocess.run([binary], capture_output=True, text=True, timeout=10)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
