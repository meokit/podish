"""Synthetic WGPUCAP metadata fixtures, not real GPU evidence."""
import json
from pathlib import Path
import tempfile
import unittest

from webgpu_inspector_capture import capture_metadata,capture_summary,checked_bundle


class CaptureTests(unittest.TestCase):
    def test_capture_metadata(self):
        meta={"tool":"webgpu_inspector","toolVersion":"test","schemaVersion":"1.1",
              "objects":{"1":{"type":"Device"}},"commands":[{"method":"draw"}],
              "validationErrors":[]}
        data=json.dumps(meta).encode()
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)/"test.wgpuc"
            path.write_bytes(f"WGPUCAP 1 {len(data)}\n".encode()+data+b"payload")
            self.assertEqual(capture_metadata(path),meta)
            self.assertEqual(capture_summary(path)["methods"],{"draw":1})
            path.write_bytes(b"WGPUCAP 1 20\n{}")
            with self.assertRaises(ValueError): capture_metadata(path)

    def test_reject_unpinned_bundle(self):
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)/"bundle.js"
            path.write_text("not the official bundle")
            with self.assertRaises(ValueError): checked_bundle(path)


if __name__=="__main__":
    unittest.main()
