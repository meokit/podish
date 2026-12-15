"""Synthetic structural ABI cases; real published Wasm is separately gated."""
import gzip
import importlib.util
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[2] / "Podish.Browser/scripts/audit_shared_browser.py"
spec = importlib.util.spec_from_file_location("shared_browser_audit", SCRIPT)
audit = importlib.util.module_from_spec(spec)
spec.loader.exec_module(audit)
toolchain_spec = importlib.util.spec_from_file_location(
    "shared_toolchain", SCRIPT.with_name("shared_toolchain.py"))
toolchain = importlib.util.module_from_spec(toolchain_spec)
toolchain_spec.loader.exec_module(toolchain)


class GuestBuildTests(unittest.TestCase):
    def test_guest_profiles(self):
        for profile, i386, aarch64 in (
            ("dual", "true", "true"), ("aarch64", "false", "true"), ("i386", "true", "false")
        ):
            with self.subTest(profile=profile):
                self.assertEqual(toolchain.guest_build_options(profile, "lock"), [
                    f"-p:FiberGuestI386={i386}",
                    f"-p:FiberGuestAArch64={aarch64}",
                    f"-p:FibercpuWasmNativeBuildDir=build_native/browser-shared/lock/1.5m/{profile}",
                ])
        with self.assertRaisesRegex(RuntimeError, "Invalid guest architecture"):
            toolchain.guest_build_options("unknown", "lock")
        self.assertEqual(toolchain.guest_build_options("aarch64", "lock", hot_profile=True)[-1],
                         "-p:FibercpuWasmNativeBuildDir=build_native/browser-shared/lock/1.5m/aarch64-hot-profile")


def leb(value):
    result = bytearray()
    while value >= 128:
        result.append((value & 127) | 128)
        value >>= 7
    return bytes(result) + bytes([value])


def name(s):
    b = s.encode()
    return leb(len(b)) + b


def module(owner, flags=3, minimum=8192, maximum=65536, field="memory"):
    limits = leb(flags) + leb(minimum) + (leb(maximum) if flags & 1 else b"")
    payload = leb(1) + (name(owner) + name(field) + b"\x02" if owner else b"") + limits
    return b"\0asm\x01\0\0\0" + bytes([2 if owner else 5]) + leb(len(payload)) + payload


class BrowserAbiTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.site = self.root / "wwwroot"
        self.framework = self.site / "_framework"
        self.framework.mkdir(parents=True)
        for logical in audit.EXPECTED:
            self.file(logical).write_bytes(module("env" if logical == "dotnet.native" else "webcil"))
        (self.framework / "dotnet.js").write_text("startup")
        (self.site / "podish-silk-db.wasm").write_bytes(module(None, 1, 274, 32768))
        for script in ("db", "worker", "protocol"):
            (self.site / f"podish-silk-{script}.mjs").write_text("test")

    def file(self, logical):
        return self.framework / (logical + ".abcdefghij.wasm")

    def test_qualified(self):
        self.assertEqual(audit.audit(self.site)["shared_count"], len(audit.EXPECTED))

    def test_smp_uses_shared_registry_inventory(self):
        self.assertEqual(audit.audit(self.site, smp=True)["shared_count"], len(audit.EXPECTED))
        self.file("System.Collections.Immutable").write_bytes(module("webcil"))
        with self.assertRaisesRegex(ValueError, "unexpected=.*Immutable"):
            audit.audit(self.site, smp=True)

    def test_silk_db_owns_private_memory(self):
        self.assertFalse(audit.audit(self.site)["silk_db"]["memory"]["shared"])
        for owner, flags in (("env", 1), (None, 3)):
            with self.subTest(owner=owner, flags=flags):
                (self.site / "podish-silk-db.wasm").write_bytes(module(owner, flags))
                with self.assertRaisesRegex(ValueError, "independent private"):
                    audit.audit(self.site)

    def test_missing_and_unexpected(self):
        self.file("Podish.Core").unlink()
        with self.assertRaisesRegex(ValueError, "inventory differs"):
            audit.audit(self.site)
        self.file("Podish.Core").write_bytes(module("webcil"))
        self.file("Unexpected").write_bytes(module("webcil"))
        with self.assertRaisesRegex(ValueError, "inventory differs"):
            audit.audit(self.site)

    def test_private_wrong_maximum_and_wrong_owner(self):
        for b in (module("webcil", flags=1), module("webcil", maximum=32768),
                  module("env"), module("webcil", minimum=8193),
                  module(None), module("webcil", field="wrong")):
            self.file("Podish.Core").write_bytes(b)
            with self.subTest(b=b), self.assertRaises(ValueError):
                audit.audit(self.site)

    def test_native_minimum(self):
        self.file("dotnet.native").write_bytes(module("env", minimum=8191))
        with self.assertRaisesRegex(ValueError, "owner memory"):
            audit.audit(self.site)

    def test_duplicate_and_nested(self):
        duplicate = self.framework / "Podish.Core.0123456789.wasm"
        duplicate.write_bytes(module("webcil"))
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            audit.audit(self.site)
        duplicate.unlink()
        nested = self.framework / "nested"
        nested.mkdir()
        (nested / "unexpected.wasm").write_bytes(module("webcil"))
        with self.assertRaisesRegex(ValueError, "nested"):
            audit.audit(self.site)

    def test_compressed_wasm_matches_raw(self):
        raw = self.file("Podish.Core")
        gz = raw.with_suffix(".wasm.gz")
        gz.write_bytes(gzip.compress(raw.read_bytes()))
        self.assertIn(gz.name, audit.audit(self.site)["compressed_wasm_sha256"])
        gz.write_bytes(gzip.compress(module("webcil", flags=1)))
        with self.assertRaisesRegex(ValueError, "Compressed Wasm differs"):
            audit.audit(self.site)
        gz.unlink()
        (self.framework / "orphan.wasm.gz").write_bytes(gzip.compress(b""))
        with self.assertRaisesRegex(ValueError, "Orphan"):
            audit.audit(self.site)

    def test_independent_angle(self):
        angle = self.root / "angle"
        angle.mkdir()
        for name_ in ("angle-webgpu.mjs", "gles-commands.mjs"):
            (angle / name_).write_text("test")
        path = angle / "angle-webgpu.wasm"
        path.write_bytes(module(None, 1, 282, 32768))
        self.assertEqual(audit.audit(self.site, angle)["shared_count"], len(audit.EXPECTED))
        path.write_bytes(module("env"))
        with self.assertRaisesRegex(ValueError, "independent private"):
            audit.audit(self.site, angle)

    def test_failed_repeat_removes_stale_report(self):
        report = self.root / "report.json"
        cmd = [sys.executable, str(SCRIPT), str(self.site), "--out", str(report)]
        subprocess.run(cmd, check=True, capture_output=True)
        self.assertTrue(report.is_file())
        self.file("Podish.Core").unlink()
        self.assertNotEqual(subprocess.run(cmd, capture_output=True).returncode, 0)
        self.assertFalse(report.exists())


if __name__ == "__main__":
    unittest.main()
