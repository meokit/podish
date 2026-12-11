"""Production deployment gates, with simulated HTTPS/Cloudflare responses."""
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "Podish.Browser/scripts"))
import check_andish_deployment
import ensure_andish_domain


class DeploymentSmokeTest(unittest.TestCase):
    def test_http_transport_preserves_range_and_bounds_download(self):
        class Handler(BaseHTTPRequestHandler):
            def do_HEAD(self):
                self.send_response(200)
                self.send_header("Content-Length", "1048576")
                self.end_headers()

            def do_GET(self):
                if self.headers.get("Range") == "bytes=4-7":
                    self.send_response(206)
                    self.send_header("Content-Range", "bytes 4-7/1048576")
                    self.send_header("Content-Length", "4")
                    self.end_headers()
                    self.wfile.write(b"data")
                else:
                    self.send_response(200)
                    self.send_header("Content-Length", "1048576")
                    self.end_headers()

            def log_message(self, *_):
                pass

        with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                url = f"http://127.0.0.1:{server.server_port}/blob"
                with patch.dict(os.environ, {"NO_PROXY": "127.0.0.1", "no_proxy": "127.0.0.1"}):
                    status, headers, body = check_andish_deployment.response(url, method="HEAD")
                    self.assertEqual((status, headers["Content-Length"], body), (200, "1048576", b""))
                    status, headers, body = check_andish_deployment.response(
                        url, headers={"Range": "bytes=4-7"}, max_bytes=4)
                    self.assertEqual((status, headers["Content-Range"], body), (206, "bytes 4-7/1048576", b"data"))
                    with self.assertRaisesRegex(OSError, "curl GET"):
                        check_andish_deployment.response(url, max_bytes=4)
            finally:
                server.shutdown()
                thread.join()

    def test_release_smoke_binds_exact_range_and_manifest(self):
        with tempfile.TemporaryDirectory() as scratch:
            directory = Path(scratch)
            blob = b"verified tar fixture"
            index = b"index"
            (directory / "blob.tar").write_bytes(blob)
            (directory / "index.json").write_bytes(index)
            (directory / "image.json").write_text(json.dumps({
                "Architecture": "arm64", "Layers": [{
                    "BlobPath": "blob.tar", "IndexPath": "index.json",
                    "Digest": "sha256:" + hashlib.sha256(blob).hexdigest(), "Size": len(blob)}]}))
            from android_pages import prepare_image
            manifest, sidecar, _ = prepare_image(directory)
            layer = json.loads(manifest)["Layers"][0]
            origin = "https://andish.meokit.com"
            def serve(url, *, method="GET", headers=None, max_bytes=None):
                suffix = url.removeprefix(origin)
                if suffix == "/":
                    return 200, {"Cross-Origin-Opener-Policy": "same-origin",
                                 "Cross-Origin-Embedder-Policy": "require-corp"}, b'<meta name="podish-product" content="android">'
                if suffix == "/android/image.json":
                    return 200, {}, manifest
                if suffix == "/android/image-cache.json":
                    return 200, {}, sidecar
                if suffix == "/android/" + layer["IndexPath"]:
                    return 200, {}, index
                if suffix == "/android/" + layer["BlobPath"] and method == "HEAD":
                    return 200, {"Content-Length": str(len(blob))}, b""
                if suffix == "/android/" + layer["BlobPath"] and method == "GET":
                    self.assertEqual(headers, {"Range": f"bytes=0-{len(blob)-1}"})
                    self.assertEqual(max_bytes, len(blob))
                    return 206, {"Content-Range": f"bytes 0-{len(blob)-1}/{len(blob)}"}, blob
                self.fail(f"Unexpected request: {url}")
            with patch.object(check_andish_deployment, "response", side_effect=serve), patch("builtins.print"):
                check_andish_deployment.check(origin, manifest)
                with self.assertRaisesRegex(ValueError, "Image differs"):
                    check_andish_deployment.check(origin, b"wrong manifest")

    def test_domain_attachment_is_idempotent(self):
        with patch.object(sys, "argv", ["ensure_andish_domain.py"]), patch("builtins.print"), \
                patch.object(ensure_andish_domain, "request", side_effect=[
                    {"production_branch": "main"}, {"status": "active"}]) as call:
            ensure_andish_domain.main()
            self.assertEqual(call.call_count, 2)
            self.assertTrue(all(len(args.args) == 1 for args in call.call_args_list))

    def test_existing_wrong_production_branch_is_not_mutated(self):
        with patch.object(sys, "argv", ["ensure_andish_domain.py"]), \
                patch.object(ensure_andish_domain, "request", return_value={"production_branch": "dev"}) as call:
            with self.assertRaisesRegex(SystemExit, "refusing to change"):
                ensure_andish_domain.main()
            self.assertEqual(call.call_count, 1)


if __name__ == "__main__":
    unittest.main()
