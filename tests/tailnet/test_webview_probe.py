"""Unit tests for the diagnostic layer's build.prop, provider and XML rules.

These do not boot anything: they pin the parsing and rejection rules that a
silent success would otherwise hide. Temporary state lives under artifacts/.
"""
import importlib.util
import io
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import threading
import unittest
import unittest.mock

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "android"))

SPEC = importlib.util.spec_from_file_location(
    "chrome_webview_exit_node", ROOT / "tests/tailnet/chrome-webview-exit-node.py")
PROBE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(PROBE)

EXTRACT_SPEC = importlib.util.spec_from_file_location(
    "extract_webview_provider", ROOT / "android/extract-webview-provider.py")
EXTRACT = importlib.util.module_from_spec(EXTRACT_SPEC)
EXTRACT_SPEC.loader.exec_module(EXTRACT)

SCRATCH = ROOT / "artifacts/tmp"


class NavigationScriptTest(unittest.TestCase):
    def test_apple_first_cold_observes_one_navigation_without_retry(self):
        script = PROBE.navigation_script(
            site1="https://www.apple.com/", cold_webview=True, first_only=True)
        self.assertIn("if [ 0 = 1 ]; then", script)
        self.assertIn("PREWARM_SKIPPED", script)
        self.assertIn("am start -W -a android.intent.action.VIEW -d https://www.apple.com/", script)
        self.assertIn("sleep 120", script)
        self.assertNotIn("RETRY_BEGIN", script)
        self.assertNotIn("AM2_BEGIN", script)
        self.assertNotIn(PROBE.SITE2, script)
        self.assertTrue(script.endswith('k "PROBE_DONE"\n'))

    def test_default_probe_keeps_warmup_and_both_retries(self):
        script = PROBE.navigation_script()
        self.assertIn("if [ 1 = 1 ]; then", script)
        self.assertIn("sleep 60", script)
        self.assertIn("RETRY_BEGIN", script)
        self.assertIn("AM2_BEGIN", script)
        self.assertIn("RETRY2_BEGIN", script)
        self.assertIn(PROBE.SITE1, script)
        self.assertIn(PROBE.SITE2, script)

    def test_urls_remain_shell_literals_even_with_query_punctuation(self):
        import shlex
        site = "https://example.test/?name=O'Brian&marker=SITE2"
        script = PROBE.navigation_script(site1=site)
        command = next(line for line in script.splitlines()
                       if line.startswith("am start -W "))
        self.assertEqual(site, shlex.split(command)[6])
        self.assertEqual(3, script.count("marker=SITE2"))  # DNS + first + retry


@unittest.skipUnless(shutil.which("openssl"), "fixture certificate generation requires OpenSSL")
class HttpsFixtureTest(unittest.TestCase):
    def test_fixture_root_is_public_ca_and_leaf_identity_is_verified(self):
        from https_fixture import make_fixture
        SCRATCH.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=SCRATCH) as scratch:
            out = Path(scratch) / "https-fixture"
            make_fixture(out, "100.64.0.3")
            root = out / "root.pem"
            name, data = PROBE.fixture_ca_entry(root)
            self.assertRegex(name, r"system/etc/security/cacerts/[0-9a-f]{8}\.0")
            self.assertEqual(root.read_bytes(), data)
            self.assertEqual(0o600, (out / "leaf.key").stat().st_mode & 0o777)
            with self.assertRaisesRegex(SystemExit, "must be a valid CA"):
                PROBE.fixture_ca_entry(out / "leaf.pem")
            with self.assertRaisesRegex(SystemExit, "exactly one public PEM"):
                PROBE.fixture_ca_entry(out / "root.key")
            verify = ["openssl", "verify", "-CAfile", str(root), "-purpose", "sslserver"]
            leaf = str(out / "leaf.pem")
            self.assertEqual(0, subprocess.run(
                verify + ["-verify_ip", "100.64.0.3", leaf], capture_output=True).returncode)
            self.assertNotEqual(0, subprocess.run(
                verify + ["-verify_ip", "100.64.0.4", leaf], capture_output=True).returncode)

    def test_fixture_names_are_confined_to_local_tailnet(self):
        from https_fixture import fixture_san
        self.assertEqual("DNS:peer.podish.test", fixture_san("peer.podish.test"))
        for host in ("www.apple.com", "127.0.0.1", "100.128.0.1", "spoof.podish.test.example.com"):
            with self.subTest(host=host), self.assertRaises(ValueError):
                fixture_san(host)


class BuildPropTest(unittest.TestCase):
    def test_spaced_key_is_rewritten_in_place_and_stays_single(self):
        text = (b"ro.a=1\n"
                b"ro.hw_timeout_multiplier = 9\n"
                b"ro.hw_timeout_multiplier_extra=7\n"
                b"ro.b = 2\n")
        out = PROBE.with_property(text, "ro.hw_timeout_multiplier", 5)
        self.assertEqual(1, len(PROBE.property_lines(out, "ro.hw_timeout_multiplier")))
        self.assertEqual(b"5", PROBE.effective_property(out, "ro.hw_timeout_multiplier"))
        # Position is the first occurrence, neighbours and their spacing survive.
        self.assertEqual(b"ro.a=1\nro.hw_timeout_multiplier=5\n"
                         b"ro.hw_timeout_multiplier_extra=7\nro.b = 2\n", out)

    def test_repeated_keys_collapse_to_one_line_at_the_first_occurrence(self):
        text = (b"before=0\n"
                b"ro.hw_timeout_multiplier=3\n"
                b"middle=1\n"
                b"ro.hw_timeout_multiplier\t=\t4\n"
                b"after=2\n")
        out = PROBE.with_property(text, "ro.hw_timeout_multiplier", 6)
        self.assertEqual(1, len(PROBE.property_lines(out, "ro.hw_timeout_multiplier")))
        self.assertEqual(b"before=0\nro.hw_timeout_multiplier=6\nmiddle=1\nafter=2\n", out)
        self.assertEqual(b"6", PROBE.effective_property(out, "ro.hw_timeout_multiplier"))

    def test_effective_property_uses_the_last_assignment(self):
        text = b"ro.k = 9\nro.k=5\n"
        self.assertEqual(b"5", PROBE.effective_property(text, "ro.k"))
        self.assertEqual(2, len(PROBE.property_lines(text, "ro.k")))

    def _verify(self, entries):
        archive = io.BytesIO()
        with tarfile.open(fileobj=archive, mode="w") as tar:
            for name, data in entries:
                info = tarfile.TarInfo(name)
                info.size = len(data)
                tar.addfile(info, io.BytesIO(data))
        archive.seek(0)
        with tempfile.TemporaryDirectory(dir=SCRATCH) as tmp:
            path = Path(tmp) / "diagnostic.tar"
            path.write_bytes(archive.read())
            PROBE.verify_build_prop(path, "ro.hw_timeout_multiplier", "5")

    def test_verify_accepts_one_entry_one_assignment_with_other_bytes(self):
        self._verify([("system/build.prop", b"a=1\nro.hw_timeout_multiplier=5\nb=2\n"),
                      ("system/bin/other", b"x")])

    def test_verify_rejects_two_build_prop_members(self):
        with self.assertRaises(SystemExit):
            self._verify([("system/build.prop", b"ro.hw_timeout_multiplier=5\n"),
                          ("system/build.prop", b"ro.hw_timeout_multiplier=5\n")])

    def test_verify_rejects_a_second_assignment(self):
        # The effective (last) value is the requested one, so the only remaining
        # reason to fail is that the key is assigned twice.
        with self.assertRaises(SystemExit):
            self._verify([("system/build.prop",
                           b"ro.hw_timeout_multiplier=5\nro.hw_timeout_multiplier=5\n")])

    def test_verify_rejects_a_spaced_later_assignment(self):
        with self.assertRaises(SystemExit):
            self._verify([("system/build.prop",
                           b"ro.hw_timeout_multiplier=5\nro.hw_timeout_multiplier = 5\n")])

    def test_verify_normalizes_a_dot_slash_member_name(self):
        with self.assertRaises(SystemExit):
            self._verify([("./system/build.prop", b"ro.hw_timeout_multiplier=5\n"),
                          ("system/build.prop", b"ro.hw_timeout_multiplier=5\n")])


class ProviderLayerTest(unittest.TestCase):
    def setUp(self):
        SCRATCH.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=SCRATCH)
        self.root = Path(self.temp.name)
        self.provider = self.root / "provider"
        for name in PROBE.WEBVIEW_PROVIDER_MEMBERS:
            path = self.provider / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"member:" + name.encode())

    def tearDown(self):
        self.temp.cleanup()

    def _layer(self):
        archive = io.BytesIO()
        tar = tarfile.open(fileobj=archive, mode="w")
        return tar, archive, {}

    def test_accepts_the_shared_manifest(self):
        tar, archive, contents = self._layer()
        PROBE.layer_add_provider(tar, contents, self.provider)
        tar.close()
        with tarfile.open(fileobj=io.BytesIO(archive.getvalue())) as check:
            self.assertEqual(sorted(PROBE.WEBVIEW_PROVIDER_MEMBERS),
                             sorted(check.getnames()))

    def test_rejects_a_leaf_symlink_before_writing(self):
        target = self.provider / PROBE.WEBVIEW_PROVIDER_MEMBERS[0]
        target.unlink()
        target.symlink_to("/etc/hosts")
        tar, _, contents = self._layer()
        with self.assertRaises(SystemExit):
            PROBE.layer_add_provider(tar, contents, self.provider)
        tar.close()
        self.assertEqual({}, contents)

    def test_rejects_a_symlinked_ancestor_before_writing(self):
        ancestor = self.provider / "system/product/app"
        real = self.root / "real"
        real.mkdir()
        os.replace(ancestor, real)
        ancestor.symlink_to(real)
        tar, _, contents = self._layer()
        with self.assertRaises(SystemExit):
            PROBE.layer_add_provider(tar, contents, self.provider)
        tar.close()
        self.assertEqual({}, contents)

    def test_rejects_a_symlinked_provider_root(self):
        link = self.root / "provider-link"
        link.symlink_to(self.provider)
        tar, _, contents = self._layer()
        with self.assertRaises(SystemExit):
            PROBE.layer_add_provider(tar, contents, link)
        tar.close()
        self.assertEqual({}, contents)

    def test_rejects_a_fifo_without_opening_it(self):
        name = PROBE.WEBVIEW_PROVIDER_MEMBERS[0]
        target = self.provider / name
        target.unlink()
        os.mkfifo(target)
        tar, _, contents = self._layer()
        # A design that opens before checking the type would block here.
        with self.assertRaises(SystemExit):
            PROBE.layer_add_provider(tar, contents, self.provider)
        tar.close()
        self.assertEqual({}, contents)

    def test_rejects_a_member_replaced_between_check_and_open(self):
        name = PROBE.WEBVIEW_PROVIDER_MEMBERS[0]
        target = self.provider / name
        original = os.lstat
        swapped = []

        def racing_lstat(path, *args, **kwargs):
            status = original(path, *args, **kwargs)
            if path == Path(name).name and not swapped:
                swapped.append(True)
                target.unlink()
                target.symlink_to("/etc/hosts")
            return status

        tar, _, contents = self._layer()
        with unittest.mock.patch.object(os, "lstat", side_effect=racing_lstat):
            with self.assertRaises(SystemExit):
                PROBE.layer_add_provider(tar, contents, self.provider)
        tar.close()
        self.assertTrue(swapped)
        self.assertEqual({}, contents)

    def test_rejects_a_hard_linked_member(self):
        name = PROBE.WEBVIEW_PROVIDER_MEMBERS[0]
        os.link(self.provider / name, self.root / "hardlink")
        tar, _, contents = self._layer()
        with self.assertRaises(SystemExit):
            PROBE.layer_add_provider(tar, contents, self.provider)
        tar.close()
        self.assertEqual({}, contents)

    def test_rejects_a_regular_file_replaced_after_check(self):
        # A different ordinary file with the same size and one link must still be
        # rejected: only the lstat/fstat inode identity ties the bytes to the check.
        name = PROBE.WEBVIEW_PROVIDER_MEMBERS[0]
        target = self.provider / name
        original = os.lstat
        swapped = []

        def racing_lstat(path, *args, **kwargs):
            status = original(path, *args, **kwargs)
            if path == Path(name).name and not swapped:
                swapped.append(True)
                payload = target.read_bytes()
                target.unlink()
                target.write_bytes(payload)
            return status

        tar, _, contents = self._layer()
        with unittest.mock.patch.object(os, "lstat", side_effect=racing_lstat):
            with self.assertRaises(SystemExit) as stopped:
                PROBE.layer_add_provider(tar, contents, self.provider)
        tar.close()
        self.assertIn("replaced after it was checked", str(stopped.exception))
        self.assertTrue(swapped)
        self.assertEqual({}, contents)

    def test_rejects_a_fifo_replaced_after_check_without_blocking(self):
        # Without O_NONBLOCK the open would wait for a writer forever.
        name = PROBE.WEBVIEW_PROVIDER_MEMBERS[0]
        target = self.provider / name
        original = os.lstat
        swapped = []

        def racing_lstat(path, *args, **kwargs):
            status = original(path, *args, **kwargs)
            if path == Path(name).name and not swapped:
                swapped.append(True)
                target.unlink()
                os.mkfifo(target)
            return status

        outcome = {}

        def run():
            tar, _, _ = self._layer()
            try:
                with unittest.mock.patch.object(os, "lstat", side_effect=racing_lstat):
                    PROBE.layer_add_provider(tar, {}, self.provider)
            except SystemExit as stop:
                outcome["exit"] = stop
            finally:
                tar.close()

        thread = threading.Thread(target=run)
        thread.start()
        thread.join(5)
        self.assertFalse(thread.is_alive(), "read_regular blocked on a FIFO replacement")
        self.assertIn("exit", outcome)

    def test_layer_add_file_also_rejects_a_leaf_symlink(self):
        # The --hwc-so path goes straight to layer_add_file; it must not lose the
        # checks that the provider walk applies.
        target = self.root / "hwc.podish.so"
        target.symlink_to("/etc/hosts")
        tar, _, contents = self._layer()
        with self.assertRaises(SystemExit):
            PROBE.layer_add_file(tar, contents, "vendor/lib64/hw/hwcomposer.podish.so", target)
        tar.close()
        self.assertEqual({}, contents)

    def test_rejects_a_duplicate_destination(self):
        tar, archive, contents = self._layer()
        PROBE.layer_add(tar, contents, "vendor/x", b"one", 0o644)
        with self.assertRaises(SystemExit):
            PROBE.layer_add(tar, contents, "vendor/x", b"two", 0o644)
        tar.close()
        with tarfile.open(fileobj=io.BytesIO(archive.getvalue())) as check:
            self.assertEqual(1, check.getnames().count("vendor/x"))
            self.assertEqual(b"one", check.extractfile("vendor/x").read())


class PermissionXmlTest(unittest.TestCase):
    def test_comment_text_is_not_a_declaration(self):
        text = (b"<permissions>\n"
                b"  <!-- <unavailable-feature name=\"android.software.webview\" /> -->\n"
                b"  <unavailable-feature name=\"android.software.webview\"/>"
                b"<feature name=\"android.hardware.wifi\"/>\n"
                b"  <unavailable-feature name=\"android.hardware.camera\"/>\n"
                b"</permissions>\n")
        out = PROBE.without_unavailable_feature(text.decode(), "android.software.webview")
        self.assertIn("<!-- <unavailable-feature", out)
        self.assertIn('<feature name="android.hardware.wifi"/>', out)
        self.assertIn('name="android.hardware.camera"', out)
        self.assertNotIn('<unavailable-feature name="android.software.webview"/>', out)


class ExtractorTest(unittest.TestCase):
    def setUp(self):
        # Do not rely on an artifacts/tmp that another test or run left behind.
        SCRATCH.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(dir=SCRATCH)
        self.root = Path(self.temp.name)

    def tearDown(self):
        self.temp.cleanup()

    def _tar(self, members):
        path = self.root / "rootfs.tar"
        with tarfile.open(path, "w") as tar:
            for name, data in members:
                info = tarfile.TarInfo(name)
                info.size = len(data)
                info.mode = 0o644
                tar.addfile(info, io.BytesIO(data))
        return path

    def test_publishes_atomically_and_refuses_a_duplicate_member(self):
        members = [(name, b"x" * 8) for name in EXTRACT.MEMBERS]
        source = self._tar(members)
        output = self.root / "provider"
        provenance = EXTRACT.extract(source, output)
        self.assertEqual(len(EXTRACT.MEMBERS), len(provenance["members"]))
        self.assertTrue((output / "provenance.json").is_file())

        duplicate = self._tar(members + [(EXTRACT.MEMBERS[0], b"y" * 8)])
        with self.assertRaises(ValueError):
            EXTRACT.extract(duplicate, self.root / "dup")
        self.assertFalse((self.root / "dup").exists())
        self.assertEqual([], [p.name for p in self.root.iterdir() if ".partial-" in p.name])

    def test_failed_extract_leaves_no_staging_directory(self):
        missing = self._tar([(EXTRACT.MEMBERS[0], b"x")])
        with self.assertRaises(ValueError):
            EXTRACT.extract(missing, self.root / "incomplete")
        self.assertFalse((self.root / "incomplete").exists())
        self.assertEqual([], [p.name for p in self.root.iterdir() if ".partial-" in p.name])


if __name__ == "__main__":
    unittest.main()
