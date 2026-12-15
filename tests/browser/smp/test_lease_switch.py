#!/usr/bin/env python3
"""Unit tests for the B23e lease-switch output and trace validator."""
from pathlib import Path
import sys
import unittest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import lease_switch as ls


def make_guest_output(vcpus):
    threads = vcpus * ls.THREADS_PER_CPU
    owner_tid = 100
    lines = []
    total = 0
    for index in range(threads):
        tid = 200 + index
        checksum = ls.expected_worker_checksum(index)
        total = (total + checksum) & ((1 << 64) - 1)
        lines.append(
            f"lease-switch-thread index={index} cpu={index % vcpus} tid={tid} checksum={checksum}")
    lines.append(
        f"lease-switch-ok cpus={vcpus} threads={threads} rounds={ls.ROUNDS} passes={ls.PASSES} "
        f"iterations={ls.ITERATIONS} checksum={total} owner_tid={owner_tid}")
    return "\n".join(lines) + "\n"


def pinned_pair(vcpus, cpu=0):
    indices = [cpu + slot * vcpus for slot in range(ls.THREADS_PER_CPU)]
    return 200 + indices[0], 200 + indices[1]


def switch_line(submission, lane, first_tid, next_tid, first_work, next_work):
    return (
        f"[vcpu-switch] submission={submission} lane={lane} first_tid={first_tid} "
        f"next_tid={next_tid} first_work={first_work} next_work={next_work}"
    )


class GuestOutputTests(unittest.TestCase):
    def test_valid_outputs(self):
        for vcpus in range(1, ls.MAX_CPUS + 1):
            guest = ls.validate_guest_output(make_guest_output(vcpus), vcpus)
            self.assertEqual(guest.cpus, vcpus)
            self.assertEqual(len(guest.workers), vcpus * ls.THREADS_PER_CPU)
            self.assertEqual(len(guest.worker_tids), len(guest.workers))

    def test_expected_checksums_are_nonzero(self):
        for index in range(ls.MAX_CPUS * ls.THREADS_PER_CPU):
            self.assertNotEqual(ls.expected_worker_checksum(index), 0)

    def test_rejects_duplicate_worker_tid(self):
        output = make_guest_output(2).replace("tid=201", "tid=200")
        with self.assertRaises(ValueError):
            ls.validate_guest_output(output, 2)

    def test_rejects_owner_tid_collision(self):
        output = make_guest_output(2).replace("tid=200", "tid=100")
        with self.assertRaises(ValueError):
            ls.validate_guest_output(output, 2)

    def test_rejects_wrong_cpu_placement(self):
        output = make_guest_output(2).replace("index=0 cpu=0", "index=0 cpu=1")
        with self.assertRaises(ValueError):
            ls.validate_guest_output(output, 2)

    def test_rejects_wrong_checksum_total(self):
        lines = make_guest_output(2).splitlines()
        lines[-1] = lines[-1].replace("checksum=", "checksum=1", 1)
        lines[-1] = lines[-1].replace("checksum=1", "checksum=", 1)
        # Change the recorded total while keeping the worker lines intact.
        summary = lines[-1]
        total = int(summary.split("checksum=")[1].split()[0]) + 1
        head = summary.split("checksum=")[0]
        tail = summary.split("checksum=")[1].split(" ", 1)[1]
        lines[-1] = f"{head}checksum={total} {tail}"
        with self.assertRaises(ValueError):
            ls.validate_guest_output("\n".join(lines), 2)

    def test_rejects_wrong_rounds_passes_and_iterations(self):
        output = make_guest_output(2).replace(f"rounds={ls.ROUNDS}", "rounds=7")
        with self.assertRaises(ValueError):
            ls.validate_guest_output(output, 2)
        output = make_guest_output(2).replace(f"passes={ls.PASSES}", "passes=1")
        with self.assertRaises(ValueError):
            ls.validate_guest_output(output, 2)
        output = make_guest_output(2).replace(f"iterations={ls.ITERATIONS}", "iterations=1")
        with self.assertRaises(ValueError):
            ls.validate_guest_output(output, 2)

    def test_rejects_wrong_worker_checksum(self):
        lines = make_guest_output(2).splitlines()
        lines[0] = lines[0].rsplit("checksum=", 1)[0] + "checksum=1"
        with self.assertRaises(ValueError):
            ls.validate_guest_output("\n".join(lines), 2)

    def test_rejects_missing_summary(self):
        lines = make_guest_output(2).splitlines()
        with self.assertRaises(ValueError):
            ls.validate_guest_output("\n".join(lines[:-1]), 2)


class SwitchTraceTests(unittest.TestCase):
    def guest(self, vcpus):
        return ls.validate_guest_output(make_guest_output(vcpus), vcpus)

    def test_extracts_multiline_chunks_and_ignores_summary_lines(self):
        lines = ls.extract_switch_lines([
            "diagnostic\n" + switch_line(1, 1, 200, 202, 10, 20),
            "console: " + switch_line(1, 1, 201, 203, 10, 20),
            "[vcpu-switch-summary] eligible=1 emitted=1 skipped=0",
            "[ready-leases] rounds=3 offered=4 claimed=2",
            "noise",
        ])
        self.assertEqual(len(lines), 2)
        self.assertTrue(lines[0].startswith("[vcpu-switch]"))
        self.assertTrue(lines[1].startswith("console: [vcpu-switch]"))

    def test_n1_requires_no_switch(self):
        guest = self.guest(1)
        report = ls.validate_switches([], guest, 1)
        self.assertEqual(report.rows, ())
        self.assertEqual(report.peer_lanes, ())

    def test_n1_validates_present_lane_zero_rows(self):
        guest = self.guest(1)
        row = switch_line(1, 0, *pinned_pair(1, 0), 5, 6)
        report = ls.validate_switches([row], guest, 1)
        self.assertEqual(len(report.rows), 1)

    def test_n2_to_n4_require_peer_proof(self):
        for vcpus in (2, 3, 4):
            guest = self.guest(vcpus)
            # Guest CPU 0 differs from physical lane 1; only same-CPU pinning matters.
            report = ls.validate_switches(
                [switch_line(1, 1, *pinned_pair(vcpus, 0), 5, 6)], guest, vcpus)
            self.assertEqual(report.peer_lanes, (1,))

    def test_rejects_missing_trace_for_multicore(self):
        with self.assertRaises(ValueError):
            ls.validate_switches([], self.guest(2), 2)

    def test_rejects_lane_zero_only(self):
        with self.assertRaises(ValueError):
            ls.validate_switches([switch_line(1, 0, *pinned_pair(2, 0), 5, 6)], self.guest(2), 2)

    def test_rejects_bad_rows(self):
        guest = self.guest(2)
        first, next_tid = pinned_pair(2, 0)
        other_cpu = pinned_pair(2, 1)[0]
        bad_rows = [
            "not a trace",
            switch_line(0, 1, first, next_tid, 1, 1),
            switch_line(1, 2, first, next_tid, 1, 1),
            switch_line(1, 1, first, first, 1, 1),
            switch_line(1, 1, 100, other_cpu, 1, 1),  # owner CPU 0 vs worker CPU 1
            switch_line(1, 1, first, 999, 1, 1),
            switch_line(1, 1, first, next_tid, 0, 1),
            switch_line(1, 1, first, next_tid, 1, 0),
            switch_line(1, 1, first, other_cpu, 1, 1),
            "[vcpu-switch] submission=1 lane=1 first_tid=200 next_tid=202 first_work=1 next_work=1 extra=0",
            "[vcpu-switch] submission=0x1 lane=1 first_tid=200 next_tid=202 first_work=1 next_work=1",
            "[vcpu-switch] submission=1 lane=1 first_tid=200 next_tid=202 first_work=-1 next_work=1",
        ]
        for row in bad_rows:
            with self.subTest(row=row), self.assertRaises(ValueError):
                ls.validate_switches([row], guest, 2)

    def test_rejects_duplicate_rows_and_submission_lane(self):
        guest = self.guest(2)
        row = switch_line(1, 1, *pinned_pair(2, 0), 5, 6)
        with self.assertRaises(ValueError):
            ls.validate_switches([row, row], guest, 2)
        with self.assertRaises(ValueError):
            ls.validate_switches(
                [row, switch_line(1, 1, *pinned_pair(2, 1), 5, 6)], guest, 2)

    def test_allows_same_submission_on_different_lanes(self):
        guest = self.guest(3)
        rows = [
            switch_line(7, 1, *pinned_pair(3, 0), 5, 6),
            switch_line(7, 2, *pinned_pair(3, 1), 7, 8),
        ]
        report = ls.validate_switches(rows, guest, 3)
        self.assertEqual(report.peer_lanes, (1, 2))

    def test_owner_incidental_row_valid_but_not_worker_proof(self):
        guest = self.guest(2)
        worker_cpu0 = pinned_pair(2, 0)[0]
        owner_row = switch_line(4, 0, worker_cpu0, 100, 105, 106)
        report = ls.validate_switches([owner_row], guest, 1)
        self.assertEqual(len(report.rows), 1)
        # An owner row on a peer lane is syntactically valid but not proof.
        owner_peer = switch_line(4, 1, worker_cpu0, 100, 105, 106)
        with self.assertRaises(ValueError):
            ls.validate_switches([owner_peer], guest, 2)
        # A separate worker-only peer row supplies the proof.
        worker_peer = switch_line(5, 1, *pinned_pair(2, 0), 7, 9)
        report = ls.validate_switches([owner_peer, worker_peer], guest, 2)
        self.assertEqual(report.peer_lanes, (1,))
        self.assertEqual(len(report.rows), 2)

    def test_rejects_same_task_in_multiple_lanes_of_one_submission(self):
        guest = self.guest(3)
        left = pinned_pair(3, 0)
        rows = [
            switch_line(5, 1, left[0], left[0] + 3, 5, 6),
            switch_line(5, 2, left[0] + 3, left[0], 7, 8),
        ]
        with self.assertRaises(ValueError):
            ls.validate_switches(rows, guest, 3)

    def test_rejects_more_than_two_samples_per_lane(self):
        guest = self.guest(2)
        pair = pinned_pair(2, 1)
        rows = [switch_line(1, 1, *pair, 1, 1),
                switch_line(2, 1, *pair, 1, 1),
                switch_line(3, 1, *pair, 1, 1)]
        with self.assertRaises(ValueError):
            ls.validate_switches(rows, guest, 2)

    def test_accepts_prefixed_console_trace_lines(self):
        guest_output = make_guest_output(2)
        row = switch_line(1, 1, *pinned_pair(2, 0), 5, 6)
        for prefix in ("console: ", "console.error: ", "[console] "):
            with self.subTest(prefix=prefix):
                guest, report = ls.validate_run_output(
                    guest_output + prefix + row + "\n", [prefix + row], 2)
                self.assertEqual(len(guest.workers), 2 * ls.THREADS_PER_CPU)
                self.assertEqual(len(report.rows), 1)

    def test_combines_guest_and_trace(self):
        guest_output = make_guest_output(2)
        trace = [switch_line(1, 1, *pinned_pair(2, 0), 5, 6)]
        guest, report = ls.validate_run_output(guest_output, trace, 2)
        self.assertEqual(len(guest.workers), 2 * ls.THREADS_PER_CPU)
        self.assertEqual(len(report.rows), 1)


if __name__ == "__main__":
    unittest.main()
