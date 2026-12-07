"""Synthetic parser tests, not runtime acceptance."""
import importlib.util
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import TestCase
from PIL import Image, ImageDraw

spec = importlib.util.spec_from_file_location("frame_lifecycle", Path(__file__).with_name("run-android-frame-lifecycle.py"))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
browser_spec = importlib.util.spec_from_file_location("frame_lifecycle_browser", Path(__file__).with_name("run-android-frame-lifecycle-browser.py"))
browser_module = importlib.util.module_from_spec(browser_spec)
browser_spec.loader.exec_module(browser_module)


class FrameLifecycleParser(TestCase):
    @staticmethod
    def picture(path, view, phase, seq, size=browser_module.BROWSER_SIZE):
        """Synthetic probe frame with the same GL bottom-origin barcode."""
        im=Image.new("RGB",size)
        draw=ImageDraw.Draw(im)
        x,y,w,h=view
        draw.rectangle((x,y,x+w-1,y+h-1),fill=module.colors(phase,seq))
        for bit in range(6):
            left=x+8+bit*18
            value=255 if seq & (1<<bit) else 0
            draw.rectangle((left,y+h-28,left+14,y+h-9),fill=(value,)*3)
        im.save(path)

    @staticmethod
    def input_frame(stage="phase3", bounds="[141,72][398,265]", layer_id=130):
        layer=f"SurfaceView[{module.PKG}/{module.ACTIVITY}](BLAST)#{layer_id}"
        return (f"GAME_ADMISSION INPUT_STATE {stage}       3: name='{layer}', id={layer_id}, "
                f"displayId=0, inputConfig=NO_INPUT_CHANNEL, alpha=1.00, frame={bounds}, "
                "globalScale=1.000000, applicationInfo.name=, applicationInfo.token=<null>, touchab")

    def truncated_markers(self, *diagnostics):
        return [
            "GAME_ADMISSION APP_LOG_BEGIN=phase1",
            "GAME_ADMISSION APP TOUCH_TARGET x=269 y=168 view=141,72,257,193 ns=10",
            "GAME_ADMISSION APP_LOG_END=phase1",
            self.input_frame("phase1", layer_id=111),
            "GAME_ADMISSION CAPTURE_REQUEST=phase1",
            "GAME_ADMISSION APP_LOG_BEGIN=phase3",
            "GAME_ADMISSION APP LIFECYCLE RESUME phase=3 ns=100",
            "GAME_ADMISSION APP SURFACE_CHANGED width=257 height=193 ns=110",
            "GAME_ADMISSION APP PHASE_READY phase=3 frames=60 ns=200",
            "GAME_ADMISSION APP_LOG_END=phase3",
            *diagnostics,
            "GAME_ADMISSION CAPTURE_REQUEST=phase3",
        ]

    def test_browser_phase3_uses_current_input_frame_after_logcat_rollover(self):
        for view in ((141,72,257,193),(30,20,257,193)):
            with self.subTest(view=view), TemporaryDirectory() as tmp:
                out=Path(tmp)
                x,y,w,h=view
                diagnostic=self.input_frame(bounds=f"[{x},{y}][{x+w},{y+h}]")
                markers=self.truncated_markers(diagnostic)
                app_logs=browser_module.stage_app_logs(markers)
                self.assertIn("TOUCH_TARGET",app_logs["phase1"])
                self.assertNotIn("TOUCH_TARGET",app_logs["phase3"])
                self.picture(out/"phase1.png",(141,72,257,193),1,60)
                self.picture(out/"touch.png",(141,72,257,193),2,1)
                self.picture(out/"phase3.png",view,3,60)
                app_logs["touch"]=app_logs["phase1"]
                captures={stage:{"path":stage+".png"} for stage in ("phase1","touch","phase3")}
                browser_module.check_captures(out,captures,app_logs,markers)
                self.assertEqual(captures["phase1"]["pixel_qa"]["status"],"PASS")
                self.assertEqual(captures["touch"]["pixel_qa"]["status"],"PASS")
                qa=captures["phase3"]["pixel_qa"]
                self.assertEqual(qa["status"],"PASS")
                self.assertEqual(qa["view"],view)
                self.assertTrue(qa["center_match"])
                self.assertTrue(qa["barcode_match"])
                self.assertEqual(captures["phase3"]["geometry"]["observations"],[diagnostic])
                if view!=(141,72,257,193):
                    # The old phase1 coordinate must not be used for a moved surface.
                    self.assertEqual(module.check_picture(out/"phase3.png",(141,72,257,193),3,60,display_size=browser_module.BROWSER_SIZE, exact_canvas=True)["status"],"FAIL")
                    # Even a retained phase1 layout event inside the phase3
                    # snapshot is not evidence of the current screen position.
                    app_logs["phase3"]=app_logs["phase1"]+app_logs["phase3"]
                    browser_module.check_captures(out,captures,app_logs,markers)
                    self.assertEqual(captures["phase3"]["pixel_qa"]["view"],view)
                    self.assertEqual(captures["phase3"]["pixel_qa"]["status"],"PASS")

    def test_browser_phase3_fails_closed_without_unambiguous_current_geometry(self):
        good=self.input_frame()
        for diagnostics in (
            (),
            (self.input_frame("touch"),),
            (good.replace(module.PKG,"other.package"),),
            (good, self.input_frame(layer_id=131)),
            (good.replace("displayId=0","displayId=1"),),
            (good.replace("alpha=1.00","alpha=0.00"),),
            (good.replace("globalScale=1.000000","globalScale=0.500000"),),
            (good.replace("NO_INPUT_CHANNEL","NO_INPUT_CHANNEL | NOT_VISIBLE"),),
            (good.replace("id=130","id=131"),),
            (self.input_frame(bounds="[141,72][398,72]"),),
            (self.input_frame(bounds="[-1,72][256,265]"),),
            (self.input_frame(bounds="[710,72][967,265]"),),
            (self.input_frame(bounds="[141,72][399,265]"),),
            (self.input_frame(bounds="[141,72][398,broken]"),),
        ):
            with self.subTest(diagnostics=diagnostics), TemporaryDirectory() as tmp:
                out=Path(tmp)
                markers=self.truncated_markers(*diagnostics)
                # A valid earlier target and even a valid later diagnostic
                # cannot substitute for the pre-capture phase3 observation.
                markers.append(good)
                app_logs=browser_module.stage_app_logs(markers)
                self.picture(out/"phase3.png",(141,72,257,193),3,60)
                captures={"phase3":{"path":"phase3.png"}}
                browser_module.check_captures(out,captures,app_logs,markers)
                self.assertEqual(captures["phase3"]["pixel_qa"]["status"],"GEOMETRY_UNAVAILABLE")

    def test_no_target_or_geometry_never_passes(self):
        with TemporaryDirectory() as tmp:
            out=Path(tmp)
            captures={}
            for stage,phase,seq in (("phase1",1,60),("touch",2,1),("phase3",3,60)):
                path=out/(stage+".png")
                self.picture(path,(141,72,257,193),phase,seq)
                captures[stage]={"path":path.name}
            browser_module.check_captures(out,captures,{},[])
            self.assertTrue(all(c["pixel_qa"]["status"]=="GEOMETRY_UNAVAILABLE"
                                for c in captures.values()))

    def test_browser_phase3_geometry_does_not_bypass_picture_oracle(self):
        view=(141,72,257,193)
        for failure in ("center","barcode","stale_frame"):
            with self.subTest(failure=failure), TemporaryDirectory() as tmp:
                out=Path(tmp)
                path=out/"phase3.png"
                self.picture(path,view,1 if failure=="stale_frame" else 3,60)
                with Image.open(path) as original:
                    im=original.copy()
                if failure=="center":
                    im.putpixel((270,168),(0,0,0))
                elif failure=="barcode":
                    im.putpixel((156,247),(255,255,255))
                im.save(path)
                markers=self.truncated_markers(self.input_frame())
                captures={"phase3":{"path":"phase3.png"}}
                browser_module.check_captures(out,captures,browser_module.stage_app_logs(markers),markers)
                qa=captures["phase3"]["pixel_qa"]
                self.assertEqual(qa["status"],"FAIL")
                self.assertEqual(qa["center_match"],failure=="barcode")
                self.assertEqual(qa["barcode_match"],failure!="barcode")

    def test_shared_picture_oracle_rejects_invalid_view_and_preserves_native_checks(self):
        with TemporaryDirectory() as tmp:
            path=Path(tmp)/"native.png"
            view=(141,72,257,193)
            for phase,seq in ((1,60),(2,1),(3,60)):
                self.picture(path,view,phase,seq,module.DISPLAY_SIZE)
                self.assertEqual(module.check_picture(path,view,phase,seq)["status"],"PASS")
            for invalid in (None,(-1,72,257,193),(141,72,0,193),
                            (141,72,257,250),(284,72,257,193),(141,128,257,193)):
                self.assertEqual(module.check_picture(path,invalid,3,60)["status"],"GEOMETRY_UNAVAILABLE")

    def test_native_requires_systemui_health(self):
        runner = "\n".join(f"FRAME_TRIAL SYSTEMUI_PID {stage} 390\n"
                           f"FRAME_TRIAL LOGCAT_STATE {stage} running"
                           for stage in module.HEALTH_CHECKPOINTS)
        start = ("I/am_proc_start(  202): [0,390,10061,com.android.systemui,"
                 "service,{com.android.systemui/com.android.systemui.SystemUIService}]")
        self.assertEqual(module.systemui_health(runner, start)["status"], "PASS")
        for failure in (
            "I/am_anr  (  202): [0,390,com.android.systemui,818462221,executing service]",
            "I/am_kill (  202): [0,390,com.android.systemui,-800,user request after error]",
            "I/am_proc_died(  202): [0,390,com.android.systemui,-800,0]",
            "I/am_crash(  202): [390,0,com.android.systemui,818462221,error]",
            "D/ConnectivityService(  202): binderDied(uid/pid:10061/390, RequestorPkg: com.android.systemui)",
            "W/KeyguardServiceWrapper(  202): android.os.DeadObjectException",
            "E/TaskOrganizerController(  202): at com.android.server.policy.keyguard.KeyguardServiceDelegate$1.lambda$onServiceDisconnected$0(KeyguardServiceDelegate.java:218)",
        ):
            report = module.systemui_health(runner, start+"\n"+failure)
            self.assertEqual(report["status"], "FAIL_OR_UNESTABLISHED")
            self.assertEqual(report["failure_events"], [failure])
        for incomplete_runner, incomplete_log in (
            (runner.replace("final 390", "final 405"), start),
            (runner.replace("final 390", "final 390 405"), start),
            (runner.replace("final 390", "final "), start),
            (runner.replace("final running", "final stopped"), start),
            (runner, ""),
            (runner, start+"\n"+start.replace(",390,", ",405,")),
        ):
            self.assertEqual(module.systemui_health(incomplete_runner, incomplete_log)["status"],
                             "FAIL_OR_UNESTABLISHED")

    def test_native_script_health_checkpoints_are_read_only(self):
        script = module.native_guest()
        self.assertIn("systemui_pid boot", script)
        self.assertIn('systemui_pid "$stage"', script)
        self.assertIn("systemui_pid final", script)
        self.assertIn("ps -A -o PID,NAME", script)
        self.assertIn("dumpsys activity processes", script)
        self.assertIn("/\\*(APP|PERS)\\*/", script)
        self.assertIn("collect_anr; emit", script)
        self.assertNotIn("systemui_pid", browser_module.browser_guest())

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
