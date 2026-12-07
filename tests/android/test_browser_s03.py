"""Unit tests for the independent Browser S03 evidence gate."""
import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch
import tarfile
import tempfile

spec = importlib.util.spec_from_file_location("browser_s03", Path(__file__).with_name("browser-s03.py"))
s03 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(s03)


def log(*lines):
    return "\n".join("runtime [guest kmsg] " + line for line in lines)


COMMON = ("S03_BOOT_READY", "S03_MOUNTED", "S03_ALIAS_PASS uid=10077",
          "S03_UID_ISOLATION_PASS", "I/vold (22): mounted",
          "D/StorageManagerService (42): Volume state mounted",
          "S03_SYNC_COMPLETE", "S03_PASS")


class S03Tests(unittest.TestCase):
    def test_temporary_gate(self):
        first = ("S03_FRESH_DEVICE", "S03_APP_PASS", "S03_WRITTEN_TAG temp",
                 "S03_UNMOUNTED", "S03_REMOUNT_PASS")
        self.assertTrue(s03.verdict(log(*COMMON, *first), "temporary", "temp"))
        with self.assertRaises(ValueError):
            s03.verdict(log(*COMMON, *first[:-1]), "temporary", "temp")

    def test_cold_gate_requires_tag_and_no_app_run(self):
        cold = ("S03_COLD_BEFORE_APP", "S03_COLD_TAG A")
        self.assertTrue(s03.verdict(log(*COMMON, *cold), "cold", "A"))
        for invalid in (log(*COMMON, *cold, "S03_APP_PASS"), log(*COMMON, *cold[:-1], "S03_COLD_TAG B")):
            with self.assertRaises(ValueError):
                s03.verdict(invalid, "cold", "A")

    def test_boot_log_failure_is_not_hidden_by_success(self):
        first = ("S03_FRESH_DEVICE", "S03_APP_PASS", "S03_WRITTEN_TAG A")
        for err in ("S03_FAIL remount", "E/vold: Failed to bind mount /data/media/0 to /mnt/user/0/emulated/0: Device or resource busy"):
            with self.assertRaises(ValueError):
                s03.verdict(log(*COMMON, *first, err), "first", "A")

    def test_host_text_is_not_guest_pass(self):
        with self.assertRaises(ValueError):
            s03.verdict("\n".join(COMMON + ("S03_FRESH_DEVICE", "S03_APP_PASS", "S03_WRITTEN_TAG A")),
                        "first", "A")

    def test_filter_preserves_existing_contract(self):
        rc = "service podish_browser_log /system/bin/logcat -s init:I libc:F linker:E\n    user root\n"
        patched = s03.extend_log_filter(rc)
        self.assertEqual(patched.replace(s03.EXTRA, ""), rc)
        self.assertIn("vold:V StorageManagerService:V", patched)
        for invalid in ("no matching filter", rc + rc, patched):
            with self.assertRaises(ValueError):
                s03.extend_log_filter(invalid)

    def test_logcat_tags_are_actual_log_records(self):
        first = ("S03_FRESH_DEVICE", "S03_APP_PASS", "S03_WRITTEN_TAG A")
        incomplete = tuple(line for line in COMMON if not line.startswith("D/StorageManagerService"))
        with self.assertRaises(ValueError):
            s03.verdict(log(*incomplete, *first, "StorageManagerService was configured"), "first", "A")

    def test_luanti_adapter_contains_only_diagnostic_rc(self):
        original = "service podish_browser_log /system/bin/logcat -s libc:F linker:E\n"
        with tempfile.TemporaryDirectory() as tmp, patch.object(s03, "lifecycle_rc", return_value=original), patch.object(s03, "append_overlay") as append:
            out = Path(tmp)
            path = s03.prepare_luanti_log_image(Path("base.json"), out)
            self.assertEqual(path, out / "luanti-log-image/image.json")
            append.assert_called_once()
            with tarfile.open(out / "luanti-logcat.tar") as archive:
                self.assertEqual(archive.getnames(), [s03.RC])
                rc = archive.extractfile(s03.RC).read().decode()
            self.assertIn("vold:V StorageManagerService:V", rc)
            self.assertIn("MainActivity:V Utils:V UnzipService:V Luanti:V SDL:V", rc)

    def test_alias_stats_excludes_host_text(self):
        entry = "2050:1957 10064:10064:700 /storage/emulated/0/Android/data/probe"
        self.assertEqual(s03.alias_stats(log("S03_STAT " + entry)), [entry])
        self.assertEqual(s03.alias_stats("S03_STAT " + entry), [])

    def test_boot_sequence_uses_distinct_opfs_volume(self):
        self.assertEqual(s03.BOOTS[0], ("temporary", "temp", None))
        self.assertEqual(s03.BOOTS[1:],
                         (("first", "A", "s03-A"), ("cold", "A", "s03-A"),
                          ("first", "B", "s03-B"), ("cold", "A", "s03-A")))


if __name__ == "__main__":
    unittest.main()
