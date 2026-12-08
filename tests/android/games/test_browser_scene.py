"""Synthetic operator approval guard tests, not actual game evidence."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from PIL import Image

spec=importlib.util.spec_from_file_location("browser_scene",Path(__file__).with_name("run-browser-scene.py"))
scene=importlib.util.module_from_spec(spec)
spec.loader.exec_module(scene)


class BrowserSceneTests(unittest.TestCase):
    def test_explicit_scene_step_limit_keeps_defaults_and_bounds(self):
        self.assertEqual(scene.scene_step_limit(False),16)
        self.assertEqual(scene.scene_step_limit(True),64)
        self.assertEqual(scene.scene_step_limit(False,32),32)
        for value in (0,65,-1,True,1.5):
            with self.subTest(value=value), self.assertRaises(ValueError):
                scene.scene_step_limit(False,value)

    def test_review_must_match_request_and_target_bounds(self):
        request={"game":"shattered","scene_id":"test","step":0,"image":"test.png",
                 "sha256":"abc","guest_size":[960,540]}
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)/"approval.json"
            value={**request,"action":"tap","description":"Test only","tap":[20,20],"target_box":[10,10,30,30]}
            path.write_text(json.dumps(value))
            self.assertEqual(scene.approval(path,request),value)
            path.write_text(json.dumps({**value,"sha256":"different"}))
            self.assertIsNone(scene.approval(path,request))
            path.write_text(json.dumps({**value,"tap":[31,20]}))
            self.assertIsNone(scene.approval(path,request))
            refresh={**request,"action":"refresh","description":"Wait for a loading scene"}
            path.write_text(json.dumps(refresh))
            self.assertEqual(scene.approval(path,request),refresh)

    def test_browser_geometry_does_not_accept_legacy_size(self):
        from browser_geometry import BROWSER_SIZE, browser_guest_geometry
        self.assertEqual(BROWSER_SIZE,(960,540))
        shell = """[ "$(wm size)" = 'Physical size: 540x320' ] && [ "$x" -lt 540 ] && [ "$y" -lt 320 ]"""
        self.assertEqual(browser_guest_geometry(shell),
                         """[ "$(wm size)" = 'Physical size: 960x540' ] && [ "$x" -lt 960 ] && [ "$y" -lt 540 ]""")
        with tempfile.TemporaryDirectory() as temp:
            a,b=Path(temp)/"a.png",Path(temp)/"b.png"
            for path in (a,b):
                Image.new("RGB",(540,320)).save(path)
            self.assertFalse(scene.region_matches(a,b,[0,0,30,30]))

    def test_changed_target_rejects_touch(self):
        with tempfile.TemporaryDirectory() as temp:
            a,b=Path(temp)/"a.png",Path(temp)/"b.png"
            im=Image.new("RGB",(960,540),(10,20,30));im.save(a)
            im.putpixel((100,100),(30,40,50));im.save(b)
            self.assertTrue(scene.region_matches(a,b,[0,0,30,30]))
            self.assertFalse(scene.region_matches(a,b,[90,90,110,110]))


if __name__=="__main__":
    unittest.main()
