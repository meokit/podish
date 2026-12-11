"""New strict live Tailnet APIs must remain qualification-only."""
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
CHECKER = ROOT / "Podish.Browser/scripts/check_release_exports.py"


class LiveRelayReleaseGate(unittest.TestCase):
    def test_live_relay_export_rejected(self):
        with tempfile.TemporaryDirectory() as path:
            root = Path(path)
            framework = root / "_framework"
            framework.mkdir()
            (framework / "unsafe.wasm").write_bytes(b"\0asm\x01\0\0\0PrepareLiveTailnetDataPlane")
            result = subprocess.run([sys.executable, str(CHECKER), str(root)], capture_output=True, text=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("PrepareLiveTailnetDataPlane", result.stderr)

    def test_control_followup_is_not_a_data_plane_export(self):
        with tempfile.TemporaryDirectory() as path:
            root = Path(path)
            framework = root / "_framework"
            framework.mkdir()
            (framework / "login.wasm").write_bytes(b"\0asm\x01\0\0\0ContinueControlAuthorization")
            result = subprocess.run([sys.executable, str(CHECKER), str(root)], capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stderr)


if __name__ == "__main__":
    unittest.main()
