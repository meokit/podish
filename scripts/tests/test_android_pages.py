"""Android Pages artifact projection and staging tests (no credentials/network)."""
import gzip
import hashlib
import importlib.util
import os
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch

SCRIPTS = Path(__file__).resolve().parents[2] / "Podish.Browser/scripts"
sys.path.insert(0, str(SCRIPTS))
import android_pages
import deploy_pages


class AndroidPagesTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.release = self.root / "release"
        self.store = self.release / "browser"
        self.store.mkdir(parents=True)
        (self.release / "manifest.json").write_text('{"schemaVersion":1}')
        self.blob = b"a test image"
        self.index = b'{"test": "index"}'
        (self.store / "old.tar").write_bytes(self.blob)
        (self.store / "old.json").write_bytes(self.index)
        self.write_image()
        self.publish = self.root / "publish"
        self.publish.mkdir()
        (self.publish / "index.html").write_text("<html><head></head></html>")
        (self.publish / "_framework").mkdir()
        (self.publish / "_framework/dotnet.js").write_text("export const dotnet = {};")
        (self.publish / "podish-worker.mjs").write_text("import {dotnet} from './_framework/dotnet.js';")
        (self.publish / "android").mkdir()
        (self.publish / "android/stale.tar").write_bytes(b"not part of release")

    def tearDown(self):
        self.temp.cleanup()

    def write_image(self, *, blob_path="old.tar", digest=None):
        (self.store / "image.json").write_text(json.dumps({
            "Architecture": "arm64",
            "Layers": [{
                "BlobPath": blob_path, "IndexPath": "old.json",
                "Digest": "sha256:" + (digest or hashlib.sha256(self.blob).hexdigest()),
                "Size": len(self.blob),
            }],
        }))

    def test_content_addressed_urls_and_sidecar(self):
        manifest, sidecar, objects = android_pages.prepare_image(self.store)
        layer = json.loads(manifest)["Layers"][0]
        blob_key = f"blobs/{hashlib.sha256(self.blob).hexdigest()}.tar"
        index_key = f"indexes/{hashlib.sha256(self.index).hexdigest()}.index.json"
        self.assertEqual(layer["BlobPath"], blob_key)
        self.assertEqual(layer["IndexPath"], index_key)
        self.assertEqual(set(objects), {blob_key, index_key})
        cache = json.loads(sidecar)
        self.assertEqual(cache["image"]["sha256"], hashlib.sha256(manifest).hexdigest())
        self.assertEqual(cache["layers"][0]["blob"]["blocks"], [hashlib.sha256(self.blob).hexdigest()])
        self.assertEqual(cache["layers"][0]["index"]["path"], index_key)

    def test_stage_static_metadata_only_and_local_bundle_includes_objects(self):
        manifest, sidecar, objects = android_pages.prepare_image(self.store, pack_store=self.root)
        pack = json.loads(sidecar)["layers"][0]["blob"]["pack"]
        pack_path, record = objects[pack["path"]]
        self.assertEqual(pack_path, self.root / pack["path"])
        self.assertEqual(record["sha256"], hashlib.sha256(pack_path.read_bytes()).hexdigest())
        self.assertEqual(gzip.decompress(pack_path.read_bytes()), self.blob)
        self.assertFalse((self.store / "packs").exists())
        stage = self.root / "stage"
        deploy_pages.stage_static_assets(self.publish, stage, android=True)
        android_pages.stage_entry(stage, manifest, sidecar)
        self.assertIn('name="podish-product" content="android"', (stage / "index.html").read_text())
        self.assertFalse((stage / "android/stale.tar").exists())
        self.assertEqual((stage / "android/image.json").read_bytes(), manifest)
        self.assertIn("Cross-Origin-Opener-Policy: same-origin", (stage / "_headers").read_text())
        self.assertIn("/android/image.json", (stage / "_headers").read_text())
        for relative in objects:
            self.assertFalse((stage / "android" / relative).exists())
        bundle = self.root / "bundle"
        android_pages.create_local_bundle(bundle, stage, objects, self.release)
        for relative, (source, _) in objects.items():
            self.assertEqual((bundle / "wwwroot/android" / relative).read_bytes(), source.read_bytes())
        self.assertTrue((bundle / "serve.py").is_file())
        for line in (bundle / "sha256.txt").read_text().splitlines():
            digest, relative = line.split("  ", 1)
            self.assertEqual(hashlib.sha256((bundle / relative).read_bytes()).hexdigest(), digest)
        with self.assertRaises(FileExistsError):
            android_pages.create_local_bundle(bundle, stage, objects, self.release)

    def test_wrong_digest_rejected(self):
        self.write_image(digest="0" * 64)
        with self.assertRaisesRegex(ValueError, "digest/size"):
            android_pages.prepare_image(self.store)

    def test_escaping_path_rejected(self):
        self.write_image(blob_path="../outside.tar")
        with self.assertRaises(ValueError):
            android_pages.prepare_image(self.store)

    def test_pages_asset_limit(self):
        stage = self.root / "stage"
        stage.mkdir()
        with (stage / "large.wasm").open("wb") as fd:
            fd.truncate(android_pages.PAGE_ASSET_LIMIT + 1)
        with self.assertRaisesRegex(ValueError, "Pages asset exceeds"):
            android_pages.validate_asset_sizes(stage)

    @unittest.skipUnless(importlib.util.find_spec("boto3"), "optional S3 deployment client unavailable")
    def test_immutable_s3_upload_and_verification(self):
        from botocore.exceptions import ClientError
        _, sidecar, objects = android_pages.prepare_image(self.store, pack_store=self.root)
        pack_path = json.loads(sidecar)["layers"][0]["blob"]["pack"]["path"]
        stored = {}
        client = Mock()

        def head(Bucket, Key):
            if Key not in stored:
                raise ClientError({"Error": {"Code": "404"}}, "HeadObject")
            return stored[Key]

        def upload(path, bucket, key, ExtraArgs, Config):
            self.assertEqual(bucket, "andish")
            self.assertEqual(Config.multipart_threshold, 64 * 1024 ** 2)
            self.assertEqual(Config.multipart_chunksize, 32 * 1024 ** 2)
            if key.endswith(".gzpack"):
                self.assertEqual(ExtraArgs["ContentType"], "application/octet-stream")
                self.assertIn("no-transform", ExtraArgs["CacheControl"])
                self.assertNotIn("ContentEncoding", ExtraArgs)
            stored[key] = {"ContentLength": Path(path).stat().st_size, "Metadata": ExtraArgs["Metadata"]}

        client.head_object.side_effect = head
        client.upload_file.side_effect = upload
        with patch.dict(os.environ, {"CLOUDFLARE_ACCOUNT_ID": "a" * 32,
                                     "AWS_ACCESS_KEY_ID": "fake", "AWS_SECRET_ACCESS_KEY": "fake"}), \
                patch("boto3.client", return_value=client):
            kwargs = dict(bucket="andish", prefix="andish/android", objects=objects, skip_existing=True)
            android_pages.upload_objects(**kwargs)
            self.assertEqual(client.upload_file.call_count, 3)
            android_pages.upload_objects(**kwargs, verify_only=True)
            self.assertEqual(client.upload_file.call_count, 3)
            del stored[f"andish/android/{pack_path}"]
            with self.assertRaisesRegex(ValueError, r"Missing Android image object: .+\.gzpack"):
                android_pages.upload_objects(**kwargs, verify_only=True)
            next(iter(stored.values()))["Metadata"]["sha256"] = "bad"
            with self.assertRaisesRegex(ValueError, "different size/digest"):
                android_pages.upload_objects(**kwargs)
            self.assertEqual(client.upload_file.call_count, 3)
            stored.clear()
            with self.assertRaisesRegex(ValueError, "Missing Android image object"):
                android_pages.upload_objects(**kwargs, verify_only=True)

    def test_legacy_wrangler_configuration_unchanged(self):
        deploy_pages.write_wrangler_config(cloudflare_dir=self.root, project_name="podish",
            bucket_name="podish", compatibility_date="2026-04-14", rootfs_prefix="rootfs")
        config = json.loads((self.root / "wrangler.jsonc").read_text())
        self.assertEqual(config["vars"], {"ROOTFS_PREFIX": "rootfs"})
        deploy_pages.write_wrangler_config(cloudflare_dir=self.root, project_name="andish",
            bucket_name="andish", compatibility_date="2026-04-14", rootfs_prefix="rootfs",
            android_prefix="andish/android")
        config = json.loads((self.root / "wrangler.jsonc").read_text())
        self.assertEqual(config["vars"]["ANDROID_IMAGE_PREFIX"], "andish/android")
        self.assertEqual(config["compatibility_date"], "2026-04-14")


if __name__ == "__main__":
    unittest.main()
