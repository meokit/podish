"""Synthetic parser fixtures only; not compatibility evidence."""
import unittest
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from run import classify, guest_script, CATALOG, local_export, digest, HERE, host_runtime_failure, LEGACY_SQUASH_EXPORT_SHA256
from native_launch import command, DEVICE_CONTRACT
from frame_metrics import calculate
from surface_latency import parse as parse_surface_latency, save as save_surface_latency
from crash_evidence import analyze
from batch import stops_backend
from qa_retry import approval_matches
from system_modal import immersive_ok_target, reviewed_native_tap, write_native_tap

PKG = CATALOG["games"][0]["package"]
READY = "GAME_ADMISSION BOOT_READY\n"
INSTALL = READY + "Success\nGAME_ADMISSION INSTALL_RC=0\n"
START = INSTALL + "Status: ok\nGAME_ADMISSION START_RC=0\n"
ACTIVITY = START + f"""GAME_ADMISSION ACTIVITY_EVIDENCE_BEGIN
* Hist #0: ActivityRecord{{{PKG}/.Main}}
mVisibleRequested=true mVisible=true reportedDrawn=true
topResumedActivity=ActivityRecord{{foo {PKG}/.Main}}
mCurrentFocus=Window{{bar {PKG}/.Main}}
GAME_ADMISSION ACTIVITY_EVIDENCE_END
"""

class AdmissionParser(unittest.TestCase):
    def test_boot(self):
        self.assertEqual(classify("GAME_ADMISSION PROBE_STARTED\nfirst frame",PKG),"BLOCKED_AT_BOOT")
    def test_explicit_renderer_profile_rejection(self):
        self.assertEqual(classify(READY+"GAME_ADMISSION RENDERER_PROFILE_REJECTED",PKG),"BLOCKED_AT_RENDERER")
        script=guest_script(CATALOG["games"][0],"native-vulkan")
        self.assertIn("ro.hardware.vulkan",script)
        self.assertIn("RENDERER_PROFILE_REJECTED",script)
    def test_install(self):
        self.assertEqual(classify(READY+"Failure [x]\nGAME_ADMISSION INSTALL_RC=1",PKG),"BLOCKED_AT_INSTALL")
        self.assertEqual(classify(READY+"GAME_ADMISSION INSTALL_RC=0",PKG),"BLOCKED_AT_INSTALL")
    def test_launch(self):
        self.assertEqual(classify(INSTALL,PKG),"BLOCKED_AT_LAUNCH")
        self.assertEqual(classify(START+"topResumedActivity=Launcher3",PKG),"BLOCKED_AT_LAUNCH")
        self.assertEqual(classify(START+f"topResumedActivity={PKG}/.Main",PKG),"BLOCKED_AT_LAUNCH")
    def test_never_promotes_admission_to_pass(self):
        self.assertEqual(classify(ACTIVITY,PKG),"ADMISSION_ONLY")
    def test_visible_activity_gate(self):
        self.assertEqual(classify(ACTIVITY.replace("mVisible=true","mVisible=false"),PKG),"BLOCKED_AT_LAUNCH")
        self.assertEqual(classify(ACTIVITY.replace("reportedDrawn=true","reportedDrawn=false"),PKG),"BLOCKED_AT_LAUNCH")
        self.assertEqual(classify(ACTIVITY.replace(f"* Hist #0: ActivityRecord{{{PKG}/.Main}}","* Hist #0: ActivityRecord{other/.Main}"),PKG),"BLOCKED_AT_LAUNCH")
        self.assertEqual(classify(ACTIVITY.replace("mCurrentFocus=", "GAME_ADMISSION ACTIVITY_EVIDENCE_END\nGAME_ADMISSION ACTIVITY_EVIDENCE_BEGIN\nmCurrentFocus="),PKG),"BLOCKED_AT_LAUNCH")
    def test_modal_classification(self):
        self.assertEqual(classify(ACTIVITY.replace(f"Window{{bar {PKG}/.Main}}","Window{ImmersiveModeConfirmation}"),PKG),"BLOCKED_AT_SYSTEM_DIALOG")
    def test_cts_immersive_opt_in_only(self):
        game=CATALOG["games"][0]
        default=guest_script(game,"browser-angle")
        self.assertNotIn("settings --user 0 put",default)
        configured=guest_script(game,"browser-angle",cts_immersive_confirmed=True)
        writes=[line for line in configured.splitlines() if "settings --user 0 put" in line]
        self.assertEqual(writes,["timeout 12 settings --user 0 put secure immersive_mode_confirmations confirmed || cts_immersive_fail"])
        self.assertIn("CTS_IMMERSIVE_ORIGINAL=",configured)
        self.assertIn("CTS_IMMERSIVE_READBACK=",configured)
        self.assertIn("CTS_IMMERSIVE_RESTORE_POLICY=discard_disposable_trial",configured)
        self.assertLess(configured.index("CTS_IMMERSIVE_INIT_READY"),configured.index("pm install"))
        with self.assertRaises(ValueError):
            guest_script(game,"native-angle",cts_immersive_confirmed=True)
        self.assertEqual(classify(READY+"GAME_ADMISSION CTS_IMMERSIVE_INIT_FAILED",PKG),"BLOCKED_AT_TEST_INIT")
    def test_post_admission_observation_bounded(self):
        game=CATALOG["games"][0]
        default=guest_script(game,"native-angle")
        self.assertNotIn("THREAD_SNAPSHOT_",default)
        diagnostic=guest_script(game,"native-angle",observe_seconds=60)
        self.assertIn("sleep 60",diagnostic)
        self.assertIn("THREAD_SNAPSHOT_",diagnostic)
        self.assertIn("SURFACE_LATENCY_BEGIN",diagnostic)
        self.assertIn('dumpsys SurfaceFlinger --latency "$layer"',diagnostic)
        self.assertIn('ps -A -o PID,NAME',diagnostic)
        self.assertNotIn("SURFACE_LATENCY_BEGIN",default)
        with self.assertRaises(ValueError):
            guest_script(game,"native-angle",observe_seconds=91)

    def test_manual_retry_requires_matching_reviewed_request(self):
        game=next(g for g in CATALOG["games"] if g["id"]=="godot-squash")
        game={**game,"package":"org.podish.tests.squash.gles","activity":"com.godot.game.GodotApp"}
        self.assertNotIn("QA_RETRY_WAIT",guest_script(game,"native-angle"))
        script=guest_script(game,"native-angle",qa_retry=True)
        self.assertIn("PODISH_GAME_RENDERER rd=false",script)
        self.assertIn("mCurrentFocus",script)
        self.assertIn("input keyevent KEYCODE_ENTER",script)
        with TemporaryDirectory() as directory:
            path=Path(directory)/"approval.json"
            request={"game":"godot-squash","scene":"retry_prompt","png_sha256":"1"*64,"input":"KEYCODE_ENTER"}
            self.assertFalse(approval_matches(path,request))
            path.write_text(json.dumps({**request,"png_sha256":"2"*64}))
            self.assertFalse(approval_matches(path,request))
            path.write_text(json.dumps(request))
            self.assertTrue(approval_matches(path,request))

    def test_storage_configuration_is_explicit(self):
        args=(Path("cli"),Path("trial"),[],Path("compositor"))
        cmd=command(*args)
        self.assertEqual(cmd[cmd.index("--memory")+1],f'{DEVICE_CONTRACT["defaults"]["memoryMiB"]}M')
        cmd=command(*args,fs_backend="overlay-silkfs")
        self.assertEqual(cmd[cmd.index("--fs-backend")+1],"overlay-silkfs")
        self.assertNotIn("--memory",cmd)
        cmd=command(*args,memory_override=1024)
        self.assertEqual(cmd[cmd.index("--memory")+1],"1024M")
        with self.assertRaises(ValueError):
            command(*args,memory_override=0)
        with self.assertRaises(ValueError):
            command(Path("cli"),Path("trial"),[],Path("compositor"),fs_backend="unknown")
        self.assertIn("df -k /data",guest_script(CATALOG["games"][0],"native-angle"))

    def test_service_exact_match(self):
        script=guest_script(CATALOG["games"][0],"native-angle")
        self.assertIn("grep -qx 'Service package: found'",script)
        self.assertIn("RUNNING_UNLOCKED",script)

class LocalExportParser(unittest.TestCase):
    def test_pinned_local_provenance_and_variant(self):
        game=next(g for g in CATALOG["games"] if g["id"]=="godot-squash")
        manifest={"schema":1,"game":"godot-squash","engine":"4.3.stable.official.77dcf97d8",
                  "engine_sha512":game["engine_macos_asset"]["sha512"],
                  "templates_sha512":game["export_templates"]["sha512"],
                  "demo_commit":game["demo_commit"],"demo_archive_sha256":game["demo_archive_sha256"],
                  "seed":49301,"export_script_sha256":digest(HERE/"export_godot.py"),"variants":[]}
        for variant in ("gles","vulkan"):
            manifest["variants"].append({"variant":variant,"package":"org.podish.tests.squash."+variant,
                  "asset":"squash-"+variant+".apk","activity":"com.godot.game.GodotApp",
                  "version":"4.3-stable","status":"APK_PREFLIGHT_PASS_NOT_RUNTIME",
                  **{k:"0"*64 for k in ("sha256","signer_sha256","project_sha256","main_script_sha256")}})
        with TemporaryDirectory() as directory:
            root=Path(directory).resolve()
            path=root/"export-manifest.json"
            path.write_text(json.dumps(manifest))
            self.assertEqual(local_export(game,"native-vulkan",path,root/"squash-vulkan.apk")["local_export_variant"],"vulkan")
            self.assertEqual(local_export(game,"browser-angle",path,root/"squash-gles.apk")["local_export_variant"],"gles")
            with self.assertRaises(ValueError):
                local_export(game,"native-vulkan",path,root/"squash-gles.apk")
            manifest["export_script_sha256"]=LEGACY_SQUASH_EXPORT_SHA256
            path.write_text(json.dumps(manifest))
            self.assertEqual(local_export(game,"native-angle",path,root/"squash-gles.apk")["local_export_variant"],"gles")
            manifest["seed"]=123
            path.write_text(json.dumps(manifest))
            with self.assertRaises(ValueError):
                local_export(game,"native-vulkan",path,root/"squash-vulkan.apk")

    def test_tps_local_export_uses_own_pinned_recipe(self):
        game=next(g for g in CATALOG["games"] if g["id"]=="godot-tps")
        variant="gles"
        manifest={"schema":1,"game":"godot-tps","engine":"4.3.stable.official.77dcf97d8",
                  "engine_sha512":game["engine_macos_asset"]["sha512"],
                  "templates_sha512":game["export_templates"]["sha512"],
                  "demo_commit":game["demo_commit"],"demo_archive_sha256":game["demo_archive_sha256"],
                  "seed":49301,"export_script_sha256":digest(HERE/"export_godot.py"),"variants":[
                  {"variant":variant,"package":"org.podish.tests.tps.gles","asset":"tps-gles.apk",
                   "activity":"com.godot.game.GodotApp","version":"4.3-stable","status":"APK_PREFLIGHT_PASS_NOT_RUNTIME",
                   **{k:"0"*64 for k in ("sha256","signer_sha256","project_sha256","main_script_sha256","settings_script_sha256")}}]}
        with TemporaryDirectory() as directory:
            root=Path(directory).resolve()
            path=root/"export-manifest.json"
            path.write_text(json.dumps(manifest))
            self.assertEqual(local_export(game,"native-angle",path,root/"tps-gles.apk")["package"],"org.podish.tests.tps.gles")
            with self.assertRaises(ValueError):
                local_export(game,"native-angle",path,root/"squash-gles.apk")
            with self.assertRaises(ValueError):
                local_export(game,"native-vulkan",path,root/"tps-gles.apk")
            manifest["export_script_sha256"]=LEGACY_SQUASH_EXPORT_SHA256
            path.write_text(json.dumps(manifest))
            with self.assertRaises(ValueError):
                local_export(game,"native-angle",path,root/"tps-gles.apk")

    def test_native_direct_profile_is_explicit(self):
        args=(Path("cli"),Path("trial"),[],Path("compositor"))
        self.assertNotIn("androidboot.podish_direct_vulkan=1",command(*args))
        self.assertIn("androidboot.podish_direct_vulkan=1",command(*args,direct_vulkan=True))
        self.assertIn("androidboot.podish_host_gl=1",command(*args,direct_vulkan=True))


class ModalParser(unittest.TestCase):
    def test_native_modal_requires_exact_operator_review(self):
        game=CATALOG["games"][0]
        self.assertNotIn("QA_MODAL_WAIT",guest_script(game,"native-angle"))
        script=guest_script(game,"native-angle",qa_native_modal=True)
        self.assertIn("ImmersiveModeConfirmation",script)
        self.assertIn('input tap "$x" "$y"',script)
        self.assertIn("Physical size: 540x320",script)
        request={"png_sha256":"a"*64,"scene":"immersive_confirmation","guest_size":[540,320],"input":"tap"}
        with TemporaryDirectory() as directory:
            p=Path(directory)/"review.json"
            self.assertIsNone(reviewed_native_tap(p,request))
            for tap in ([540,10],[-1,10],[True,10],[10,4.5]):
                p.write_text(json.dumps({**request,"tap":tap}))
                self.assertIsNone(reviewed_native_tap(p,request))
            p.write_text(json.dumps({**request,"png_sha256":"b"*64,"tap":[10,10]}))
            self.assertIsNone(reviewed_native_tap(p,request))
            p.write_text(json.dumps({**request,"tap":[10,10]}))
            self.assertEqual(reviewed_native_tap(p,request),(10,10))
            command=Path(directory)/"command.txt"
            write_native_tap(command,(10,10))
            self.assertEqual(command.read_bytes(),b"10 10\n")

    def test_language_input_is_opt_in(self):
        game=next(g for g in CATALOG["games"] if g["id"]=="unciv")
        self.assertNotIn("QA_LANGUAGE_WAIT",guest_script(game,"native-zink"))
        script=guest_script(game,"native-zink",qa_unciv_language=True)
        self.assertIn("QA_LANGUAGE_WAIT",script)
        self.assertIn("QA_LANGUAGE_TAP_RC",script)
        self.assertIn("topResumedActivity",script)
        self.assertIn("mCurrentFocus",script)

    def test_exact_system_button_only(self):
        node='<node package="android" resource-id="android:id/ok" class="android.widget.Button" enabled="true" clickable="true" bounds="[100,100][200,150]"/>'
        self.assertEqual(immersive_ok_target(f"<hierarchy>{node}</hierarchy>",540,320),(150,125))
        self.assertIsNone(immersive_ok_target("<hierarchy>"+node.replace('package="android"','package="com.game"')+"</hierarchy>",540,320))
        self.assertIsNone(immersive_ok_target(f"<hierarchy>{node}{node}</hierarchy>",540,320))
        self.assertIsNone(immersive_ok_target(f"<hierarchy>{node.replace('[200,150]','[600,150]')}</hierarchy>",540,320))

class CrashParser(unittest.TestCase):
    def test_shared_fault(self):
        # Synthetic process mapping; stock crash must not be attributed to app
        # unless the real app PID is also observed crashing.
        guest=f"""I/ActivityManager: Start proc 7:com.android.settings/1000 for top-activity
F/libc: Fatal signal 11 (SIGSEGV), fault addr 0x20 in tid 8 (hwuiTask), pid 7 (hwuiTask)
I/ActivityManager: Start proc 9:{PKG}/u0a70 for next-top-activity
F/libc: Fatal signal 11 (SIGSEGV), fault addr 0x20 in tid 10 (hwuiTask), pid 9 (hwuiTask)
"""
        engine=["[FaultDiag] TID=8 page fault at 0x00000020 (read) PC=1234 SP=8 LR=5678",
                "[FaultDiag] TID=10 page fault at 0x00000020 (read) PC=1234 SP=9 LR=5678"]
        r=analyze(guest,PKG,engine)
        self.assertEqual(r["status"],"FAIL_APP_CRASH")
        self.assertEqual(len(r["shared_platform_faults"]),1)
        self.assertIsNone(analyze(guest.split("I/ActivityManager: Start proc 9")[0],PKG,engine)["status"])
        self.assertFalse(analyze(guest,PKG,engine[:1])["shared_platform_faults"])
    def test_host_failure_is_not_guest_fatal(self):
        with TemporaryDirectory() as directory:
            root=Path(directory)
            (root/"boot.log").write_text("[CRASH] Signal 11 caught")
            self.assertEqual(host_runtime_failure(root,{"process_exit_before_cleanup":1},START)["signal"],11)
            self.assertIsNone(host_runtime_failure(root,{"process_exit_before_cleanup":None},START))
            self.assertIsNone(host_runtime_failure(root,{"process_exit_before_cleanup":1},START+"GAME_ADMISSION DONE"))
            (root/"boot.log").write_text("")
            self.assertIsNone(host_runtime_failure(root,{"process_exit_before_cleanup":-15},START))
            self.assertEqual(host_runtime_failure(root,{"process_exit_before_cleanup":-11},START)["signal"],11)
            (root/"boot.log").write_text(".NET Crash Report v1.0.0\nBuild: test\nsignal 11 (SIGSEGV)\n\n--- thread 0x1 (crashed) ---\n  #00 [0] Test.Main + 0x0 (token=0x1)\n")
            report=host_runtime_failure(root,{"process_exit_before_cleanup":-11},START)
            self.assertEqual(report["managed_reports"],["boot.log"])
            self.assertEqual(report["managed_top_frame"],"Test.Main")
    def test_guest_fatal_trap_and_unexplained_kill_are_distinct(self):
        guest=f"I/ActivityManager: Start proc 1209:{PKG}/u0a77 for next-top-activity\n"
        trap="F/libc( 1209): Fatal signal 5 (SIGTRAP), code 1 (TRAP_BRKPT), fault addr 0x1234 in tid 1209 (hwuiTask1), pid 1209 (hwuiTask1)"
        self.assertEqual(analyze(guest+trap,PKG)["status"],"FAIL_APP_CRASH")
        killed="I/Zygote: Process 1209 exited due to signal 9 (Killed)"
        self.assertIsNone(analyze(guest+killed,PKG)["status"])
    def test_batch_stops_backend_after_spontaneous_host_crash(self):
        self.assertTrue(stops_backend({"status":"BLOCKED_AT_HOST_RUNTIME"}))
        self.assertTrue(stops_backend({"status":"BLOCKED_AT_BOOT"}))
        self.assertFalse(stops_backend({"status":"FAIL_APP_CRASH"}))
        self.assertFalse(stops_backend({"status":"BLOCKED_AT_LAUNCH"}))
    def test_anr(self):
        self.assertEqual(analyze(f"ANR in {PKG}",PKG)["status"],"FAIL_APP_ANR")

class FrameParser(unittest.TestCase):
    def test_finite_surface_history_does_not_infer_frames_from_desired_time(self):
        raw = """GAME_ADMISSION SURFACE_LATENCY_SNAPSHOT_BEFORE
GAME_ADMISSION SURFACE_LATENCY_BEGIN SurfaceView[test.game/.Main](BLAST)#9
16666666
0 0 0
123 0 0
124 9223372036854775807 0
GAME_ADMISSION SURFACE_LATENCY_RC=0
GAME_ADMISSION SURFACE_LATENCY_END
"""
        h=parse_surface_latency(raw)
        self.assertEqual(h[0]["rows"],[(0,0,0),(123,0,0),(124,9223372036854775807,0)])
        self.assertEqual(h[0]["refresh_period_ns"],16666666)
        with TemporaryDirectory() as directory:
            path=Path(directory)/"runner.log"
            path.write_text(raw)
            report=save_surface_latency(path,Path(directory))
            self.assertEqual(report["status"],"DIAGNOSTIC_ONLY")
            self.assertEqual(report["samples"][0]["nonzero_desired_rows"],2)
            self.assertEqual(report["samples"][0]["completed_present_rows"],0)
            self.assertNotIn("fps",report)
    def test_statistics(self):
        r=calculate([10_000_000,20_000_000,30_000_000,80_000_000],0,100_000_000,60)
        self.assertEqual(r["count"],4)
        self.assertEqual(r["fps"],40)
        self.assertEqual(r["p50_ms"],10)
        self.assertEqual(r["p99_ms"],50)
        self.assertEqual(r["one_percent_low_fps"],20)
        self.assertIsNone(r["dropped_frames"])
    def test_invalid(self):
        for frames in ([1,1],[3,2],[0],[9223372036854775807],[101]):
            with self.subTest(frames=frames), self.assertRaises(ValueError):
                calculate(frames,0,100,60)

if __name__=="__main__":
    unittest.main()
