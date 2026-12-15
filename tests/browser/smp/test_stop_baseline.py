import copy
import os
from pathlib import Path
import sys
import unittest
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import stop_baseline as sb


def make_guest_output(cpus, native_exercise=False):
    control_total, service_total, seek_hash = sb.expected_totals(cpus)
    final_offset = sb.service_offset(sb.SERVICE_ROUNDS)
    lines = [
        f"stop-baseline-hello cpus={cpus} control_rounds={sb.CONTROL_ROUNDS} "
        f"control_steps={sb.CONTROL_STEPS} service_rounds={sb.SERVICE_ROUNDS} "
        f"service_steps={sb.SERVICE_STEPS} file_bytes={sb.FILE_BYTES}",
    ]
    for cpu in range(cpus):
        lines.append(f"stop-baseline-participant cpu={cpu} tid={100 + cpu}")
    for cpu in range(cpus):
        checksum = sb.expected_phase_checksum(cpu, 0, sb.CONTROL_ROUNDS, sb.CONTROL_STEPS)
        lines.append(f"stop-baseline-control cpu={cpu} rounds={sb.CONTROL_ROUNDS} "
                     f"progress={sb.CONTROL_ROUNDS} checksum={checksum:016x}")
    for cpu in range(1, cpus):
        checksum = sb.expected_phase_checksum(cpu, 1, sb.SERVICE_ROUNDS, sb.SERVICE_STEPS)
        lines.append(f"stop-baseline-service-worker cpu={cpu} rounds={sb.SERVICE_ROUNDS} "
                     f"progress={sb.SERVICE_ROUNDS} checksum={checksum:016x}")
    lines.append(f"stop-baseline-service-owner cpu=0 service_calls={sb.SERVICE_ROUNDS} "
                 f"final_offset={final_offset} seek_checksum={seek_hash:016x}")
    lines.append(f"stop-baseline-ok cpus={cpus} participants={cpus} "
                 f"control_rounds={sb.CONTROL_ROUNDS} service_rounds={sb.SERVICE_ROUNDS} "
                 f"lseek_calls={sb.SERVICE_ROUNDS + 2} lseek_final={final_offset} "
                 f"lseek_checksum={seek_hash:016x} control_checksum={control_total:016x} "
                 f"service_checksum={service_total:016x}")
    if native_exercise:
        sysinfo_hash = sb.expected_sysinfo_checksum()
        lines.append(f"stop-baseline-native-exercise-owner cpu=0 calls={sb.SERVICE_ROUNDS} "
                     f"rounds={sb.SERVICE_ROUNDS} progress={sb.SERVICE_ROUNDS} mem_unit=1 "
                     f"sysinfo_checksum={sysinfo_hash:016x}")
        for cpu in range(1, cpus):
            checksum = sb.expected_phase_checksum(cpu, 2, sb.SERVICE_ROUNDS, sb.SERVICE_STEPS)
            lines.append(f"stop-baseline-native-exercise-worker cpu={cpu} rounds={sb.SERVICE_ROUNDS} "
                         f"progress={sb.SERVICE_ROUNDS} checksum={checksum:016x}")
    return "\n".join(lines) + "\n"


def valid_profile(vcpus=2):
    rows = [
        {"nr": 62, "reason": "other", "calls": 64, "owner_us": 100, "join_us": 10,
         "pending": 0, "driver": 0},
        {"nr": 62, "reason": "solo", "calls": 2, "owner_us": 5, "join_us": 0,
         "pending": 0, "driver": 0},
        {"nr": 113, "reason": "direct", "calls": 3, "owner_us": 0, "join_us": 0,
         "pending": 0, "driver": 0},
    ]
    rounds = {"rounds": 64, "joined_us": 10, "unserved": 0, "stale_faults": 0,
              "pending_returns": 1, "urgent_drains": 1}
    summary = {
        "vcpus": vcpus, "svc_deferred": 64, "rust_clocks": 3,
        "rust_identity": 0, "rust_queries": 0, "rust_futex": 0, "rust_fd": 0,
        "rust_dups": 0, "rust_closes": 0, "rust_preads": 0, "rust_reads": 0,
    }
    return rows, rounds, summary


def make_console_log(rows, rounds, summary, vcpus=2):
    lines = []
    for row in rows:
        if row["reason"] == "direct":
            lines.append(
                f"[browser-svc] nr={row['nr']} reason=direct calls={row['calls']} "
                "owner_us=0 join_us=0 pending=0 driver=0")
        else:
            lines.append(
                f"[browser-svc] nr={row['nr']} reason={row['reason']} calls={row['calls']} "
                f"owner_us={row['owner_us']} join_us={row['join_us']} "
                f"pending={row['pending']} driver={row['driver']}")
    lines.append(
        f"[browser-svc-rounds] rounds={rounds['rounds']} joined_us={rounds['joined_us']} "
        f"unserved={rounds['unserved']} stale_faults={rounds['stale_faults']}")
    lines.append(
        f"[browser-svc-owner] pending_returns={rounds['pending_returns']} "
        f"urgent_drains={rounds['urgent_drains']}")
    tokens = " ".join(f"{key}={value}" for key, value in summary.items() if key != "vcpus")
    lines.append(f"[browser-smp] repeated=10 migrations=0 {tokens}")
    for lane in range(vcpus):
        lines.append(f"[browser-smp] lane={lane} jit_installed")
    return lines


class GuestOutputTests(unittest.TestCase):
    def test_valid_outputs(self):
        for cpus in sb.VCPUS:
            output = make_guest_output(cpus)
            result = sb.validate_guest_output(output, cpus)
            self.assertEqual(result["cpus"], cpus)
            self.assertEqual(len(set(result["tids"])), cpus)
            self.assertEqual(result["service_calls"], sb.SERVICE_ROUNDS)
            self.assertEqual(result["lseek_calls"], sb.SERVICE_ROUNDS + 2)
            self.assertEqual(result["final_offset"], sb.service_offset(sb.SERVICE_ROUNDS))

    def test_rejects_unsupported_vcpus(self):
        output = make_guest_output(2)
        for cpus in (1, 3, 5):
            with self.assertRaises(ValueError):
                sb.validate_guest_output(output, cpus)

    def test_rejects_duplicate_participant_tid(self):
        output = make_guest_output(2).replace("cpu=1 tid=101", "cpu=1 tid=100")
        with self.assertRaises(ValueError):
            sb.validate_guest_output(output, 2)

    def test_rejects_zero_or_negative_participant_tid(self):
        for tid in ("0", "-1"):
            output = make_guest_output(2).replace("cpu=1 tid=101", f"cpu=1 tid={tid}")
            with self.assertRaises(ValueError):
                sb.validate_guest_output(output, 2)

    def test_rejects_wrong_participant_cpu(self):
        output = make_guest_output(4).replace("cpu=2 tid=102", "cpu=1 tid=102")
        with self.assertRaises(ValueError):
            sb.validate_guest_output(output, 4)

    def test_rejects_control_progress_and_checksum_errors(self):
        for old, new in (
            (f"cpu=1 rounds={sb.CONTROL_ROUNDS} progress={sb.CONTROL_ROUNDS}",
             f"cpu=1 rounds={sb.CONTROL_ROUNDS} progress={sb.CONTROL_ROUNDS - 1}"),
            (f"cpu=1 rounds={sb.CONTROL_ROUNDS} progress={sb.CONTROL_ROUNDS}",
             f"cpu=1 rounds={sb.CONTROL_ROUNDS - 1} progress={sb.CONTROL_ROUNDS}"),
        ):
            output = make_guest_output(2).replace(old, new)
            with self.assertRaises(ValueError):
                sb.validate_guest_output(output, 2)
        lines = make_guest_output(2).splitlines()
        control_index = next(i for i, line in enumerate(lines) if line.startswith("stop-baseline-control cpu=1"))
        lines[control_index] = lines[control_index][:-16] + "0" * 16
        with self.assertRaises(ValueError):
            sb.validate_guest_output("\n".join(lines), 2)

    def test_rejects_worker_progress_and_checksum_errors(self):
        output = make_guest_output(2).replace(
            f"service-worker cpu=1 rounds={sb.SERVICE_ROUNDS} progress={sb.SERVICE_ROUNDS}",
            f"service-worker cpu=1 rounds={sb.SERVICE_ROUNDS} progress={sb.SERVICE_ROUNDS - 1}")
        with self.assertRaises(ValueError):
            sb.validate_guest_output(output, 2)
        lines = make_guest_output(4).splitlines()
        worker_index = next(i for i, line in enumerate(lines) if line.startswith("stop-baseline-service-worker cpu=2"))
        lines[worker_index] = lines[worker_index][:-16] + "f" * 16
        with self.assertRaises(ValueError):
            sb.validate_guest_output("\n".join(lines), 4)

    def test_rejects_owner_offset_and_checksum_errors(self):
        output = make_guest_output(2).replace(
            f"final_offset={sb.service_offset(sb.SERVICE_ROUNDS)}",
            f"final_offset={sb.service_offset(sb.SERVICE_ROUNDS) + 1}")
        with self.assertRaises(ValueError):
            sb.validate_guest_output(output, 2)
        lines = make_guest_output(2).splitlines()
        owner_index = next(i for i, line in enumerate(lines) if line.startswith("stop-baseline-service-owner"))
        lines[owner_index] = lines[owner_index].replace("seek_checksum=", "seek_checksum=0")
        with self.assertRaises(ValueError):
            sb.validate_guest_output("\n".join(lines), 2)

    def test_rejects_summary_contract_and_aggregate_errors(self):
        base = make_guest_output(2)
        mutations = [
            base.replace("lseek_calls=66", "lseek_calls=65"),
            base.replace(f"lseek_final={sb.service_offset(sb.SERVICE_ROUNDS)}", "lseek_final=1"),
            base.replace("participants=2", "participants=1"),
            base.replace(f"service_rounds={sb.SERVICE_ROUNDS}", f"service_rounds={sb.SERVICE_ROUNDS - 1}"),
        ]
        control_total, service_total, seek_hash = sb.expected_totals(2)
        mutations.append(base.replace(f"control_checksum={control_total:016x}", "control_checksum=0000000000000000"))
        mutations.append(base.replace(f"service_checksum={service_total:016x}", "service_checksum=0000000000000000"))
        mutations.append(base.replace(f"lseek_checksum={seek_hash:016x}", "lseek_checksum=0000000000000000"))
        for output in mutations:
            with self.assertRaises(ValueError, msg=output):
                sb.validate_guest_output(output, 2)

    def test_rejects_missing_extra_duplicate_and_reordered_lines(self):
        lines = make_guest_output(2).splitlines()
        with self.assertRaises(ValueError):
            sb.validate_guest_output("\n".join(lines[:-1]), 2)
        with self.assertRaises(ValueError):
            sb.validate_guest_output("\n".join(lines + ["unexpected line"]), 2)
        with self.assertRaises(ValueError):
            sb.validate_guest_output("\n".join(lines + [lines[-1]]), 2)
        swapped = list(lines)
        swapped[1], swapped[2] = swapped[2], swapped[1]
        with self.assertRaises(ValueError):
            sb.validate_guest_output("\n".join(swapped), 2)
        with self.assertRaises(ValueError):
            sb.validate_guest_output("", 2)

    def test_rejects_wrong_hello_contract(self):
        output = make_guest_output(2).replace(f"control_steps={sb.CONTROL_STEPS}", "control_steps=1")
        with self.assertRaises(ValueError):
            sb.validate_guest_output(output, 2)

    def test_valid_native_exercise_output(self):
        for cpus in sb.VCPUS:
            output = make_guest_output(cpus, native_exercise=True)
            result = sb.validate_guest_output(output, cpus, native_exercise=True)
            exercise = result["native_exercise"]
            self.assertEqual(exercise["calls"], sb.SERVICE_ROUNDS)
            self.assertEqual(exercise["rounds"], sb.SERVICE_ROUNDS)
            self.assertEqual(exercise["progress"], sb.SERVICE_ROUNDS)
            self.assertEqual(exercise["mem_unit"], 1)
            self.assertEqual(exercise["sysinfo_checksum"], sb.expected_sysinfo_checksum())
            self.assertEqual(set(exercise["worker_checksums"]), set(range(1, cpus)))
            with self.assertRaises(ValueError):
                sb.validate_guest_output(output, cpus)
            with self.assertRaises(ValueError):
                sb.validate_guest_output(make_guest_output(cpus), cpus, native_exercise=True)

    def test_rejects_native_exercise_contract_errors(self):
        base_lines = make_guest_output(4, native_exercise=True).splitlines()
        owner_index = next(i for i, line in enumerate(base_lines)
                           if line.startswith("stop-baseline-native-exercise-owner"))
        worker_index = next(i for i, line in enumerate(base_lines)
                            if line.startswith("stop-baseline-native-exercise-worker cpu=2"))
        sysinfo_hash = sb.expected_sysinfo_checksum()
        cases = []

        def replace_line(index, line):
            lines = list(base_lines)
            lines[index] = line
            return "\n".join(lines) + "\n"

        owner = base_lines[owner_index]
        cases.append(replace_line(owner_index, owner.replace("calls=64", "calls=63")))
        cases.append(replace_line(owner_index, owner.replace("rounds=64", "rounds=63")))
        cases.append(replace_line(owner_index, owner.replace("progress=64", "progress=63")))
        cases.append(replace_line(owner_index, owner.replace("mem_unit=1", "mem_unit=4096")))
        cases.append(replace_line(
            owner_index, owner.replace(f"{sysinfo_hash:016x}", "0" * 16)))
        worker = base_lines[worker_index]
        cases.append(replace_line(worker_index, worker.replace("cpu=2", "cpu=1")))
        cases.append(replace_line(worker_index, worker.replace("rounds=64", "rounds=63")))
        cases.append(replace_line(worker_index, worker.replace("progress=64", "progress=63")))
        cases.append(replace_line(worker_index, worker[:-16] + "0" * 16))
        cases.append(replace_line(owner_index, owner + " extra=1"))
        cases.append(replace_line(worker_index, worker + " extra=1"))
        cases.append("\n".join(base_lines[:owner_index] + base_lines[owner_index + 1:]) + "\n")
        cases.append("\n".join(base_lines[:worker_index] + base_lines[worker_index + 1:]) + "\n")
        cases.append("\n".join(base_lines + ["stop-baseline-native-exercise-worker cpu=3 rounds=64 "
                                              "progress=64 checksum=0000000000000000"]) + "\n")
        swapped = list(base_lines)
        swapped[owner_index], swapped[owner_index + 1] = swapped[owner_index + 1], swapped[owner_index]
        cases.append("\n".join(swapped) + "\n")
        for output in cases:
            with self.assertRaises(ValueError, msg=output):
                sb.validate_guest_output(output, 4, native_exercise=True)

    def test_compile_guest_native_exercise_define_is_opt_in(self):
        with mock.patch.object(sb.subprocess, "run") as run:
            sb.compile_guest("zig", Path("base"))
            self.assertNotIn("-DSTOP_BASELINE_NATIVE_SYSINFO_EXERCISE=1", run.call_args.args[0])
            sb.compile_guest("zig", Path("exercise"), native_exercise=True)
            self.assertIn("-DSTOP_BASELINE_NATIVE_SYSINFO_EXERCISE=1", run.call_args.args[0])


class ProfileParserTests(unittest.TestCase):
    def test_valid_profile_evidence(self):
        for vcpus in sb.VCPUS:
            rows, rounds, summary = valid_profile(vcpus)
            result = sb.validate_profile(vcpus, rows, rounds, summary)
            self.assertEqual(result["lseek_nr"], 62)
            self.assertEqual(result["lseek_total"], 66)
            self.assertEqual(result["lseek_solo"], 2)
            self.assertEqual(result["lseek_direct"], 0)
            self.assertEqual(result["lseek_owner_fallbacks"], 64)
            self.assertEqual(result["lseek_owner_reasons"], {"other": 64})
            self.assertEqual(result["svc_deferred"], 64)
            self.assertEqual([row["reason"] for row in result["lseek_rows"]], ["other", "solo"])
            self.assertEqual(result["services"], rows)
            summary.pop("vcpus")
            self.assertEqual(sb.validate_profile(vcpus, rows, rounds, summary)["vcpus"], vcpus)

    def test_rejects_missing_parallel_owner_fallback(self):
        rows, rounds, summary = valid_profile()
        rows[0]["reason"] = "unsupported"
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)

    def test_rejects_all_solo_or_only_solo_lseek(self):
        rows, rounds, summary = valid_profile()
        rows = [{"nr": 62, "reason": "solo", "calls": 66, "owner_us": 100, "join_us": 0,
                 "pending": 0, "driver": 0}, rows[2]]
        summary["svc_deferred"] = 0
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)

    def test_rejects_direct_lseek(self):
        rows, rounds, summary = valid_profile()
        rows[0] = {"nr": 62, "reason": "direct", "calls": 64, "owner_us": 0, "join_us": 0,
                   "pending": 0, "driver": 0}
        rows = [row for row in rows if not (row["nr"] == 62 and row["reason"] == "solo")]
        # Keep total lseek at 66 by placing solo separately, but direct is nonzero.
        rows.append({"nr": 62, "reason": "solo", "calls": 2, "owner_us": 5, "join_us": 0,
                     "pending": 0, "driver": 0})
        summary["svc_deferred"] = 0
        summary["rust_clocks"] = 0
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)

    def test_rejects_wrong_lseek_total_and_solo_count(self):
        rows, rounds, summary = valid_profile()
        rows[0]["calls"] = 63
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)
        rows, rounds, summary = valid_profile()
        rows[1]["calls"] = 1
        rows.append({"nr": 62, "reason": "other", "calls": 1, "owner_us": 1, "join_us": 1,
                     "pending": 0, "driver": 0})
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)

    def test_rejects_duplicate_and_malformed_rows(self):
        rows, rounds, summary = valid_profile()
        sb.validate_profile(2, rows, rounds, summary)
        rows.append(dict(rows[0]))
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)

        mutations = [
            lambda row: row.update(calls=0),
            lambda row: row.update(calls=-1),
            lambda row: row.update(pending=row["calls"] + 1),
            lambda row: row.update(driver=row["calls"] + 1),
            lambda row: row.update(owner_us=-1),
            lambda row: row.update(join_us=-2),
            lambda row: row.pop("calls"),
            lambda row: row.update(calls=True),
            lambda row: row.update(reason=""),
        ]
        for mutate in mutations:
            rows, rounds, summary = valid_profile()
            mutate(rows[0])
            with self.assertRaises(RuntimeError):
                sb.validate_profile(2, rows, rounds, summary)

    def test_rejects_nonzero_direct_row_fields(self):
        rows, rounds, summary = valid_profile()
        rows[2]["owner_us"] = 1
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)

    def test_rejects_bad_rounds_and_owner_counters(self):
        rows, rounds, summary = valid_profile()
        mutations = [
            lambda value: value.update(rounds=0),
            lambda value: value.update(rounds=sb.SERVICE_ROUNDS - 1),
            lambda value: value.update(joined_us=-1),
            lambda value: value.update(unserved=1),
            lambda value: value.update(stale_faults=-1),
            lambda value: value.pop("rounds"),
            lambda value: value.update(extra=1),
            lambda value: value.update(pending_returns=0),
            lambda value: value.update(pending_returns=1, urgent_drains=2),
            lambda value: value.pop("pending_returns"),
        ]
        for mutate in mutations:
            rounds = copy.deepcopy(valid_profile()[1])
            mutate(rounds)
            with self.assertRaises(RuntimeError):
                sb.validate_profile(2, rows, rounds, summary)

    def test_rejects_svc_deferred_and_direct_counter_mismatch(self):
        rows, rounds, summary = valid_profile()
        summary["svc_deferred"] = 63
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)
        rows, rounds, summary = valid_profile()
        summary["rust_clocks"] = 4
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)
        rows, rounds, summary = valid_profile()
        summary.pop("rust_reads")
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)
        rows, rounds, summary = valid_profile()
        summary["vcpus"] = 4
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)
        rows, rounds, summary = valid_profile()
        summary["svc_deferred"] = True
        with self.assertRaises(RuntimeError):
            sb.validate_profile(2, rows, rounds, summary)

    def test_console_parser_valid_and_extensible(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        log.append("unrelated console line")
        result = sb.validate_browser_console(log, 2)
        self.assertEqual(result["lseek_owner_fallbacks"], 64)
        self.assertEqual(result["lseek_solo"], 2)
        self.assertEqual(result["lseek_direct"], 0)
        self.assertEqual(result["lseek_nr"], 62)
        self.assertEqual(result["jit_installed_lanes"], (0, 1))
        self.assertNotIn("vcpus", result["smp"])

    def test_console_parser_rejects_missing_or_duplicate_smp_profile(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        summary_line = next(line for line in log if "[browser-smp] repeated=" in line)
        rounds_line = next(line for line in log if "[browser-svc-rounds]" in line)
        without_summary = [line for line in log if "[browser-smp] repeated=" not in line]
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(without_summary, 2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(log + [summary_line], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(log + [rounds_line], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console([line for line in log if "[browser-svc]" not in line], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(
                [line.replace("repeated=10", "repeated=10 junk") if line == summary_line else line
                 for line in log], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(
                [line.replace("repeated=10", "migrations=0") if line == summary_line else line
                 for line in log], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(
                [line.replace("[browser-smp] repeated=10", "[browser-smp] repeated=10 vcpus=3")
                 if line == summary_line else line for line in log], 2)
        agreed = [line.replace("[browser-smp] repeated=10", "[browser-smp] repeated=10 vcpus=2")
                  if line == summary_line else line for line in log]
        self.assertEqual(sb.validate_browser_console(agreed, 2)["smp"]["vcpus"], 2)

    def test_console_parser_accepts_prefixed_console_output(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        prefixes = ["console: ", "[console] ", "console.warn: ", "console.error: "]
        prefixed = []
        for index, line in enumerate(log):
            if line.startswith("[browser-smp] lane="):
                prefixed.append(prefixes[index % len(prefixes)] + line)
            elif line.startswith("[browser-smp] repeated="):
                prefixed.append("console: " + line.replace("[browser-smp] repeated=10",
                                                           "[browser-smp] repeated=10 vcpus=2"))
            else:
                prefixed.append(prefixes[index % len(prefixes)] + line)
        result = sb.validate_browser_console(prefixed, 2)
        self.assertEqual(result["jit_installed_lanes"], (0, 1))
        self.assertEqual(result["smp"]["vcpus"], 2)

    def test_console_parser_rejects_jit_marker_errors(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        marker0 = next(line for line in log if "lane=0 jit_installed" in line)
        marker1 = next(line for line in log if "lane=1 jit_installed" in line)
        cases = [
            [line for line in log if line != marker1],  # missing lane
            log + [marker0],  # duplicate lane
            [line.replace("lane=1 jit_installed", "lane=2 jit_installed") if line == marker1 else line
             for line in log],  # foreign lane
            [line.replace("lane=0 jit_installed", "lane=0 jit_installed extra") if line == marker0 else line
             for line in log],  # malformed trailing text
            [line.replace("lane=0 jit_installed", "lane=x jit_installed") if line == marker0 else line
             for line in log],  # malformed lane
            [line.replace("[browser-smp] lane=0 jit_installed", "console: [browser-smp] lane=0 jit_installed")
             if line == marker0 else line for line in log] + ["console: [browser-smp] lane=0 jit_installed"],
        ]
        for index, case in enumerate(cases):
            with self.assertRaises(RuntimeError, msg=f"case {index}"):
                sb.validate_browser_console(case, 2)

    def test_console_parser_rejects_raw_record_errors(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        rounds_line = next(line for line in log if "[browser-svc-rounds]" in line)
        owner_line = next(line for line in log if "[browser-svc-owner]" in line)
        svc_line = next(line for line in log if "[browser-svc] nr=62 reason=other" in line)

        def replaced(target, replacement):
            return [replacement if line == target else line for line in log]

        cases = [
            replaced(rounds_line, rounds_line + " rounds=64"),
            replaced(rounds_line, rounds_line.replace("rounds=64", "rounds=64x")),
            replaced(rounds_line, rounds_line + " junk"),
            replaced(rounds_line, rounds_line.replace(" stale_faults=0", "")),
            replaced(rounds_line, rounds_line + " pending_returns=1"),
            replaced(owner_line, owner_line + " pending_returns=1"),
            replaced(owner_line, owner_line + " junk"),
            replaced(owner_line, "[browser-svc-owner] pending_returns=1"),
            replaced(owner_line, "[browser-svc-owner] pending_returns=1 urgent_drains=2"),
            [line for line in log if line != owner_line],
            log + [owner_line],
            replaced(svc_line, svc_line + " junk"),
            replaced(svc_line, svc_line + " driver=0"),
            replaced(svc_line, svc_line.replace(" driver=0", "")),
            replaced(svc_line, svc_line.replace("[browser-svc]", "[browser-svc] ")),
        ]
        for index, case in enumerate(cases):
            with self.assertRaises(RuntimeError, msg=f"case {index}"):
                sb.validate_browser_console(case, 2)

    def test_console_parser_rejects_duplicate_or_invalid_profile_fields(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        summary_line = next(line for line in log if "[browser-smp] repeated=" in line)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(
                [line + (" svc_deferred=64" if line == summary_line else "") for line in log], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(
                [line.replace("svc_deferred=64", "svc_deferred=63") if line == summary_line else line
                 for line in log], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(
                [line.replace("reason=other", "reason=solo") if "nr=62 reason=other" in line else line
                 for line in log], 2)


STOP_FIELD_ORDER = (
    "version", "generation", "reason", "active", "peers", "remaining",
    "duration_ns", "terminal", "failed", "lane", "tid", "bits", "failed_lane",
)


def stop_line(vcpus=2, **overrides):
    active = (1 << vcpus) - 1
    fields = {
        "version": 1, "generation": 1, "reason": sb.STOP_REASON_SERVICE,
        "active": active, "peers": active & ~1, "remaining": active & ~1,
        "duration_ns": 123, "terminal": 1, "failed": 0, "lane": 0,
        "tid": 101, "bits": 1, "failed_lane": -1,
    }
    fields.update(overrides)
    return "[guest-stop] " + " ".join(f"{key}={fields[key]}" for key in STOP_FIELD_ORDER)


def normal_line(vcpus, generation, active=0):
    return stop_line(vcpus, generation=generation, reason=1, active=active, peers=0,
                     remaining=0, duration_ns=0, terminal=1, failed=0, lane=-1,
                     tid=-1, bits=0, failed_lane=-1)


def service_evidence_line(vcpus=2, generation=1_000_000):
    active = (1 << vcpus) - 1
    return stop_line(vcpus, generation=generation, reason=2, active=active,
                     peers=active & ~1, remaining=0, lane=0, tid=101, bits=1)


def browser_stop_lines(vcpus, count):
    active = (1 << vcpus) - 1
    return [
        stop_line(vcpus, generation=1000 + index, reason=2, active=active,
                  peers=active & ~(1 << (index % vcpus)), remaining=0,
                  lane=index % vcpus, tid=100 + index, bits=1, duration_ns=index)
        for index in range(count)
    ]


def valid_stop_log(vcpus=2):
    active = (1 << vcpus) - 1
    return [
        normal_line(vcpus, 10, active=active),
        stop_line(vcpus, generation=42, reason=2, active=active, peers=active & ~1,
                  remaining=active & ~1, duration_ns=100, lane=0, tid=101, bits=1),
        stop_line(vcpus, generation=7, reason=2, active=active, peers=active,
                  remaining=active & ~2, duration_ns=50, lane=-1, tid=-1, bits=1),
        stop_line(vcpus, generation=99, reason=5, active=active, peers=active,
                  remaining=0, duration_ns=20, lane=-1, tid=-1, bits=2),
        stop_line(vcpus, generation=5, reason=6, active=active, peers=active,
                  remaining=0, duration_ns=10, lane=-1, tid=-1, bits=0),
    ]


class StopTraceParserTests(unittest.TestCase):
    def test_valid_stop_trace_evidence_and_summary(self):
        for vcpus in sb.VCPUS:
            log = valid_stop_log(vcpus)
            result = sb.validate_stop_trace(log, vcpus)
            self.assertEqual(result["record_count"], 5)
            self.assertEqual(result["normal_terminals"], 1)
            self.assertEqual(result["stops"], 4)
            self.assertEqual(result["attributed_stops"], 1)
            self.assertEqual(result["ambient_stops"], 2)
            self.assertEqual(result["mode2_stops"], 1)
            self.assertEqual(result["by_reason"]["1"]["count"], 1)
            self.assertEqual(result["by_reason"]["2"]["count"], 2)
            self.assertEqual(result["by_reason"]["2"]["attributed"], 1)
            self.assertEqual(result["by_reason"]["2"]["ambient"], 1)
            self.assertEqual(result["by_reason"]["2"]["durations_ns"], [100, 50])
            self.assertEqual(len(result["events"]), 5)
            self.assertEqual(result["events"][1]["generation"], 42)
            patterns = {(p["reason"], p["peers"], p["remaining"]): p["count"]
                        for p in result["remaining_peer_patterns"]}
            active = (1 << vcpus) - 1
            self.assertEqual(patterns[(1, 0, 0)], 1)
            self.assertEqual(patterns[(2, active & ~1, active & ~1)], 1)
            self.assertEqual(patterns[(2, active, active & ~2)], 1)

    def test_accepts_noncontiguous_generations_holes_and_unknown_tid(self):
        records = [
            stop_line(4, generation=(1 << 64) - 1, active=0b0101, peers=0b0100,
                      remaining=0b0100, lane=0, tid=-1, bits=0),
            stop_line(4, generation=9, active=0b0101, peers=0b0001, remaining=0,
                      lane=2, tid=7, bits=3, duration_ns=0),
            stop_line(4, generation=3, reason=3, active=0b0101, peers=0b0100,
                      remaining=0, lane=0, tid=-1, bits=0),
            stop_line(4, generation=900, reason=4, active=0b0101, peers=0b0001,
                      remaining=0, lane=2, tid=8, bits=0),
        ]
        result = sb.validate_stop_trace(records, 4)
        self.assertEqual([event["generation"] for event in result["events"]],
                         [(1 << 64) - 1, 9, 3, 900])
        self.assertEqual(result["attributed_stops"], 4)
        self.assertEqual(result["normal_terminals"], 0)

    def test_accepts_zero_active_normal_and_single_active_mixed_records(self):
        records = [
            normal_line(2, 1, active=0),
            service_evidence_line(2, generation=2),
            stop_line(2, generation=3, reason=2, active=1, peers=0, remaining=0,
                      lane=0, tid=-1, bits=0),
            normal_line(2, 4, active=1),
        ]
        result = sb.validate_stop_trace(records, 2)
        self.assertEqual(result["record_count"], 4)
        self.assertEqual(result["normal_terminals"], 2)
        self.assertEqual(result["stops"], 2)
        self.assertEqual(result["attributed_stops"], 2)
        self.assertEqual(result["events"][0]["active"], 0)
        ambient_evidence = stop_line(2, generation=5, reason=2, active=3, peers=3,
                                     remaining=0, lane=-1, tid=-1, bits=1)
        ambient = sb.validate_stop_trace([ambient_evidence], 2)
        self.assertEqual(ambient["attributed_stops"], 0)
        self.assertEqual(ambient["ambient_stops"], 1)

    def test_browser_console_requires_and_parses_stop_trace(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        self.assertNotIn("stop_trace", sb.validate_browser_console(log, 2))
        records = [normal_line(2, 999_999, active=0)] + browser_stop_lines(2, 64)
        log.extend(f"console: {line}" for line in records)
        result = sb.validate_browser_console(log, 2, stop_trace=True)
        self.assertEqual(result["lseek_owner_fallbacks"], 64)
        self.assertEqual(result["stop_trace"]["record_count"], 65)
        self.assertEqual(result["stop_trace"]["normal_terminals"], 1)
        self.assertEqual(result["stop_trace"]["stops"], 64)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(log[:len(log) - 65], 2, stop_trace=True)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(log[:-1], 2, stop_trace=True)

    def test_browser_console_rejects_too_few_non_normal_tickets(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        evidence = service_evidence_line(2, generation=500_000)
        padding = [normal_line(2, 500_001 + index, active=0) for index in range(70)]
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(
                log + [evidence] + [f"console: {line}" for line in padding], 2, stop_trace=True)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(
                log + [f"console: {line}" for line in browser_stop_lines(2, 63)], 2, stop_trace=True)
        single_lane = stop_line(2, generation=1, active=1, peers=0, remaining=0,
                                lane=0, tid=101, bits=1)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(log + [single_lane], 2, stop_trace=True)

    def test_native_stderr_requires_records(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        self.assertNotIn("stop_trace", sb.validate_browser_console(log, 2))
        self.assertEqual(sb.validate_stop_trace(valid_stop_log(2), 2)["record_count"], 5)
        with self.assertRaises(RuntimeError):
            sb.validate_stop_trace(["unrelated stderr"], 2)

    def test_rejects_unexpected_trace_when_disabled(self):
        rows, rounds, summary = valid_profile()
        log = make_console_log(rows, rounds, summary)
        trace = service_evidence_line(2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(log + [trace], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_browser_console(log + [trace], 2, stop_trace=False)
        self.assertIsNone(sb.validate_no_stop_trace(["unrelated", "console: other"], "Native"))
        with self.assertRaises(RuntimeError):
            sb.validate_no_stop_trace(["unrelated", trace], "Native")
        with self.assertRaises(RuntimeError):
            sb.validate_no_stop_trace(["[guest-stop] broken"], "Native")

    def test_run_native_checks_opt_in_and_opt_out_output(self):
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            guest = Path(tmp) / "guest"
            guest.write_bytes(b"ELF")
            base_output = make_guest_output(2)
            exercise_output = make_guest_output(2, native_exercise=True)
            good = mock.Mock(returncode=0, stdout=base_output, stderr="unrelated\n")
            bad = mock.Mock(returncode=0, stdout=base_output,
                            stderr=f"warn\n{service_evidence_line(2)}\n")
            traced_stderr = "warn\n" + "\n".join(browser_stop_lines(2, 64)) + "\n"
            traced = mock.Mock(returncode=0, stdout=exercise_output, stderr=traced_stderr)
            with mock.patch.object(sb.subprocess, "run", return_value=good) as run:
                result, trace = sb.run_native(Path("/bin/cli"), "dotnet", guest, 2, stop_trace=False)
                self.assertIsNone(trace)
                self.assertNotIn("FIBERISH_TRACE_GUEST_STOPS", run.call_args.kwargs["env"])
                self.assertEqual(result["cpus"], 2)
            with mock.patch.object(sb.subprocess, "run", return_value=bad):
                with self.assertRaises(RuntimeError):
                    sb.run_native(Path("/bin/cli"), "dotnet", guest, 2, stop_trace=False)
            with mock.patch.object(sb.subprocess, "run", return_value=bad):
                with self.assertRaises(ValueError):
                    sb.run_native(Path("/bin/cli"), "dotnet", guest, 2, stop_trace=True)
            with mock.patch.object(sb.subprocess, "run", return_value=traced) as run:
                result, trace = sb.run_native(Path("/bin/cli"), "dotnet", guest, 2, stop_trace=True)
                self.assertEqual(trace["record_count"], 64)
                self.assertEqual(trace["stops"], 64)
                self.assertEqual(result["native_exercise"]["calls"], sb.SERVICE_ROUNDS)
                self.assertEqual(run.call_args.kwargs["env"].get("FIBERISH_TRACE_GUEST_STOPS"), "1")
            generic = mock.Mock(returncode=0, stdout=base_output,
                                stderr=f"warn\n{service_evidence_line(2)}\n")
            with mock.patch.object(sb.subprocess, "run", return_value=generic):
                result, trace = sb.run_native(
                    Path("/bin/cli"), "dotnet", guest, 2, stop_trace=True, native_exercise=False)
                self.assertEqual(trace["record_count"], 1)
                self.assertEqual(result["cpus"], 2)

    def test_run_native_exercise_trace_requires_round_lower_bound(self):
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            guest = Path(tmp) / "guest"
            guest.write_bytes(b"ELF")
            exercise_output = make_guest_output(2, native_exercise=True)
            single = mock.Mock(
                returncode=0, stdout=exercise_output,
                stderr=f"warn\n{service_evidence_line(2)}\n")
            with mock.patch.object(sb.subprocess, "run", return_value=single):
                with self.assertRaises(RuntimeError):
                    sb.run_native(Path("/bin/cli"), "dotnet", guest, 2, stop_trace=True)
            padded_lines = browser_stop_lines(2, 63) + [
                normal_line(2, 500_000 + index, active=0) for index in range(20)]
            padded = mock.Mock(
                returncode=0, stdout=exercise_output,
                stderr="warn\n" + "\n".join(padded_lines) + "\n")
            with mock.patch.object(sb.subprocess, "run", return_value=padded):
                with self.assertRaises(RuntimeError):
                    sb.run_native(Path("/bin/cli"), "dotnet", guest, 2, stop_trace=True)
            for count in (64, 65):
                accepted_lines = browser_stop_lines(2, count) + [
                    normal_line(2, 600_000 + count, active=0)]
                accepted = mock.Mock(
                    returncode=0, stdout=exercise_output,
                    stderr="warn\n" + "\n".join(accepted_lines) + "\n")
                with mock.patch.object(sb.subprocess, "run", return_value=accepted):
                    result, trace = sb.run_native(
                        Path("/bin/cli"), "dotnet", guest, 2, stop_trace=True)
                    self.assertEqual(trace["stops"], count)
                    self.assertEqual(trace["normal_terminals"], 1)
                    self.assertEqual(result["native_exercise"]["calls"], sb.SERVICE_ROUNDS)

    def test_rejects_malformed_records(self):
        base = stop_line()
        cases = [
            base.replace("[guest-stop]", "prefix [guest-stop]"),
            base + " junk",
            base.replace(" version=1", ""),
            base.replace(" version=1", " version=1 version=1"),
            base.replace("generation=1", "generation=0x1"),
            base.replace("duration_ns=123", "duration_ns=-1"),
            base.replace("generation=1", "generation=+1"),
            base.replace("version=1 generation=1", "generation=1 version=1"),
            base.rsplit(" ", 1)[0],
            "[guest-stop]",
        ]
        evidence = service_evidence_line(2)
        for line in cases:
            with self.assertRaises(RuntimeError, msg=line):
                sb.validate_stop_trace([evidence, line], 2)

    def test_rejects_invalid_fields_masks_and_sentinels(self):
        active = 3
        cases = [
            stop_line(version=2),
            stop_line(generation=0),
            stop_line(generation=(1 << 64) + 1),
            stop_line(reason=0),
            stop_line(reason=7),
            stop_line(reason=8),
            stop_line(terminal=0),
            stop_line(terminal=2),
            stop_line(failed=1),
            stop_line(failed=2),
            stop_line(failed_lane=0),
            stop_line(failed_lane=-2),
            stop_line(active=0, peers=0, remaining=0, lane=-1, tid=-1, bits=1),
            stop_line(active=4),
            stop_line(active=5),
            stop_line(lane=2, peers=0),
            stop_line(lane=-2),
            stop_line(active=2, lane=0, peers=0),
            stop_line(tid=0),
            stop_line(tid=-2),
            stop_line(tid=0x80000000),
            stop_line(lane=-1, tid=101, peers=active, bits=1),
            stop_line(lane=-1, tid=-1, peers=2, bits=1),
            stop_line(lane=-1, tid=-1, peers=active, bits=0),
            stop_line(lane=-1, tid=-1, peers=active, bits=2),
            stop_line(reason=5, lane=-1, tid=-1, peers=active, bits=1),
            stop_line(reason=3, lane=-1, tid=-1, peers=active, bits=0),
            stop_line(reason=4, lane=-1, tid=-1, peers=active, bits=0),
            stop_line(reason=6, lane=0, peers=2, bits=0),
            stop_line(reason=1, lane=0, tid=101, peers=2, bits=1),
            normal_line(2, 1, active=active).replace("peers=0", "peers=2"),
            normal_line(2, 1, active=active).replace("remaining=0", "remaining=1"),
            normal_line(2, 1, active=active).replace("duration_ns=0", "duration_ns=1"),
            normal_line(2, 1, active=active).replace("bits=0", "bits=1"),
            normal_line(2, 1, active=active).replace("lane=-1", "lane=0"),
            normal_line(2, 1, active=active).replace("tid=-1", "tid=101"),
            stop_line(peers=3),
            stop_line(remaining=3),
            stop_line(remaining=4),
            stop_line(bits=4),
            stop_line(bits=4294967296),
            stop_line(duration_ns=(1 << 64)),
        ]
        evidence = service_evidence_line(2)
        for line in cases:
            with self.assertRaises(RuntimeError, msg=line):
                sb.validate_stop_trace([evidence, line], 2)

    def test_rejects_duplicate_generation_and_missing_service_evidence(self):
        evidence = service_evidence_line(2)
        with self.assertRaises(RuntimeError):
            sb.validate_stop_trace([evidence, stop_line(generation=7), stop_line(generation=7)], 2)
        normal = normal_line(2, 11)
        mode2 = stop_line(2, generation=12, reason=6, lane=-1, tid=-1, peers=3,
                          remaining=0, bits=0)
        single_lane = stop_line(2, generation=13, reason=2, active=1, peers=0,
                                remaining=0, lane=0, tid=101, bits=1)
        with self.assertRaises(RuntimeError):
            sb.validate_stop_trace([normal, mode2], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_stop_trace([single_lane], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_stop_trace([normal], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_stop_trace([], 2)
        with self.assertRaises(RuntimeError):
            sb.validate_stop_trace(valid_stop_log(2), 3)

    def test_stop_trace_opt_in_switches(self):
        query = sb.probe_query(2, False)
        self.assertIn("vcpus=2", query)
        self.assertNotIn("stopTrace", query)
        self.assertIn("stopTrace=1", sb.probe_query(2, True))
        with mock.patch.dict(os.environ, {"FIBERISH_TRACE_GUEST_STOPS": "1"}, clear=False):
            off = sb.native_environment(False)
            self.assertNotIn("FIBERISH_TRACE_GUEST_STOPS", off)
        on = sb.native_environment(True)
        self.assertEqual(on.get("FIBERISH_TRACE_GUEST_STOPS"), "1")


if __name__ == "__main__":
    unittest.main()
