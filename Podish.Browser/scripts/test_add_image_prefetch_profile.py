import unittest

from add_image_prefetch_profile import add_profile, trace_from


class ProfileTest(unittest.TestCase):
    def setUp(self):
        self.path = "blobs/a.tar"
        self.hashes = [f"{i:064x}" for i in range(140)]
        self.sidecar = {"version": 1, "blockSize": 1 << 20,
                        "layers": [{"blob": {"path": self.path, "blocks": self.hashes}}]}
        self.trace = [[self.path, i, digest] for i, digest in enumerate(self.hashes)]

    def test_order_limit_and_dedupe(self):
        trace = [self.trace[3], self.trace[3], self.trace[1], *self.trace]
        self.assertEqual(add_profile(self.sidecar, trace, "gcc", 3), 3)
        self.assertEqual(self.sidecar["prefetchProfiles"]["gcc"],
                         [self.trace[3], self.trace[1], self.trace[0]])

    def test_stale_trace_rejected_even_after_limit(self):
        with self.assertRaises(ValueError):
            add_profile(self.sidecar, [self.trace[0], [self.path, 1, self.hashes[0]]], "bad", 1)
        self.assertNotIn("prefetchProfiles", self.sidecar)

    def test_select_only_successful_training_case(self):
        results = {"cases": [{"name": "cold", "status": "pass",
                              "page": {"cache": {"demandTrace": self.trace}}}]}
        self.assertEqual(trace_from(results, "cold"), self.trace)
        with self.assertRaises(ValueError):
            trace_from(results, "warm")


if __name__ == "__main__":
    unittest.main()
