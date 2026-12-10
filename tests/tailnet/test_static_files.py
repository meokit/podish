"""Negative cases for the shared static-file handler used by the three harnesses.

Each harness declares the same three trees (fixture, frontend sources, publish
wwwroot). A traversal, an absolute path, or a symlink that leaves a declared
tree must not be served by any of them.
"""
import importlib.util
from pathlib import Path
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tests/tailnet"))

from static_files import UnsafePathError, resolve_within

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


class StaticRoutesTest(unittest.TestCase):
    def setUp(self):
        SCRATCH.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=SCRATCH)
        self.base = Path(self.temp.name)
        self.fixture = self.base / "fixture"
        self.wwwroot = self.base / "wwwroot"
        self.fixture.mkdir()
        self.wwwroot.mkdir()
        (self.fixture / "ok.txt").write_text("ok")
        (self.wwwroot / "index.html").write_text("index")
        self.outside = self.base / "outside.txt"
        self.outside.write_text("secret")
        (self.fixture / "escape").symlink_to(self.outside)
        (self.fixture / "escape-dir").symlink_to(self.base)

    def tearDown(self):
        self.temp.cleanup()

    def test_declared_file_is_served(self):
        for name, module in HARNESSES.items():
            routes = module.make_static_routes(self.fixture, self.wwwroot)
            self.assertEqual((self.fixture / "ok.txt").resolve(),
                             routes.resolve("/fixture/ok.txt"), name)

    def test_each_harness_rejects_traversal(self):
        for name, module in HARNESSES.items():
            routes = module.make_static_routes(self.fixture, self.wwwroot)
            with self.assertRaises(UnsafePathError, msg=name):
                routes.resolve("/fixture/..%2foutside.txt")

    def test_each_harness_rejects_an_absolute_path(self):
        for name, module in HARNESSES.items():
            routes = module.make_static_routes(self.fixture, self.wwwroot)
            with self.assertRaises(UnsafePathError, msg=name):
                routes.resolve("/fixture//etc/passwd")

    def test_each_harness_rejects_a_symlink_out_of_the_root(self):
        for name, module in HARNESSES.items():
            routes = module.make_static_routes(self.fixture, self.wwwroot)
            with self.assertRaises(UnsafePathError, msg=name):
                routes.resolve("/fixture/escape")
            with self.assertRaises(UnsafePathError, msg=name):
                routes.resolve("/fixture/escape-dir/outside.txt")

    def test_undeclared_prefix_is_not_a_static_route(self):
        for name, module in HARNESSES.items():
            routes = module.make_static_routes(self.fixture, self.wwwroot)
            with self.assertRaises(UnsafePathError, msg=name):
                routes.resolve("/etc/passwd")


if __name__ == "__main__":
    unittest.main()
