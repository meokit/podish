from dataclasses import asdict, replace
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from baking_joint_rank import joint_rank
from baking_replay import ARM_COMPARE_FALLBACK, Replay, arm_layouts
from gen_instruction_catalog import read_catalog
from operand_specialization_data import Operand, training_handlers


class CrossGuestReplayTests(unittest.TestCase):
    """Run the same toy instruction stream through both native binding projections."""

    @classmethod
    def setUpClass(cls):
        cls.handlers = {h.name: i for i, h in training_handlers(read_catalog(), {}).items()}

    def models(self, cases, records):
        # a and b differ only in an immediate. u has no selected binding.
        base = 0x91000000  # ADD X0, X0, #imm
        arm = {"a": base | (4 << 10), "b": base | (8 << 10), "u": 0xd4000001}
        profiles = {cid: {"version": 2, "blocks": [
            {"words": [arm[c] for c in ops], "count": count} for count, ops in blocks
        ]} for cid, blocks in records.items()}
        a = arm["a"]
        arm_pools = {"entries": [{"word": a, "count": 1}], "partials": [base],
                     "pairs": [{"first": a, "second": a, "count": 1}],
                     "sequences": [{"words": [a] * 3, "count": 1}]}
        replay = Replay(tuple(arm_pools), arm_pools, cases, profiles, True)
        yield "aarch64", replay, (0, 1, 2, 3), .23

        # SHL byte ptr [ECX + disp8], imm8 uses a valid dynamic-immediate shape.
        op_id = self.handlers["OpGroup2_EbIb"]
        shape = Operand(0x61, 0, 7, 4, 5, 3, 4)
        other = replace(shape, imm=8)
        opcode = {"a": (op_id, shape), "b": (op_id, other), "u": (0, None)}
        exact = dict(originalId=op_id, width=1, kind="wrapper", operands=[asdict(shape)])
        x86_pools = {"exact": [exact], "dynamic-imm": [
            {**exact, "slots": 1, "operands": [asdict(shape) | {"imm": None}]}
        ], "fusion": [
            {"sequence": [op_id] * n, "operands": [asdict(shape)] * n, "width": n} for n in (2, 3)
        ]}

        def blocks(path):
            for count, ops in records[path.parent.name]:
                yield count, [opcode[c] for c in ops]

        with patch("collect_baked_fusions.blocks", blocks):
            replay = Replay(tuple(x86_pools), x86_pools, cases, Path("captures"), False)
        yield "i386", replay, (0, 1, 2, 3), .26

    def test_longest_dispatch_and_scalar_fallback_are_exclusive(self):
        records = {"one": [(9, "aaaa")], "two": [(1, "abab")]}
        for guest, model, (exact, broad, pair, triple), broad_credit in self.models(
                [{"id": "one"}, {"id": "two"}], records):
            with self.subTest(guest=guest):
                all_rows = {exact, broad, pair, triple}
                gains = model.by_family(all_rows)
                # Triple consumes positions 0..2. Position 3 takes exactly one scalar binding.
                self.assertAlmostEqual(gains["one"], (2 + .35) / 4)
                self.assertAlmostEqual(gains["two"], (.35 + broad_credit) / 2)
                self.assertAlmostEqual(model.by_family({exact, pair})["one"], 2 / 4)
                self.assertAlmostEqual(model.score(all_rows), (gains["one"] + gains["two"]) / 2)

    def test_fixed_and_unmatched_instructions_count_in_family_denominator(self):
        cases = [{"id": "pack", "family": "gzip"}, {"id": "unpack", "family": "gzip"},
                 {"id": "edit", "family": "editor"}]
        # A no-hit block contributes to pack's denominator. Nine executions of
        # unpack must not make it nine times as influential as pack.
        records = {"pack": [(1, "aaau"), (2, "u")], "unpack": [(9, "aa")], "edit": [(100, "u")]}
        for guest, model, (_, _, pair, triple), _ in self.models(cases, records):
            with self.subTest(guest=guest):
                selected = {pair, triple}
                gains = model.by_family(selected)
                self.assertAlmostEqual(gains["gzip"], (2 / 6 + 1 / 2) / 2)
                self.assertEqual(gains["editor"], 0)
                self.assertAlmostEqual(model.score(selected), 5 / 24)


class ArmPartialReplayTests(unittest.TestCase):
    def test_builtin_compare_fusion_is_always_available_behind_baked_fusions(self):
        add, cmp, bne = 0x91000400, 0xf100041f, 0x54000041
        pools = {"entries": [{"word": cmp}], "partials": [],
                 "pairs": [{"first": cmp, "second": bne}],
                 "sequences": [{"words": [add, cmp, bne]}]}
        cases = [{"id": "arm"}]
        profiles = {"arm": {"version": 2, "blocks": [{"words": [add, cmp, bne], "count": 10}]}}
        replay = Replay(tuple(pools), pools, cases, profiles, True, model_arm_fallbacks=True)
        positions, = replay.layouts[0]
        self.assertEqual(positions[1], (1, ARM_COMPARE_FALLBACK, 0))
        for selected in (set(), {0}, {1}, {0, 1}):
            self.assertAlmostEqual(replay.score(selected), 0)
        self.assertAlmostEqual(replay.score({2}), 1 / 3)
        ranking = joint_rank(replay, [1, 1, 1], [1, 3], risk=0)
        self.assertEqual(ranking["cuts"], [1, 1])
        self.assertEqual(ranking["entries"][0]["id"], 2)
        self.assertAlmostEqual(ranking["stats"]["tier_values"][0], 1 / 3)

    def test_pair_masks_follow_exact_fusions_and_precede_scalar_bindings(self):
        first, second = 0x91000063, 0xb9400062  # add x3, x3, #imm; ldr w2, [x3, #imm]
        add, load = first | (1 << 10), second | (5 << 10)
        pools = {
            "entries": [{"word": add}],
            "partials": [second],
            "pairs": [
                {"first": add, "second": load},
                {"first": first, "second": load, "dynamic_mask": 1},
                {"first": add, "second": second, "dynamic_mask": 2},
                {"first": first, "second": second, "dynamic_mask": 3},
            ],
            "sequences": [{"words": [add, load, load]}],
        }
        ids = dict(entries=[1], partials=[2], pairs=[3, 4, 5, 6], sequences=[7])
        cases = [{"id": "a"}]
        block = [add, load, load] + [0xd503201f] * 29
        profiles = {"a": {"version": 2, "blocks": [{"words": block, "count": 2}]}}
        _, _, positions = next(arm_layouts(pools, ids, cases, profiles))
        self.assertEqual(positions[0], (7, 3, 4, 5, 6, 1))
        self.assertEqual(positions[1], (2,))
        self.assertEqual(len(positions), 32)


if __name__ == "__main__":
    unittest.main()
