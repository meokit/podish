"""Contract tests for the opt-in Browser cold-save observer."""
import importlib.util
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location("cold", Path(__file__).with_name("run-browser-unciv-cold.py"))
cold = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cold)

class ColdSaveTests(unittest.TestCase):
    def test_only_complete_guest_hash_groups_are_accepted(self):
        path = "/data/user/0/com.unciv.app/files/SaveFiles/Kyoto Round 1"
        good = "a" * 64
        label = "COLD_PRELAUNCH_SAVE"
        lines = [
            "GAME_ADMISSION " + label + "_BEGIN",
            good + "  " + path,
            "GAME_ADMISSION " + label + "_END",
            "GAME_ADMISSION " + label + "_BEGIN",
            "b" * 64 + "  " + path,
        ]
        self.assertEqual(cold.snapshot(lines, label), {path: good})
        self.assertEqual(cold.snapshot(lines[-2:], label), {})

    def test_multiline_guest_hash_event_preserves_all_saves(self):
        first = "/data/user/0/com.unciv.app/files/SaveFiles/India - 0 turns"
        second = first + "x"
        one, two = "a" * 64, "b" * 64
        label = "COLD_SAVE_SYNC"
        events = [
            "[guest kmsg] GAME_ADMISSION " + label + "_BEGIN",
            "[guest kmsg] " + one + "  " + first + "\n" + two + "  " + second,
            "[guest kmsg] GAME_ADMISSION " + label + "_END",
        ]
        lines = [line for event in events for line in cold.guest_message_lines(event)]
        self.assertEqual(cold.snapshot(lines, label), {first: one, second: two})
        self.assertEqual(list(cold.guest_message_lines(two + "  " + second)), [])

    def test_cold_script_never_installs(self):
        self.assertNotIn("pm install", cold.COLD)
        self.assertIn('pm path "$PACKAGE"', cold.COLD)
        self.assertIn("COLD_PRELAUNCH_SAVE", cold.COLD)
        self.assertIn("COLD_FIRST_NOT_INSTALLED", cold.FIRST)
        self.assertIn("pm install", cold.FIRST)
        self.assertEqual(cold.QUOTA, 2147483648)
        self.assertIn("timeout 30 sync", cold.OBSERVER)
