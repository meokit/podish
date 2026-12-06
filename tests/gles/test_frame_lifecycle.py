"""Synthetic parser tests, not runtime acceptance."""
import importlib.util
from pathlib import Path
from unittest import TestCase

spec = importlib.util.spec_from_file_location("frame_lifecycle", Path(__file__).with_name("run-android-frame-lifecycle.py"))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
browser_spec = importlib.util.spec_from_file_location("frame_lifecycle_browser", Path(__file__).with_name("run-android-frame-lifecycle-browser.py"))
browser_module = importlib.util.module_from_spec(browser_spec)
browser_spec.loader.exec_module(browser_module)


class FrameLifecycleParser(TestCase):
    def test_only_verified_consecutive_readbacks(self):
        lines = []
        ns=0
        for phase,count in module.LIMITS.items():
            for seq in range(1,count+1):
                ns += 100
                color = ",".join(map(str,module.colors(phase,seq)))
                lines.append(f"FRAME phase={phase} seq={seq} rgb={color} expected={color} ns={ns}")
        rows = module.decoded_frames("\n".join(lines))
        self.assertEqual(len(rows),121)
        self.assertTrue(all(v["consecutive"] and v["strict_monotonic"] for v in module.evaluate_frames(rows).values()))
        self.assertFalse(module.evaluate_frames(rows[1:])["1"]["consecutive"])
        self.assertFalse(module.evaluate_frames([rows[0],rows[0],*rows[2:]])["1"]["strict_monotonic"])
        self.assertEqual(module.decoded_frames("SurfaceFlinger display refresh 16666666"),[])

    def test_wrong_color_rejected(self):
        with self.assertRaises(ValueError):
            module.decoded_frames("FRAME phase=1 seq=1 rgb=0,0,0 expected=78,63,141 ns=100")

    def test_browser_uses_real_canvas_touch_and_tagged_stage_logs(self):
        script=browser_module.browser_guest()
        self.assertNotIn('input tap "$x" "$y"',script.split("emit TOUCH_GUEST_CONTROL_BEGIN")[0])
        self.assertIn('emit TOUCH_CANVAS_UNDELIVERED',script)
        self.assertIn('emit TOUCH_GUEST_CONTROL_DELIVERED',script)
        self.assertIn('exec >/dev/kmsg',script)
        self.assertIn('APP_LOG_BEGIN',script)
        self.assertIn('emit DONE',script)
        stage=browser_module.stage_app_logs([
            "unrelated app output",
            "GAME_ADMISSION APP_LOG_BEGIN=phase1",
            "GAME_ADMISSION APP FRAME phase=1 seq=1",
            "unrelated interleaved log",
            "GAME_ADMISSION APP_LOG_END=phase1",
        ])
        self.assertEqual(stage,{"phase1":"FRAME phase=1 seq=1\n"})
        earlier="LIFECYCLE CREATE ns=10\nFRAME phase=1 seq=1 ns=20\n"
        later="FRAME phase=1 seq=1 ns=20\nLIFECYCLE PAUSED phase=1 ns=30\n"
        self.assertEqual(browser_module.combine_app_logs({"phase1":earlier,"final":"\n"},later),
                         earlier+"LIFECYCLE PAUSED phase=1 ns=30\n")

    def test_browser_home_diagnostics_preserve_guest_lifecycle_gates(self):
        script=browser_module.browser_guest()
        self.assertIn('timeout 740 logcat -b main -v brief -s PodishFrameProbe:V &',script)
        self.assertLess(script.index('APP_STREAM_BEGIN'),script.index('am start -W'))
        self.assertLess(script.index('HOME_STATE_PRE_BEGIN'),script.index('focus || fail PRE_HOME_FOCUS'))
        self.assertIn('timeout 8 input keyevent KEYCODE_HOME || fail HOME',script)
        self.assertLess(script.index('HOME_COMMAND_RETURNED'),script.index('home_state after &'))
        self.assertIn('wait_marker "LIFECYCLE PAUSED phase=2" && wait_marker "LIFECYCLE STOP phase=2" || fail PAUSE',script)
        self.assertIn('wait_marker BACK_EXIT && wait_marker "LIFECYCLE DESTROY phase=3" || fail EXIT',script)
        self.assertIn('dump_app final\nemit COMPLETE\nemit DONE',script)
