"""Synthetic parser fixtures, not real Android or GPU evidence."""
import importlib.util
import json
from pathlib import Path
import unittest

spec=importlib.util.spec_from_file_location("surface_order", Path(__file__).with_name("run-android-surface-order-browser.py"))
probe=importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)


class LayerSampleTests(unittest.TestCase):
    def marker(self, rgba):
        return ("T+42 PROBE_LAYER_COLORS id=3 n=2 points="+json.dumps(probe.LAYER_POINTS)+
                " rgba="+json.dumps(rgba))

    def test_only_two_exact_background_controls_tag_candidate(self):
        sample=[probe.LAYER_TAG,probe.LAYER_TAG,[0,0,0,0],[0,0,0,255],
                probe.LAYER_TAG,probe.LAYER_TAG]
        result=probe.parse_layer_samples(self.marker(sample))
        self.assertTrue(result[0]["tagged_parent_candidate"])
        sample[0]=[0,0,0,255]
        self.assertFalse(probe.parse_layer_samples(self.marker(sample))[0]["tagged_parent_candidate"])

    def test_malformed_samples_are_ignored(self):
        self.assertEqual(probe.parse_layer_samples(self.marker([[0,0,0,255]])), [])
        self.assertEqual(probe.parse_layer_samples("PROBE_LAYER_COLORS id=3 n=1 points=[] rgba={}"), [])


if __name__=="__main__":
    unittest.main()
