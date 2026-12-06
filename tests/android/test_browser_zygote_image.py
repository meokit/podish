"""Regression tests for restoring the stock primary Zygote init command."""
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import tarfile
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "prepare_browser_zygote_image", ROOT / "android/prepare-browser-zygote-image.py",
)
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class BrowserZygoteImageTest(unittest.TestCase):
    def test_restore_only_legacy_argument(self):
        other_lines = b"\n    class main\n    priority -20\n    user root\n"
        rc = MODULE.STOCK_COMMAND + MODULE.LAZY_OPTION + other_lines
        self.assertEqual(MODULE.restore_eager_preload(rc), MODULE.STOCK_COMMAND + other_lines)

    def test_reject_unrecognized_or_already_eager_commands(self):
        for rc in (
            MODULE.STOCK_COMMAND + b"\n",
            MODULE.STOCK_COMMAND + MODULE.LAZY_OPTION + b" --another-option\n",
            MODULE.STOCK_COMMAND + MODULE.LAZY_OPTION + MODULE.LAZY_OPTION + b"\n",
            b"# " + MODULE.STOCK_COMMAND + MODULE.LAZY_OPTION + b"\n",
        ):
            with self.subTest(rc=rc), self.assertRaises(ValueError):
                MODULE.restore_eager_preload(rc)

    def test_reject_whiteouts_along_target_path(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            index = root / "index.json"
            metadata = {"Layers": [{"IndexPath": index.name, "BlobPath": "blob.tar",
                                     "Digest": "sha256:fixture"}]}
            for path in (
                "/.wh.system",
                "/system/etc/init/.wh.hw",
                "/system/etc/init/hw/.wh.init.zygote64.rc",
                "/system/.wh..wh..opq",
            ):
                with self.subTest(path=path), self.assertRaisesRegex(ValueError, "Ambiguous"):
                    index.write_text(json.dumps([{"Path": path, "Type": 32768}]))
                    MODULE.read_effective_rc(root / "image.json", metadata)

    def test_prepare_immutable_indexed_image(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            rc = MODULE.STOCK_COMMAND + MODULE.LAZY_OPTION + b"\n    class main\n"
            base_tar = root / "base.tar"
            with tarfile.open(base_tar, "w") as archive:
                info = tarfile.TarInfo(MODULE.TARGET.lstrip("/"))
                info.size, info.mode, info.uid, info.gid = len(rc), 0o640, 123, 456
                archive.addfile(info, io.BytesIO(rc))
            base = root / "base"
            subprocess.run(
                ["python3", str(ROOT / "scripts/apple/index-tarfs.py"), str(base_tar), str(base)],
                check=True,
            )
            base_image = base / "image.json"
            metadata = json.loads(base_image.read_bytes())
            metadata["Architecture"] = "arm64"
            base_image.write_text(json.dumps(metadata))
            originals = {p.relative_to(base): p.read_bytes() for p in base.rglob("*") if p.is_file()}

            report = MODULE.prepare_image(base_image, root / "new")
            prepared = Path(report["prepared_image"])
            result = json.loads(prepared.read_bytes())
            self.assertEqual(metadata["Layers"], result["Layers"][:-1])
            self.assertEqual(hashlib.sha256(rc).hexdigest(), report["before_sha256"])
            self.assertEqual(metadata["ManifestDigest"], report["base_manifest_digest"])
            self.assertEqual(result["ManifestDigest"], report["prepared_manifest_digest"])
            self.assertEqual(result["Layers"][-1]["Digest"], report["overlay_blob_digest"])
            actual, entry, digest = MODULE.read_effective_rc(prepared, result)
            self.assertEqual(actual, MODULE.STOCK_COMMAND + b"\n    class main\n")
            self.assertEqual((entry["Mode"], entry["Uid"], entry["Gid"]), (0o640, 123, 456))
            self.assertEqual(hashlib.sha256(actual).hexdigest(), report["after_sha256"])
            self.assertEqual(report["overlay_blob_digest"], digest)
            for path, original in originals.items():
                self.assertEqual(original, (base / path).read_bytes())
            with self.assertRaises(ValueError):
                MODULE.prepare_image(base_image, root / "new")
            with self.assertRaises(ValueError):
                MODULE.prepare_image(base_image, base / "nested")


if __name__ == "__main__":
    unittest.main()
