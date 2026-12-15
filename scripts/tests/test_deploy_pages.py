"""Deployment guard: Release-only publish trees and no development entry points."""
import importlib.util
import hashlib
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

    def test_silk_db_release_check_and_worker_asset(self):
        module = self.publish / "podish-silk-db.wasm"
        module.write_bytes(b"\0asmRunTunnelPump")
        with self.assertRaises(SystemExit):
            MODULE.validate_publish_dir(self.publish)
        sidecar = module.with_suffix(".wasm.br")
        sidecar.write_bytes(b"compressed")
        self.assertFalse(MODULE.should_skip_publish_path(module, Path(module.name)))
        self.assertTrue(MODULE.should_skip_publish_path(sidecar, Path(sidecar.name)))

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

    def test_stage_binds_worker_to_fingerprinted_loader(self):
        loader = self.publish / "_framework/dotnet.js"
        worker = self.publish / "podish-worker.mjs"
        original_worker = "import {dotnet} from './_framework/dotnet.js';"
        worker.write_text(original_worker)
        stage = Path(self.temp.name) / "staging"
        for payload in (b"first boot manifest", b"second boot manifest"):
            with self.subTest(payload=payload):
                loader.write_bytes(payload)
                MODULE.stage_static_assets(self.publish, stage)
                name = f"dotnet.loader.{hashlib.sha256(payload).hexdigest()}.js"
                self.assertEqual((stage / "_framework" / name).read_bytes(), payload)
                self.assertEqual((stage / "_framework/dotnet.js").read_bytes(), payload)
                self.assertIn(f"./_framework/{name}", (stage / worker.name).read_text())
                self.assertEqual(worker.read_text(), original_worker)
                self.assertEqual(list((stage / "_framework").glob("dotnet.loader.*.js")),
                                 [stage / "_framework" / name])
                self.assertIn("/_framework/dotnet.loader.*.js\n  Cache-Control: public, max-age=31536000, immutable",
                              (stage / "_headers").read_text())

    def test_stage_rejects_missing_or_changed_loader_import(self):
        stage = Path(self.temp.name) / "staging"
        with self.assertRaisesRegex(ValueError, "missing dotnet.js"):
            MODULE.stage_static_assets(self.publish, stage)
        (self.publish / "_framework/dotnet.js").write_text("loader")
        (self.publish / "podish-worker.mjs").write_text("import './other.js';")
        with self.assertRaisesRegex(ValueError, "Expected exactly one"):
            MODULE.stage_static_assets(self.publish, stage)


if __name__ == "__main__":
    unittest.main()
