import unittest

from browser_boot_milestones import boot_milestones


class BootMilestonesTests(unittest.TestCase):
    def test_real_guest_property_value(self):
        self.assertEqual(
            boot_milestones("[guest kmsg] [wasm-boot] uptime=623.04 623.04 boot_completed=1 surfaceflinger=82"),
            ("boot_completed",),
        )

    def test_no_false_boot_markers(self):
        for line in (
            "[guest kmsg] sys.boot_completed",
            "[guest kmsg] [wasm-boot] uptime=523.67 523.67 boot_completed= surfaceflinger=82",
            "[guest kmsg] [wasm-boot] uptime=523.67 boot_completed=0",
            "[guest kmsg] [wasm-boot] uptime=523.67 boot_completed=10",
            "First frame received",
            "[wasm-boot] uptime=523.67 boot_completed=1",
        ):
            with self.subTest(line=line):
                self.assertEqual(boot_milestones(line), ())

    def test_guest_launcher_displayed_is_a_distinct_milestone(self):
        self.assertEqual(
            boot_milestones("[guest kmsg] I/ActivityTaskManager(  262): Displayed com.android.launcher3/.uioverrides.QuickstepLauncher: +5s"),
            ("launcher_displayed",),
        )
        self.assertEqual(boot_milestones("[guest kmsg] Resolved HOME=com.android.launcher3/.QuickstepLauncher"), ())


if __name__ == "__main__":
    unittest.main()
