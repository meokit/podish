"""Synthetic parser fixtures only; not compatibility evidence."""
import unittest
from run import classify, guest_script, CATALOG
from frame_metrics import calculate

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
    def test_service_exact_match(self):
        script=guest_script(CATALOG["games"][0],"native-angle")
        self.assertIn("grep -qx 'Service package: found'",script)
        self.assertIn("RUNNING_UNLOCKED",script)

class FrameParser(unittest.TestCase):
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
