"""Synthetic WGPUCAP metadata fixtures, not real GPU evidence."""
import json
import importlib.util
from pathlib import Path
import tempfile
import unittest

from webgpu_inspector_capture import capture_metadata,capture_summary,checked_bundle

spec=importlib.util.spec_from_file_location("analyze",Path(__file__).with_name("analyze-webgpu-inspector.py"))
analyze=importlib.util.module_from_spec(spec)
spec.loader.exec_module(analyze)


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

    def test_texture_payload_alignment_and_row_pitch(self):
        # 96 RGBA pixels require 512-byte WebGPU row pitch.
        texture={"type":"Texture","width":96,"height":64,"format":"rgba8unorm",
                 "mipData":[{"__payloadId":0,"mipLevel":0}]}
        meta={"tool":"webgpu_inspector","objects":{"8":texture},"payloadTable":[[0,32768]]}
        data=json.dumps(meta).encode()
        prelude=f"WGPUCAP 1 {len(data)}\n".encode()+data
        payload=bytearray(32768)
        payload[(32*512+48*4):(32*512+48*4+4)]=bytes([19,43,79,255])
        payload[:4]=bytes([0,0,0,255])
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)/"test.wgpuc"
            path.write_bytes(prelude+b"\n"*((-len(prelude))%8)+payload)
            samples=analyze.texture_samples(path,meta)
            self.assertEqual(samples[0]["rgba"],[[19,43,79,255],[0,0,0,255]])


if __name__=="__main__":
    unittest.main()
