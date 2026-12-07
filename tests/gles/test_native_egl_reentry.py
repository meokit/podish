"""Deterministic guest EGL lock regression using mocked ANativeWindow operations."""
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


class NativeEglReentryTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("clang"), "host clang required for guest EGL concurrency probe")
    def test_native_window_wait_does_not_block_independent_swap(self):
        repo = Path(__file__).resolve().parents[2]
        guest = repo / "graphics" / "guest"
        source = Path(__file__).with_name("native-egl-reentry-lock.c")
        # Use the 64-bit Android wire ABI with portable host mocks; this
        # does not generate, install, or impersonate an Android adapter.
        with tempfile.TemporaryDirectory(prefix="podish-egl-lock-") as out:
            binary = Path(out) / "probe"
            subprocess.run([
                "clang", "-std=c11", "-D__ANDROID__", "-D__aarch64__",
                "-DPODISH_ANDROID_WINDOW=1", "-D_POSIX_C_SOURCE=200809L",
                "-I", str(guest), "-I", str(guest / "include"),
                "-pthread", str(guest / "egl.c"), str(source), "-ldl",
                "-o", str(binary),
            ], check=True, timeout=60)
            result = subprocess.run([binary], capture_output=True, text=True, timeout=15)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
