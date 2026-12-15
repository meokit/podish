import copy
from pathlib import Path
import sys
import unittest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import stop_baseline as sb


def make_guest_output(cpus):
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


if __name__ == "__main__":
    unittest.main()
