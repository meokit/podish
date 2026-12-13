import unittest

from cache_trace import BATCH, COMPACT_DECODE, COMPILE, DECODE, INCREMENTAL, LOCAL, MEMBER, OVERFLOW, PEER, RECLAIM, RECORD, summarize


def event(kind, lane=1, mmu=10, generation=0, pc=100, digest=42, value=16):
    return RECORD.pack(pc, digest, mmu, generation, value, kind * 256 + lane)


class CacheTraceTests(unittest.TestCase):
    def test_compilation_scopes_and_replay(self):
        rows = [
            event(COMPILE), event(COMPILE), event(COMPILE, pc=200),
            event(COMPILE, mmu=20), event(COMPILE, lane=2),
            event(PEER, digest=123), event(COMPILE, digest=123),
            event(COMPILE, generation=1), event(COMPILE, generation=1, value=48),
            # The owner's buffer may arrive after the worker's.
            event(RECLAIM),
        ]
        result = summarize(b''.join(rows))
        c = result['counts']['compile']
        self.assertEqual((c['total'], c['distinct_modules'], c['cross_lane_extra'], c['repeat_local']), (8, 2, 1, 5))
        self.assertEqual((c['repeat_site'], c['new_pc'], c['new_mmu']), (3, 1, 1))
        self.assertEqual((c['same_block'], c['other_block'], c['after_global']), (2, 1, 1))
        self.assertEqual(c['lru_256'], 6)
        self.assertEqual(result['victims']['10']['reinstalled'], 1)

    def test_overflow_and_global_precedence(self):
        rows = [event(COMPILE), event(COMPILE, generation=1), event(COMPILE, generation=3),
                event(OVERFLOW, pc=1025, digest=0), event(OVERFLOW, generation=1, pc=4100, digest=1),
                event(RECLAIM, generation=2)]
        counts = summarize(b''.join(rows))['counts']
        self.assertEqual(counts['compile']['after_overflow'], 1)
        self.assertEqual(counts['compile']['after_global'], 1)
        self.assertEqual(counts['overflow']['no_match_bytes'], 16)
        self.assertEqual(counts['gaps']['above_4096'], 1)

    def test_local_reuse_is_an_install_but_not_a_compile(self):
        rows = [event(COMPILE), event(LOCAL), event(LOCAL, generation=1),
                event(RECLAIM), event(PEER, lane=2), event(LOCAL, lane=2)]
        result = summarize(b''.join(rows))
        self.assertEqual(result['counts']['compile']['total'], 1)
        self.assertEqual(result['counts']['local']['same_block'], 2)
        self.assertEqual(result['counts']['local']['after_global'], 1)
        self.assertEqual(result['victims']['10']['reinstalled'], 1)

    def test_incremental_invalidation_keeps_generation(self):
        rows = [event(COMPILE), event(INCREMENTAL, pc=9000, digest=6 << 32),
                event(INCREMENTAL, pc=4500, digest=(4 << 32) + 1), event(LOCAL)]
        counts = summarize(b''.join(rows))['counts']
        self.assertEqual(counts['incremental']['max_gap'], 9000)
        self.assertEqual(counts['incremental']['no_match'], 1)
        self.assertEqual(counts['incremental']['pages_scanned'], 10)
        self.assertEqual(counts['incremental']['pages_invalidated'], 1)
        self.assertEqual(counts['local']['same_block'], 1)

    def test_compact_layout_accounts_for_alignment_and_legacy_events(self):
        counts = summarize(event(DECODE, value=112) + event(COMPACT_DECODE, value=(5 << 16) | 96))['counts']
        self.assertEqual(counts['layout'], dict(samples=1, slots=5, previous_bytes=112,
                                                compact_bytes=96, padding_bytes=4))
        self.assertEqual(counts['decode']['bytes_1'], 208)
        with self.assertRaises(ValueError):
            summarize(event(COMPACT_DECODE, value=(5 << 16) | 92))

    def test_owner_and_sample(self):
        rows = [event(DECODE, 0), event(DECODE, 1), event(DECODE, 1, generation=1),
                event(RECLAIM, 1), event(BATCH, 0, digest=2), event(MEMBER, 0), event(MEMBER, 0, generation=1)]
        counts = summarize(b''.join(rows))['counts']
        self.assertEqual(counts['decode']['sites_in_2_caches'], 1)
        self.assertEqual(counts['decode']['after_global'], 1)
        self.assertEqual(counts['member']['other_reset'], 1)
        with self.assertRaises(ValueError):
            summarize(b''.join(rows[:-1]))


if __name__ == '__main__':
    unittest.main()
