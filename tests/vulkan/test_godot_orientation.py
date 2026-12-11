"""Contract checks for the separate Native Godot orientation runner."""
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("godot_orientation",
    Path(__file__).with_name("run-godot-orientation.py"))
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)


class GodotOrientationRunnerTests(unittest.TestCase):
    def test_disposable_native_cts_initialization(self):
        game = {"package": "org.podish.tests.squash.vulkan",
                "activity": "com.godot.game.GodotApp", "local_export": True}
        script = runner.guest_script(game)
        self.assertIn("exec >> /podish-desktop/runner.log", script)
        self.assertIn("settings --user 0 put secure immersive_mode_confirmations confirmed", script)
        self.assertIn('[ "$observed" = confirmed ] || cts_immersive_fail', script)
        self.assertLess(script.index("emit BOOT_READY"), script.index("settings --user 0 put"))
        self.assertLess(script.index("emit CTS_IMMERSIVE_INIT_READY"), script.index("pm install"))
        self.assertIn('getprop ro.hardware.vulkan)" != podish-direct', script)
        self.assertIn('getprop ro.hardware.egl)" != podish_host', script)
        self.assertIn("screencap -p /podish-desktop/admission.png", script)

    def test_actual_vulkan_renderer_not_inferred_from_props(self):
        profile = "podish_host\npodish-direct\n"
        renderer = "I/godot   ( 1653): Vulkan 1.4.354 - Forward Mobile - Using Device #0: Apple\n"
        marker = "I/godot   ( 1653): PODISH_GAME_RENDERER rd=true api=1.4.354 device=Apple\n"
        self.assertFalse(runner.renderer_evidence(profile))
        self.assertFalse(runner.renderer_evidence(profile + renderer))
        self.assertFalse(runner.renderer_evidence(profile + marker))
        self.assertFalse(runner.renderer_evidence(profile + renderer + marker.replace("rd=true", "rd=false")))
        self.assertTrue(runner.renderer_evidence(profile + renderer + marker))


if __name__ == "__main__":
    unittest.main()
