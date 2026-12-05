"""Packaging-only test: no Android boot and no built framework claimed."""
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import tarfile
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("append_framework_overlay", ROOT / "android/append-framework-overlay.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def write_tar(path, entries):
    with tarfile.open(path, "w") as archive:
        for name, data in entries.items():
            entry = tarfile.TarInfo(name)
            entry.size = len(data)
            entry.mode = 0o644
            archive.addfile(entry, io.BytesIO(data))


class FrameworkOverlayTest(unittest.TestCase):
    def test_append_preserves_base_and_indexes_whiteouts(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_tar = root / "base.tar"
            write_tar(base_tar, {"system/framework/services.jar": b"stock",
                                 "system/framework/oat/arm64/services.odex": b"stock-odex"})
            base = root / "base"
            subprocess.run(["python3", str(ROOT / "scripts/apple/index-tarfs.py"),
                            str(base_tar), str(base)], check=True)
            meta = base / "image.json"
            metadata = json.loads(meta.read_text())
            metadata["Architecture"] = "arm64"
            meta.write_text(json.dumps(metadata))
            originals = {p.relative_to(base): p.read_bytes()
                         for p in base.rglob("*") if p.is_file()}
            overlay = root / "overlay.tar"
            write_tar(overlay, {"system/framework/services.jar": b"test payload, not a framework",
                                "system/framework/oat/arm64/.wh.services.odex": b""})
            original_overlay = overlay.read_bytes()

            new = root / "new"
            MODULE.append_overlay(meta, overlay, new)
            result = json.loads((new / "image.json").read_text())
            self.assertEqual(result["Layers"][:-1], metadata["Layers"])
            self.assertEqual(result["Architecture"], "arm64")
            self.assertNotEqual(result["ManifestDigest"], metadata["ManifestDigest"])
            layer = result["Layers"][-1]
            paths = {entry["Path"] for entry in json.loads((new / layer["IndexPath"]).read_text())}
            self.assertIn("/system/framework/services.jar", paths)
            self.assertIn("/system/framework/oat/arm64/.wh.services.odex", paths)
            self.assertEqual((new / layer["BlobPath"]).read_bytes(), original_overlay)
            for rel, original in originals.items():
                self.assertEqual((base / rel).read_bytes(), original)
            self.assertEqual(overlay.read_bytes(), original_overlay)
            with self.assertRaises(ValueError):
                MODULE.append_overlay(meta, overlay, new)
            with self.assertRaises(ValueError):
                MODULE.append_overlay(meta, overlay, base / "nested")


if __name__ == "__main__":
    unittest.main()
