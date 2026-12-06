"""Packaging-only test: no Android boot and no built framework claimed."""
import importlib.util
import hashlib
import io
import json
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import unittest
import zipfile
import sys
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("append_framework_overlay", ROOT / "android/append-framework-overlay.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)
sys.path.insert(0, str(ROOT / "tests/android/games"))
from native_launch import append_native_framework, prepare, validate_framework_overlay


def write_tar(path, entries):
    with tarfile.open(path, "w") as archive:
        for name, data in entries.items():
            entry = tarfile.TarInfo(name)
            entry.size = len(data)
            entry.mode = 0o644
            archive.addfile(entry, io.BytesIO(data))


class FrameworkOverlayTest(unittest.TestCase):
    def test_native_legacy_import_and_source_overlay_validation(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            state = root / "state"
            image = state / ".fiberpod/oci/images/localhost_podish-redroid13_stock"
            base_tar = root / "base.tar"
            write_tar(base_tar, {"system/framework/services.jar": b"stock",
                                 "system/framework/oat/arm64/services.odex": b"stock-odex"})
            subprocess.run(["python3", str(ROOT / "scripts/apple/index-tarfs.py"),
                            str(base_tar), str(image)], check=True)
            metadata = json.loads((image/"image.json").read_text())
            metadata["Architecture"] = None
            metadata["ImageReference"] = "localhost/podish-redroid13:stock"
            (image/"image.json").write_text(json.dumps(metadata))
            jar = io.BytesIO()
            with zipfile.ZipFile(jar, "w") as z:
                z.writestr("classes.dex", b"dex\nsynthetic packaging fixture only")
            entries = {"system/framework/services.jar": jar.getvalue(),
                       **{f"system/framework/oat/arm64/.wh.services.{ext}": b""
                          for ext in ("art", "odex", "vdex")},
                       "system/framework/.wh.services.jar.prof": b"",
                       "system/framework/.wh.services.jar.bprof": b""}
            overlay = root / "framework-overlay.tar"
            write_tar(overlay, entries)
            sha = hashlib.sha256(overlay.read_bytes()).hexdigest()
            validate_framework_overlay(overlay, sha)
            with self.assertRaises(ValueError):
                validate_framework_overlay(overlay, "0"*64)
            with self.assertRaises(ValueError):
                MODULE.append_overlay(image/"image.json", overlay, root/"browser")
            append_native_framework(state, overlay)
            result = json.loads((image/"image.json").read_text())
            self.assertIsNone(result["Architecture"])
            self.assertEqual(result["Layers"][:-1], metadata["Layers"])
            self.assertTrue(all((image/layer["BlobPath"]).is_file()
                                for layer in result["Layers"]))
            self.assertEqual(hashlib.sha256(overlay.read_bytes()).hexdigest(), sha)
            self.assertEqual(json.loads((state/"stock-framework-base/image.json").read_text()), metadata)
            # Native fixture preparation must not resurrect the ODEX via its
            # legacy bind mount. Model the APFS clone using ordinary copies
            # for this tiny synthetic test, including on non-macOS CI.
            fixture = root/"fixture"
            fixture_image = fixture/"android-state/.fiberpod/oci/images/localhost_podish-redroid13_stock"
            shutil.copytree(state/"stock-framework-base", fixture_image)
            trial = fixture/"android-trial"
            (trial/"services").mkdir(parents=True)
            for name in ("init", "init.rc", "boringssl.rc", "fuse-connections"):
                (trial/name).write_bytes(b"synthetic")
            (trial/"services/services.odex").write_bytes(b"old")
            (trial/"services/volumes.txt").write_text("services.odex:/system/framework/oat/arm64/services.odex:ro\n")
            real_run = subprocess.run
            def clone_or_run(args, **kwargs):
                if args[:2] == ["cp", "-cR"]:
                    src, dst = map(Path, args[2:])
                    shutil.copytree(src, dst) if src.is_dir() else shutil.copyfile(src, dst)
                else:
                    return real_run(args, **kwargs)
            with patch("native_launch.subprocess.run", side_effect=clone_or_run):
                _, _, volumes = prepare(fixture, root/"trial", root/"probe.apk", "",
                                        framework_overlay=overlay)
            self.assertFalse(any("services.odex:" in item for item in volumes))
            self.assertEqual((trial/"services/services.odex").read_bytes(), b"old")
            self.assertEqual(json.loads((fixture_image/"image.json").read_text()), metadata)
            write_tar(overlay, {"system/framework/services.jar": jar.getvalue()})
            with self.assertRaises(ValueError):
                validate_framework_overlay(overlay, hashlib.sha256(overlay.read_bytes()).hexdigest())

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
