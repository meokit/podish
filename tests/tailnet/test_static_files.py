"""Negative cases for the shared static-file handler, over real HTTP.

Each harness serves declared trees plus the publish directory. Traversal,
absolute paths and symlinks that leave a tree must be refused by the handler
that actually answers the request, not only by the resolver helper.
"""
import functools
from http.server import ThreadingHTTPServer
import importlib.util
from pathlib import Path
import sys
import tempfile
from threading import Thread
import unittest
from urllib.error import HTTPError
from urllib.parse import quote
from urllib.request import Request, urlopen

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tests/tailnet"))
sys.path.insert(0, str(ROOT / "scripts"))

from serve_browserwasm import CoopCoepHandler  # noqa: E402
from static_files import StaticRoutes, UnsafePathError  # noqa: E402

SCRATCH = ROOT / "artifacts/tmp"


def load(name, relative):
    spec = importlib.util.spec_from_file_location(name, ROOT / relative)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


HARNESSES = {
    "chrome-webview-exit-node": load(
        "chrome_webview_exit_node", "tests/tailnet/chrome-webview-exit-node.py"),
    "chrome-tailnet-guest": load(
        "chrome_tailnet_guest", "tests/tailnet/chrome-tailnet-guest.py"),
    "chrome-exit-node": load(
        "chrome_exit_node", "tests/tailnet/chrome-exit-node.py"),
}


class StaticRoutesOverHttpTest(unittest.TestCase):
    def setUp(self):
        SCRATCH.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=SCRATCH)
        self.base = Path(self.temp.name)
        self.wwwroot = self.base / "wwwroot"
        self.fixture = self.base / "fixture"
        (self.wwwroot / "dir").mkdir(parents=True)
        self.fixture.mkdir()
        (self.wwwroot / "ok.txt").write_text("ok")
        (self.wwwroot / "index.html").write_text("index")
        (self.wwwroot / "dir" / "index.html").write_text("dir-index")
        (self.fixture / "ok.txt").write_text("fixture-ok")
        self.outside = self.base / "outside.txt"
        self.outside.write_text("SECRET-OUTSIDE")
        (self.wwwroot / "escape.txt").symlink_to(self.outside)
        (self.wwwroot / "escape.js.br").symlink_to(self.outside)
        (self.wwwroot / "dir" / "escape-dir").symlink_to(self.base)
        (self.fixture / "escape").symlink_to(self.outside)

    def tearDown(self):
        self.temp.cleanup()

    def _serve(self, module):
        routes = module.make_static_routes(self.fixture, self.wwwroot)

        class Handler(CoopCoepHandler):
            def translate_path(self, raw_path):
                return routes.translate(self, raw_path)

            def log_message(self, *_):
                pass

        server = ThreadingHTTPServer(("127.0.0.1", 0),
                                     functools.partial(Handler, directory=str(self.wwwroot)))
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(server.server_close)
        self.addCleanup(thread.join)
        self.addCleanup(server.shutdown)
        return server.server_port

    def _get(self, port, path, headers=None):
        request = Request(f"http://127.0.0.1:{port}{path}", headers=headers or {})
        try:
            with urlopen(request, timeout=5) as response:
                return response.status, response.read().decode("utf-8", "replace")
        except HTTPError as error:
            return error.code, error.read().decode("utf-8", "replace")

    def test_each_harness_serves_only_declared_files(self):
        for name, module in HARNESSES.items():
            port = self._serve(module)
            status, body = self._get(port, "/ok.txt")
            self.assertEqual((200, "ok"), (status, body), name)
            status, body = self._get(port, "/fixture/ok.txt")
            self.assertEqual((200, "fixture-ok"), (status, body), name)

    def test_each_harness_rejects_traversal_over_http(self):
        for name, module in HARNESSES.items():
            port = self._serve(module)
            for path in ("/..%2foutside.txt", "/%2e%2e/outside.txt", "/dir/..%2f..%2foutside.txt"):
                status, body = self._get(port, path)
                self.assertEqual(404, status, f"{name} {path}")
                self.assertNotIn("SECRET", body, f"{name} {path}")

    def test_each_harness_rejects_absolute_paths_over_http(self):
        for name, module in HARNESSES.items():
            port = self._serve(module)
            for path in ("//etc/passwd", "/fixture//etc/passwd"):
                status, body = self._get(port, path)
                self.assertEqual(404, status, f"{name} {path}")
                self.assertNotIn("root:", body, f"{name} {path}")

    def test_each_harness_rejects_symlinks_out_of_any_root_over_http(self):
        for name, module in HARNESSES.items():
            port = self._serve(module)
            for path in ("/escape.txt", "/dir/escape-dir/outside.txt", "/fixture/escape"):
                status, body = self._get(port, path)
                self.assertEqual(404, status, f"{name} {path}")
                self.assertNotIn("SECRET", body, f"{name} {path}")

    def test_each_harness_rejects_an_escaping_precompressed_variant(self):
        # /escape.js does not exist, but send_head would negotiate
        # /escape.js.br, which is a symlink outside the publish directory.
        for name, module in HARNESSES.items():
            port = self._serve(module)
            status, body = self._get(port, "/escape.js", {"Accept-Encoding": "br, gzip"})
            self.assertEqual(404, status, name)
            self.assertNotIn("SECRET", body, name)

    def test_directory_requests_serve_a_contained_index(self):
        for name, module in HARNESSES.items():
            port = self._serve(module)
            self.assertEqual((200, "index"), self._get(port, "/"), name)
            self.assertEqual((200, "dir-index"), self._get(port, "/dir/"), name)

    def test_root_index_symlink_outside_is_rejected(self):
        (self.wwwroot / "index.html").unlink()
        (self.wwwroot / "index.html").symlink_to(self.outside)
        for name, module in HARNESSES.items():
            port = self._serve(module)
            status, body = self._get(port, "/")
            self.assertEqual(404, status, name)
            self.assertNotIn("SECRET", body, name)

    def test_subdirectory_index_symlink_outside_is_rejected(self):
        (self.wwwroot / "dir" / "index.html").unlink()
        (self.wwwroot / "dir" / "index.html").symlink_to(self.outside)
        for name, module in HARNESSES.items():
            port = self._serve(module)
            status, body = self._get(port, "/dir/")
            self.assertEqual(404, status, name)
            self.assertNotIn("SECRET", body, name)

    def test_gzip_variant_outside_is_rejected(self):
        (self.wwwroot / "asset.js.gz").symlink_to(self.outside)
        for name, module in HARNESSES.items():
            port = self._serve(module)
            status, body = self._get(port, "/asset.js", {"Accept-Encoding": "gzip"})
            self.assertEqual(404, status, name)
            self.assertNotIn("SECRET", body, name)

    def test_denied_placeholder_is_never_a_served_symlink(self):
        (self.wwwroot / ".denied").symlink_to(self.outside)
        for name, module in HARNESSES.items():
            port = self._serve(module)
            status, body = self._get(port, "/..%2foutside.txt")
            self.assertEqual(404, status, name)
            self.assertNotIn("SECRET", body, name)

    def test_denied_placeholder_ignores_compression_negotiation(self):
        # Refusal paths must not become servable through send_head's .br/.gz
        # negotiation; ask with both encodings and check the body.
        for name, module in HARNESSES.items():
            port = self._serve(module)
            for path in ("/..%2foutside.txt", "/fixture/escape"):
                status, body = self._get(port, path, {"Accept-Encoding": "gzip, br"})
                self.assertEqual(404, status, f"{name} {path}")
                self.assertNotIn("SECRET", body, f"{name} {path}")

    def test_only_htm_index_outside_is_rejected(self):
        sub = self.wwwroot / "only-htm"
        sub.mkdir()
        (sub / "index.htm").symlink_to(self.outside)
        for name, module in HARNESSES.items():
            port = self._serve(module)
            status, body = self._get(port, "/only-htm/")
            self.assertEqual(404, status, name)
            self.assertNotIn("SECRET", body, name)

    def test_regular_htm_index_is_served_when_html_is_absent(self):
        sub = self.wwwroot / "plain-htm"
        sub.mkdir()
        (sub / "index.htm").write_text("htm-index")
        for name, module in HARNESSES.items():
            port = self._serve(module)
            self.assertEqual((200, "htm-index"), self._get(port, "/plain-htm/"), name)

    def test_html_index_is_used_even_when_htm_escapes(self):
        # The stdlib picks index.html first; the unchecked .htm link must not
        # poison a request that will actually open the html file.
        sub = self.wwwroot / "html-wins"
        sub.mkdir()
        (sub / "index.html").write_text("html-index")
        (sub / "index.htm").symlink_to(self.outside)
        for name, module in HARNESSES.items():
            port = self._serve(module)
            status, body = self._get(port, "/html-wins/")
            self.assertEqual((200, "html-index"), (status, body), name)
            self.assertNotIn("SECRET", body, name)

    def test_declared_prefix_resolver_still_rejects_escapes(self):
        routes = HARNESSES["chrome-exit-node"].make_static_routes(self.fixture, self.wwwroot)
        with self.assertRaises(UnsafePathError):
            routes.resolve("/fixture/escape")
        with self.assertRaises(UnsafePathError):
            routes.resolve("/fixture/..%2foutside.txt")


if __name__ == "__main__":
    unittest.main()
