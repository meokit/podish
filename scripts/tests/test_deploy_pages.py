"""Deployment guard: Release-only publish trees and no development entry points."""
import importlib.util
from pathlib import Path
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "deploy_pages", ROOT / "Podish.Browser/scripts/deploy_pages.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class DeployPublishGuardTest(unittest.TestCase):
    def setUp(self):
        (ROOT / "artifacts/tmp").mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=ROOT / "artifacts/tmp")
        self.publish = Path(self.temp.name) / "wwwroot"
        (self.publish / "_framework").mkdir(parents=True)
        (self.publish / "_framework" / "app.wasm").write_bytes(b"\0asm\x01\0\0\0")

    def tearDown(self):
        self.temp.cleanup()

    def test_release_tree_is_accepted(self):
        MODULE.validate_publish_dir(self.publish)

    def test_qualification_symbol_is_rejected(self):
        (self.publish / "_framework" / "leak.wasm").write_bytes(b"\0asmRunTunnelPump")
        with self.assertRaises(SystemExit) as stopped:
            MODULE.validate_publish_dir(self.publish)
        self.assertIn("Refusing to deploy", str(stopped.exception))
        self.assertIn("qualification", str(stopped.exception))

    def test_forbidden_development_file_is_rejected(self):
        (self.publish / "release-dns-gate.py").write_text("# probe\n")
        with self.assertRaises(SystemExit) as stopped:
            MODULE.validate_publish_dir(self.publish)
        self.assertIn("development-only files", str(stopped.exception))
        self.assertIn("release-dns-gate.py", str(stopped.exception))

    def test_control_probe_binary_is_rejected(self):
        (self.publish / "Podish.ControlProbe").write_text("binary")
        with self.assertRaises(SystemExit):
            MODULE.validate_publish_dir(self.publish)


if __name__ == "__main__":
    unittest.main()
