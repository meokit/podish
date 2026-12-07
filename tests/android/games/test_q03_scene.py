"""Synthetic protocol fixtures, never gameplay evidence."""
import json
from pathlib import Path
import tempfile
import unittest
import subprocess
from unittest.mock import patch

from PIL import Image

from q03_scene import (approval, command_line, guest_scene, latest_state, lifecycle, publish_command,
                       normalize_native_frame, region_matches, reviewed_image, HOME_MATCH, NativeScene)

REQUEST = {"game":"shattered","scene_id":"warrior-first-floor","step":1,
           "state":"app","image":"scene-01.png","sha256":"f"*64,"guest_size":[540,320]}


class ReviewProtocol(unittest.TestCase):
    def check(self, fields, state="app", backend="native-angle"):
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)/"approval.json"
            request={**REQUEST,"state":state}
            value={**request,"description":"Synthetic fixture",**fields}
            path.write_text(json.dumps(value))
            return approval(path,request,backend)

    def test_native_reviewed_tap_and_stale_or_outside_rejected(self):
        tap={"action":"tap","tap":[30,20],"target_box":[20,10,40,30]}
        self.assertIsNotNone(self.check(tap))
        self.assertIsNone(self.check({**tap,"step":0}))
        self.assertIsNone(self.check({**tap,"sha256":"e"*64}))
        self.assertIsNone(self.check({**tap,"tap":[40,20]}))
        self.assertIsNone(self.check({**tap,"tap":[True,20]}))
        self.assertIsNone(self.check(tap,state="home"))
        self.assertIsNotNone(self.check(tap,state="home",backend="browser-angle"))

    def test_lifecycle_actions_and_sample_only_in_correct_state(self):
        for action,state in (("home","app"),("reentry","home"),("sample","app")):
            self.assertIsNotNone(self.check({"action":action},state))
            wrong="home" if state=="app" else "app"
            self.assertIsNone(self.check({"action":action},wrong))
            self.assertIsNone(self.check({"action":action},state,"browser-angle"))
        self.assertIsNotNone(self.check({"action":"finish"},"home"))
        self.assertIsNotNone(self.check({"action":"refresh"},"app"))

    def test_text_seed_and_keys_are_bounded(self):
        good={"action":"text","text":"49301"}
        self.assertIsNotNone(self.check(good))
        for value in ("","123; am start","123456789012345678901","１２３"):
            self.assertIsNone(self.check({**good,"text":value}))
        self.assertIsNone(self.check(good,backend="browser-angle"))
        self.assertIsNotNone(self.check({"action":"key","key":"KEYCODE_ENTER"}))
        self.assertIsNone(self.check({"action":"key","key":"KEYCODE_HOME"}))

    def test_swipe_rejects_out_of_bounds_and_ambiguous_start(self):
        gesture={"action":"swipe","swipe":[200,319,200,275],"target_box":[190,305,211,320],"duration_ms":300}
        self.assertIsNotNone(self.check(gesture,backend="browser-angle"))
        for change in ({"swipe":[200,319,200,320]},{"duration_ms":1},{"target_box":[0,0,20,20]}):
            self.assertIsNone(self.check({**gesture,**change},backend="browser-angle"))

    def test_native_command_line_is_exact_and_not_arbitrary_shell(self):
        self.assertEqual(command_line(3,{"action":"tap","tap":[10,20]}),"3 tap 10 20\n")
        self.assertEqual(command_line(4,{"action":"home"}),"4 home\n")
        self.assertEqual(command_line(5,{"action":"text","text":"49301"}),"5 text 49301\n")
        with self.assertRaises(ValueError):
            command_line(6,{"action":"text","text":"12; rm -rf /"})


class LifecycleEvidence(unittest.TestCase):
    def test_latest_state_requires_complete_marker(self):
        log="GAME_ADMISSION Q03_STATE app 1\nGAME_ADMISSION Q03_STATE home 2\n"
        self.assertEqual(latest_state(log),("home",2))
        self.assertEqual(latest_state(log+"GAME_ADMISSION Q03_STATE app"),("home",2))
        self.assertEqual(latest_state(log+"GAME_ADMISSION Q03_STATE app 3\n"),("app",3))

    def test_pause_resume_requires_home_background_app_and_lifecycle_same_package(self):
        p="com.example.game"; component=p+"/.Main"
        log=f"""GAME_ADMISSION Q03_STATE app 1
GAME_ADMISSION Q03_LIFECYCLE_BASELINE_BEGIN
I/wm_on_resume_called( 1): [0,{component},INITIAL]
GAME_ADMISSION Q03_LIFECYCLE_BASELINE_END
GAME_ADMISSION Q03_STATE home 2
GAME_ADMISSION Q03_LIFECYCLE_BACKGROUND_BEGIN
I/wm_on_paused_called( 1): [0,{component},performPause]
I/wm_on_stop_called( 1): [0,{component},STOP_ACTIVITY_ITEM]
GAME_ADMISSION Q03_LIFECYCLE_BACKGROUND_END
GAME_ADMISSION Q03_STATE app 3
GAME_ADMISSION Q03_LIFECYCLE_REENTRY_BEGIN
I/wm_on_resume_called( 1): [0,{component},RESUME_ACTIVITY]
GAME_ADMISSION Q03_LIFECYCLE_REENTRY_END
"""
        result=lifecycle(log,p)
        self.assertTrue(result["pause_stop_and_reentry_evidenced"])
        self.assertFalse(lifecycle(log.replace("wm_on_stop_called","wm_other"),p)["pause_stop_and_reentry_evidenced"])
        self.assertFalse(lifecycle(log.replace("RESUME_ACTIVITY","INITIAL"),p)["pause_stop_and_reentry_evidenced"])
        self.assertFalse(lifecycle(log.replace(component,"other.pkg/.Main"),p)["pause_stop_and_reentry_evidenced"])
        self.assertFalse(lifecycle(log.replace("Q03_STATE home 2","Q03_STATE other 2"),p)["pause_stop_and_reentry_evidenced"])

    def test_home_component_full_and_short_forms(self):
        for component in ("com.android.launcher3/.Launcher","com.android.launcher3/com.android.launcher3.Launcher"):
            for observed in ("com.android.launcher3/.Launcher","com.android.launcher3/com.android.launcher3.Launcher"):
                result=subprocess.run(["sh","-c",HOME_MATCH+'\nq03_component_matches "$1" "$2"',"test",
                                     component,"mCurrentFocus=Window{42 u0 "+observed+"}"],capture_output=True)
                self.assertEqual(result.returncode,0)
        result=subprocess.run(["sh","-c",HOME_MATCH+'\nq03_component_matches "$1" "$2"',"test",
                               "com.android.launcher3/.Launcher","Window{other com.android.launcher3/.LauncherOther}"])
        self.assertNotEqual(result.returncode,0)

    def test_guest_scene_real_native_commands_and_browser_observed_reentry(self):
        native=guest_scene("native-angle",15,60,3,sampler="q03_sample() { :; }")
        browser=guest_scene("browser-angle",15,60,3,sampler="q03_sample() { :; }")
        self.assertIn('input keyevent KEYCODE_HOME',native)
        self.assertIn('am start -W --user 0 -n "$PACKAGE/$ACTIVITY"',native)
        self.assertIn('q03_sample 15 60 3',native)
        self.assertIn('q03_lifecycle_snapshot BACKGROUND',browser)
        self.assertIn('q03_sample 15 60 3',browser)
        self.assertNotIn('input keyevent KEYCODE_HOME',browser)
        self.assertNotIn('am start -W',browser)


class ScheduledBrowserLifecycle(unittest.TestCase):
    def test_opt_in_requires_bounded_browser_configuration(self):
        default=guest_scene("browser-angle",1,1,1,sampler="q03_sample() { :; }")
        self.assertNotIn("Q03_SCHEDULED_HOME_BEGIN",default)
        self.assertNotIn("input keyevent KEYCODE_HOME",default)
        opted=guest_scene("browser-angle",1,1,1,sampler="q03_sample() { :; }",
                          scheduled_home_heartbeat=60,scheduled_home_hold_seconds=30)
        self.assertIn("Q03_SCHEDULED_HOME_BEGIN",opted)
        self.assertIn("input keyevent KEYCODE_HOME",opted)
        self.assertIn('am start -W --user 0 -n "$PACKAGE/$ACTIVITY"',opted)
        for backend,tick,hold in [("native-angle",60,30),("browser-angle",0,30),
                                  ("browser-angle",301,30),("browser-angle",60,1)]:
            with self.assertRaises(ValueError):
                guest_scene(backend,1,1,1,"q03_sample() { :; }",
                            scheduled_home_heartbeat=tick,scheduled_home_hold_seconds=hold)

    def exercise(self,initial="app",home_rc=0,pause=True,stop=True,reentry_rc=0,
                 resume=True,baseline=True,sample_before=False,sample_focus="app",sample_rc=0):
        # Mock current focus, real Android command transport, and callback
        # availability; execute the same shell scheduling logic as guest.
        script=guest_scene("browser-angle",1,1,1,"q03_sample() { :; }",
                           scheduled_home_heartbeat=10,scheduled_home_hold_seconds=20,
                           sample_before_scheduled_home=sample_before)
        # Extract only scheduled helper text from the injected guest script.
        schedule=script.split("# BEGIN Q03 SCHEDULED BROWSER LIFECYCLE",1)[1].split(
            "# END Q03 SCHEDULED BROWSER LIFECYCLE",1)[0]
        with tempfile.TemporaryDirectory() as temp:
            base=Path(temp)/"BASELINE"
            if baseline:
                base.write_text("I wm_on_resume_called: com.example.Game\n")
            harness=f'''
emit() {{ printf '%s\\n' "$*"; }}
sleep() {{ :; }}
q03_activity_snapshot() {{ q03_state="$mock_state"; }}
q03_new_event() {{
    case "$2" in
        wm_on_paused_called) return {0 if pause else 1} ;;
        wm_on_stop_called) return {0 if stop else 1} ;;
        wm_on_resume_called) return {0 if resume else 1} ;;
        *) return 1 ;;
    esac
}}
timeout() {{
    shift
    printf 'MOCK %s\\n' "$*"
    case "$1" in
        input) mock_state=home; return {home_rc} ;;
        am) mock_state=app; return {reentry_rc} ;;
    esac
}}
q03_sample() {{
    printf 'MOCK sample %s\\n' "$*"
    mock_state={sample_focus}
    return {sample_rc}
}}
PACKAGE=com.example
ACTIVITY=com.example.Game
q03_scene_lifecycle_dir='{temp}'
q03_home_component=com.home/.Main
q03_background_seen=false
q03_reentered=false
q03_lifecycle_valid=false
q03_sampled=false
mock_state={initial}
q03_state=$mock_state
{schedule}
q03_tick=10
q03_scheduled_step
q03_tick=11
q03_state=$mock_state
if [ "$q03_state" = home ]; then
    q03_scheduled_hold
    q03_background_seen=true
fi
q03_scheduled_step
q03_tick=12
q03_state=$mock_state
if [ "$q03_state" = app ] && [ "$q03_background_seen" = true ]; then
    q03_reentered=true
    q03_lifecycle_valid={'true' if resume else 'false'}
fi
q03_scheduled_step
printf 'SAMPLED %s\\n' "$q03_sampled"
'''
            return subprocess.run(["sh","-c",harness],capture_output=True,text=True,check=True).stdout

    def test_complete_requires_real_home_hold_reentry_and_callbacks(self):
        log=self.exercise()
        self.assertIn("MOCK input keyevent KEYCODE_HOME",log)
        self.assertIn("Q03_SCHEDULED_HOME_RC 0",log)
        self.assertIn("Q03_SCHEDULED_HOME_HOLD_BEGIN 20",log)
        self.assertIn("MOCK am start -W --user 0 -n com.example/com.example.Game",log)
        self.assertIn("Q03_SCHEDULED_REENTRY_RC 0",log)
        self.assertIn("Q03_SCHEDULED_COMPLETE",log)

    def test_no_home_on_wrong_focus_or_missing_baseline(self):
        for kwargs in ({"initial":"other"},{"baseline":False}):
            log=self.exercise(**kwargs)
            self.assertNotIn("MOCK input",log)
            self.assertNotIn("MOCK am",log)
            self.assertIn("Q03_SCHEDULED_BLOCKED",log)

    def test_failed_home_or_callbacks_prevents_reentry(self):
        for kwargs in ({"home_rc":1},{"pause":False},{"stop":False}):
            log=self.exercise(**kwargs)
            self.assertNotIn("MOCK am",log)
            self.assertNotIn("Q03_SCHEDULED_COMPLETE",log)
            self.assertIn("Q03_SCHEDULED_BLOCKED",log)

    def test_failed_reentry_or_resume_prevents_complete(self):
        for kwargs in ({"reentry_rc":1},{"resume":False}):
            log=self.exercise(**kwargs)
            self.assertIn("MOCK am",log)
            self.assertNotIn("Q03_SCHEDULED_COMPLETE",log)
            self.assertIn("Q03_SCHEDULED_BLOCKED",log)

    def test_sample_before_home_requires_opt_in_scheduled_browser(self):
        with self.assertRaises(ValueError):
            guest_scene("browser-angle",1,1,1,"q03_sample() { :; }",
                        sample_before_scheduled_home=True)
        default=guest_scene("browser-angle",1,1,1,"q03_sample() { :; }",
                            scheduled_home_heartbeat=60)
        self.assertNotIn("Q03_SCHEDULED_PRE_HOME_SAMPLE_BEGIN",default)

    def test_sample_before_home_runs_once_and_preserves_command_order(self):
        log=self.exercise(sample_before=True)
        self.assertEqual(log.count("MOCK sample 1 1 1"),1)
        self.assertLess(log.index("MOCK sample 1 1 1"),log.index("MOCK input keyevent KEYCODE_HOME"))
        self.assertIn("Q03_SCHEDULED_PRE_HOME_SAMPLE_RC 0",log)
        self.assertIn("Q03_SCHEDULED_COMPLETE",log)
        self.assertIn("SAMPLED true",log)
        pre=guest_scene("browser-angle",1,1,1,"q03_sample() { :; }",
                        scheduled_home_heartbeat=60,sample_before_scheduled_home=True)
        self.assertNotIn("emit Q03_REENTRY_SAMPLE_BEGIN",pre)

    def test_sample_before_home_focus_lost_blocks_home(self):
        log=self.exercise(sample_before=True,sample_focus="other")
        self.assertIn("MOCK sample",log)
        self.assertNotIn("MOCK input",log)
        self.assertNotIn("MOCK am",log)
        self.assertIn("Q03_SCHEDULED_BLOCKED pre_home_sample_focus_lost",log)

    def test_unavailable_sample_kept_separate_from_lifecycle(self):
        log=self.exercise(sample_before=True,sample_rc=1)
        self.assertIn("Q03_SCHEDULED_PRE_HOME_SAMPLE_RC 1",log)
        self.assertIn("Q03_SCHEDULED_COMPLETE",log)
        self.assertEqual(log.count("MOCK sample"),1)


class NativeController(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory()
        self.root=Path(self.temp.name)
        self.mailbox=self.root/"mailbox.txt"
        game={"id":"shattered","scene":{"id":"warrior-first-floor"}}
        self.scene=NativeScene(self.root,game,"native-angle",self.mailbox)

    def tearDown(self):
        self.temp.cleanup()

    def picture(self,name):
        path=self.root/name
        image=Image.new("RGB",(540,320),(5,6,7))
        image.save(path)
        return path

    def review(self,**fields):
        path=self.root/f"scene-{self.scene.step:02d}.approval.json"
        path.write_text(json.dumps({**self.scene.request,"description":"Synthetic fixture",**fields}))

    def test_finish_rc_not_assumed(self):
        first="GAME_ADMISSION Q03_STATE app 1\n"
        self.scene.hook(first,self.picture)
        self.review(action="finish")
        self.scene.hook(first,self.picture)
        self.assertEqual((self.root/"mailbox.00.txt").read_text(),"0 finish\n")
        self.assertFalse(self.scene.finished)
        self.scene.hook(first+"GAME_ADMISSION Q03_ACTION_BEGIN 0 finish\nGAME_ADMISSION Q03_ACTION_END 0 0\n",self.picture)
        self.assertTrue(self.scene.finished)

    def test_other_focus_invalidates_approval(self):
        first="GAME_ADMISSION Q03_STATE app 1\n"
        self.scene.hook(first,self.picture)
        self.review(action="home")
        self.scene.hook(first+"GAME_ADMISSION Q03_STATE other 2\n",self.picture)
        self.assertFalse(list(self.root.glob("mailbox.*.txt")))
        self.scene.hook(first+"GAME_ADMISSION Q03_STATE other 2\nGAME_ADMISSION Q03_STATE app 3\n",self.picture)
        self.assertEqual(self.scene.request["step"],1)
        self.assertFalse(list(self.root.glob("mailbox.*.txt")))

    def test_each_approved_step_gets_an_immutable_unique_command_slot(self):
        log="GAME_ADMISSION Q03_STATE app 1\n"
        self.scene.hook(log,self.picture)
        self.review(action="tap",tap=[10,20],target_box=[5,15,15,25])
        self.scene.hook(log,self.picture)
        first=self.root/"mailbox.00.txt"
        self.assertEqual(first.read_text(),"0 tap 10 20\n")
        identity=first.stat().st_ino
        log+="GAME_ADMISSION Q03_ACTION_BEGIN 0 tap\nGAME_ADMISSION Q03_ACTION_END 0 0\nGAME_ADMISSION Q03_STATE app 2\n"
        self.scene.hook(log,self.picture)
        self.review(action="tap",tap=[20,30],target_box=[15,25,25,35])
        self.scene.hook(log,self.picture)
        second=self.root/"mailbox.01.txt"
        self.assertEqual(second.read_text(),"1 tap 20 30\n")
        self.assertEqual(first.stat().st_ino,identity)
        self.assertEqual(first.read_text(),"0 tap 10 20\n")
        self.assertNotEqual(first.stat().st_ino,second.stat().st_ino)
        self.assertFalse(self.mailbox.exists())

    def test_guest_scans_distinct_steps_and_rejects_wrong_slot_id(self):
        # Exercise the real guest mailbox shell with mock input/evidence functions.
        # This tests protocol framing, never claims guest/game compatibility.
        for name,content in [("01","1 tap 10 20\n"),("02","2 tap 20 30\n"),
                             ("03","99 tap 30 40\n"),("04","4 key KEYCODE_ENTER\n"),
                             ("05","5 finish\n")]:
            (self.root/f"q03-scene-command.{name}.txt").write_text(content)
        command_script=Path(__file__).with_name("q03-native-command.sh").read_text()
        command_script=command_script.replace("/podish-desktop/",str(self.root)+"/").replace("@SAMPLE@",":")
        harness='''emit() { printf '%s\\n' "$*"; }
q03_activity_snapshot() { q03_state=app; }
timeout() { shift; printf 'MOCK %s\\n' "$*"; }
sleep() { :; }
q03_last=-1
for tick in 1 2 3 4 5 6; do
'''+command_script+'\ndone\n'
        proc=subprocess.run(["sh","-c",harness],capture_output=True,text=True,check=True)
        self.assertEqual([line for line in proc.stdout.splitlines() if line.startswith("MOCK ")],
                         ["MOCK input tap 10 20","MOCK input tap 20 30","MOCK input keyevent KEYCODE_ENTER"])
        self.assertIn("Q03_ACTION_END 5 0",proc.stdout)
        self.assertNotIn("Q03_ACTION_BEGIN 99",proc.stdout)

    def test_missing_guest_begin_is_bounded_transport_failure_no_reissue(self):
        log="GAME_ADMISSION Q03_STATE app 1\n"
        self.scene.hook(log,self.picture)
        self.review(action="home")
        with patch("q03_scene.time.monotonic",return_value=100):
            self.scene.hook(log,self.picture)
        slot=self.root/"mailbox.00.txt"
        original_inode=slot.stat().st_ino
        with patch("q03_scene.time.monotonic",return_value=1000):
            self.scene.hook(log+"GAME_ADMISSION Q03_STATE app 2\n",self.picture)
        self.assertEqual(self.scene.transport_failure["stage"],"no_guest_begin")
        self.assertEqual(slot.stat().st_ino,original_inode)
        self.assertEqual(len(list(self.root.glob("mailbox.*.txt"))),1)
        self.assertFalse(self.scene.finished)

    def test_guest_begin_without_end_is_not_an_accepted_action(self):
        log="GAME_ADMISSION Q03_STATE app 1\n"
        self.scene.hook(log,self.picture)
        self.review(action="home")
        with patch("q03_scene.time.monotonic",return_value=100):
            self.scene.hook(log,self.picture)
        log+="GAME_ADMISSION Q03_ACTION_BEGIN 0 home\n"
        with patch("q03_scene.time.monotonic",return_value=101):
            self.scene.hook(log,self.picture)
        with patch("q03_scene.time.monotonic",return_value=1000):
            self.scene.hook(log,self.picture)
        self.assertEqual(self.scene.transport_failure["stage"],"guest_begin_without_end")
        self.assertNotIn("guest_rc",self.scene.actions[-1])

    def test_existing_slot_cannot_be_overwritten(self):
        slot=publish_command(self.mailbox,2,{"action":"home"})
        inode=slot.stat().st_ino
        with self.assertRaises(FileExistsError):
            publish_command(self.mailbox,2,{"action":"reentry"})
        self.assertEqual(slot.read_text(),"2 home\n")
        self.assertEqual(slot.stat().st_ino,inode)

    def test_ack_end_without_begin_is_protocol_failure_not_success(self):
        log="GAME_ADMISSION Q03_STATE app 1\n"
        self.scene.hook(log,self.picture)
        self.review(action="finish")
        self.scene.hook(log,self.picture)
        self.scene.hook(log+"GAME_ADMISSION Q03_ACTION_END 0 0\n",self.picture)
        self.assertEqual(self.scene.transport_failure["stage"],"invalid_guest_ack_order")
        self.assertFalse(self.scene.finished)


class NativeFrame(unittest.TestCase):
    def test_exact_known_native_geometry_crop_and_hash(self):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp);raw=root/"raw.png";out=root/"scene.png"
            image=Image.new("RGB",(1080,704),(200,0,0));image.paste((0,200,0),(0,64,1080,704));image.save(raw)
            self.assertTrue(normalize_native_frame(raw,out))
            with Image.open(out) as im:
                self.assertEqual(im.size,(540,320));self.assertEqual(im.getpixel((0,0)),(0,200,0))
            import hashlib
            request={**REQUEST,"image":out.name,"sha256":hashlib.sha256(out.read_bytes()).hexdigest()}
            self.assertTrue(reviewed_image(root,request))
            image=Image.new("RGB",(1080,700));image.save(raw)
            self.assertFalse(normalize_native_frame(raw,out))
            image=Image.new("RGB",(540,320),(0,0,0));image.save(out)
            self.assertFalse(reviewed_image(root,request))

    def test_pixel_region_must_still_match(self):
        with tempfile.TemporaryDirectory() as temp:
            a=Path(temp)/"a.png";b=Path(temp)/"b.png"
            image=Image.new("RGB",(540,320));image.save(a)
            image.putpixel((20,20),(255,255,255));image.save(b)
            self.assertFalse(region_matches(a,b,[10,10,30,30]))
            self.assertTrue(region_matches(a,b,[30,30,50,50]))


if __name__=="__main__":
    unittest.main()
