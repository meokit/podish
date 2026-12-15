#!/usr/bin/env python3
"""Run the B29 stop-baseline guest on a published Browser and Native AArch64.

The guest pins one participant per guest CPU at N=2 and N=4.  CPU 0 executes
repeated lseek calls on a private memfd while the other pinned lanes perform
deterministic checksum work and publish per-round progress markers.  On
Browser these lseek calls are required to take the parallel owner-fallback
path; on Native the parallel file fast path may handle them on the worker.  A
pure-calculation control phase runs before the service phase, and Native
`--stop-trace` compiles a separate causal sysinfo service exercise.

The runner requires exact guest checksums, pins, progress markers and lseek
return values, and existing Browser svcProfile/smpProfile evidence that the
guest's lseek calls actually took the parallel owner-fallback path (not solo
or direct).  It makes no timing or performance claims.  B29 guest-stop
telemetry is opt-in through `--stop-trace`; when enabled it sets the Browser
URL and Native environment and requires strict raw records from both hosts.
Native `--stop-trace` compiles a separate causal sysinfo service-exercise guest;
Browser keeps the unmodified lseek control workload.  Per-stop counters are
never inferred from svcProfile rows.
"""
import argparse
import functools
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from threading import Thread

from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
from cold_file_io import ProbeServer, handler_for, write_fixture

from compare import read_services
from rust_service_profile import check_owner_counters

VCPUS = (2, 4)
CONTROL_ROUNDS = 8
CONTROL_STEPS = 2048
SERVICE_ROUNDS = 64
SERVICE_STEPS = 2048
FILE_BYTES = 4096
WAIT_TIMEOUT_MS = 180000

LSEEK_NR = 62  # AArch64 Linux lseek.
SOLO = "solo"
DIRECT = "direct"
EXPECTED_LSEEK_FALLBACK_REASON = "other"
HANDLED_COUNTERS = (
    "rust_identity", "rust_queries", "rust_clocks", "rust_futex", "rust_fd",
    "rust_dups", "rust_closes", "rust_preads", "rust_reads",
)

MASK64 = (1 << 64) - 1
AFFINE_MULT = 0x5851F42D4C957F2D
AFFINE_ADD = 0x14057B7EF767814F
SEED_MULT = 0x9E3779B97F4A7C15
SEED_XOR = 0xD1B54A32D192ED03
PHASE_MULT = 0x94D049BB133111EB
ROUND_MULT = 0xBF58476D1CE4E5B9
ROUND_XOR = 0x6A09E667F3BCC909
HASH_BASIS = 0x243F6A8885A308D3
SEEK_BASIS = 0x13198A2E03707344
SYSINFO_BASIS = 0x8A5CD789635D2DFF

_HELLO_RE = re.compile(
    r"stop-baseline-hello cpus=([0-9]+) control_rounds=([0-9]+) "
    r"control_steps=([0-9]+) service_rounds=([0-9]+) service_steps=([0-9]+) file_bytes=([0-9]+)"
)
_PARTICIPANT_RE = re.compile(r"stop-baseline-participant cpu=([0-9]+) tid=(-?[0-9]+)")
_CONTROL_RE = re.compile(
    r"stop-baseline-control cpu=([0-9]+) rounds=([0-9]+) progress=([0-9]+) checksum=([0-9a-f]{16})"
)
_WORKER_RE = re.compile(
    r"stop-baseline-service-worker cpu=([0-9]+) rounds=([0-9]+) progress=([0-9]+) checksum=([0-9a-f]{16})"
)
_OWNER_RE = re.compile(
    r"stop-baseline-service-owner cpu=0 service_calls=([0-9]+) final_offset=([0-9]+) "
    r"seek_checksum=([0-9a-f]{16})"
)
_OK_RE = re.compile(
    r"stop-baseline-ok cpus=([0-9]+) participants=([0-9]+) control_rounds=([0-9]+) "
    r"service_rounds=([0-9]+) lseek_calls=([0-9]+) lseek_final=([0-9]+) "
    r"lseek_checksum=([0-9a-f]{16}) control_checksum=([0-9a-f]{16}) "
    r"service_checksum=([0-9a-f]{16})"
)
_EXERCISE_OWNER_RE = re.compile(
    r"stop-baseline-native-exercise-owner cpu=0 calls=([0-9]+) rounds=([0-9]+) "
    r"progress=([0-9]+) mem_unit=([0-9]+) sysinfo_checksum=([0-9a-f]{16})"
)
_EXERCISE_WORKER_RE = re.compile(
    r"stop-baseline-native-exercise-worker cpu=([0-9]+) rounds=([0-9]+) "
    r"progress=([0-9]+) checksum=([0-9a-f]{16})"
)

_CONSOLE_PREFIX_RE = re.compile(
    r"^\s*(?:console(?:\.[A-Za-z0-9_-]+)?\s*:\s*|\[console(?:\.[A-Za-z0-9_-]+)?\]\s*)"
)
_FIELD_RE = re.compile(r"([a-z_]+)=([0-9]+)")
_SVC_ROW_RE = re.compile(
    r"\[browser-svc\] nr=(-?[0-9]+) reason=([a-z_]+) calls=([0-9]+) owner_us=([0-9]+) "
    r"join_us=([0-9]+) pending=([0-9]+) driver=([0-9]+)"
)
_JIT_MARKER_RE = re.compile(r"\[browser-smp\] lane=([0-9]+) jit_installed")
_GUEST_STOP_RE = re.compile(
    r"\[guest-stop\] version=([0-9]+) generation=([0-9]+) reason=([0-9]+) "
    r"active=([0-9]+) peers=([0-9]+) remaining=([0-9]+) duration_ns=([0-9]+) "
    r"terminal=([0-9]+) failed=([0-9]+) lane=(-?[0-9]+) tid=(-?[0-9]+) "
    r"bits=([0-9]+) failed_lane=(-?[0-9]+)"
)
_STOP_FIELDS = (
    "version", "generation", "reason", "active", "peers", "remaining",
    "duration_ns", "terminal", "failed", "lane", "tid", "bits", "failed_lane",
)
STOP_TRACE_VERSION = 1
STOP_REASON_NONE = 0
STOP_REASON_NORMAL = 1
STOP_REASON_SERVICE = 2
STOP_REASON_FAULT_REPLAY = 3
STOP_REASON_WAIT = 4
STOP_REASON_URGENT = 5
STOP_REASON_MODE2 = 6
STOP_REASON_FAILED = 7
STOP_TERMINAL_SUCCESS = 1
STOP_LANE_NONE = -1
STOP_TID_NONE = -1
STOP_FAILED_LANE_NONE = -1
STOP_BIT_SERVICE = 1
STOP_BIT_URGENT = 2
STOP_BITS_VALID = STOP_BIT_SERVICE | STOP_BIT_URGENT
STOP_REASON_NAMES = {
    STOP_REASON_NONE: "none",
    STOP_REASON_NORMAL: "normal",
    STOP_REASON_SERVICE: "service",
    STOP_REASON_FAULT_REPLAY: "fault_replay",
    STOP_REASON_WAIT: "wait",
    STOP_REASON_URGENT: "urgent",
    STOP_REASON_MODE2: "mode2",
    STOP_REASON_FAILED: "failed",
}
_ROUNDS_FIELDS = frozenset({"rounds", "joined_us", "unserved", "stale_faults"})
_OWNER_FIELDS = frozenset({"pending_returns", "urgent_drains"})
_ROUND_KEYS = _ROUNDS_FIELDS | _OWNER_FIELDS


def _mix(value):
    value &= MASK64
    value ^= value >> 30
    value = (value * 0xBF58476D1CE4E5B9) & MASK64
    value ^= value >> 27
    value = (value * 0x94D049BB133111EB) & MASK64
    return (value ^ (value >> 31)) & MASK64


def _repeat_affine(mult, add, count, value):
    result_a, result_b = 1, 0
    power_a, power_b = mult, add
    while count:
        if count & 1:
            result_a, result_b = ((power_a * result_a) & MASK64,
                                  (power_a * result_b + power_b) & MASK64)
        power_a, power_b = ((power_a * power_a) & MASK64,
                            (power_a * power_b + power_b) & MASK64)
        count >>= 1
    return (result_a * value + result_b) & MASK64


def _phase_seed(cpu, phase):
    return _mix((((cpu + 1) * SEED_MULT) & MASK64) ^ SEED_XOR ^ (((phase + 1) * PHASE_MULT) & MASK64))


def _phase_round_tag(phase, round_no):
    return (((phase + 1) * ROUND_XOR) ^ ((round_no * ROUND_MULT) & MASK64)) & MASK64


def _compute_round(state, phase, round_no, steps):
    value = (state ^ _phase_round_tag(phase, round_no)) & MASK64
    return _mix(_repeat_affine(AFFINE_MULT, AFFINE_ADD, steps, value))


@functools.lru_cache(maxsize=None)
def expected_phase_checksum(cpu, phase, rounds, steps):
    state = _phase_seed(cpu, phase)
    for round_no in range(1, rounds + 1):
        state = _compute_round(state, phase, round_no, steps)
    return state


def service_offset(round_no):
    if not 1 <= round_no <= SERVICE_ROUNDS:
        raise ValueError(f"service round {round_no} outside 1..{SERVICE_ROUNDS}")
    return ((round_no * 4093 + 17) % (FILE_BYTES - 1)) + 1


def expected_seek_checksum(rounds=SERVICE_ROUNDS):
    state = SEEK_BASIS
    for round_no in range(1, rounds + 1):
        state = _mix(state ^ (service_offset(round_no) << 32) ^ round_no)
    return state


def expected_sysinfo_checksum(rounds=SERVICE_ROUNDS):
    state = SYSINFO_BASIS
    for round_no in range(1, rounds + 1):
        state = _mix(state ^ ((1 << 32) & MASK64) ^ round_no)
    return state


def expected_totals(cpus):
    control_values = [expected_phase_checksum(cpu, 0, CONTROL_ROUNDS, CONTROL_STEPS)
                      for cpu in range(cpus)]
    seek_hash = expected_seek_checksum()
    service_values = [seek_hash] + [
        expected_phase_checksum(cpu, 1, SERVICE_ROUNDS, SERVICE_STEPS) for cpu in range(1, cpus)]
    control_total = HASH_BASIS
    for cpu, value in enumerate(control_values):
        control_total = _mix(control_total ^ value ^ (cpu + 1))
    service_total = HASH_BASIS
    for cpu, value in enumerate(service_values):
        service_total = _mix(service_total ^ value ^ (cpu + 1))
    return control_total, service_total, seek_hash


def validate_guest_output(output, cpus, native_exercise=False):
    if cpus not in VCPUS:
        raise ValueError(f"stop baseline supports vCPU counts {VCPUS}, got {cpus}")
    lines = [line.strip() for line in output.splitlines() if line.strip()]
    if not lines:
        raise ValueError("missing stop-baseline guest output")

    hello = _HELLO_RE.fullmatch(lines[0])
    if not hello:
        raise ValueError(f"unexpected stop-baseline hello line: {lines[0]!r}")
    hello_groups = tuple(map(int, hello.groups()))
    if hello_groups != (cpus, CONTROL_ROUNDS, CONTROL_STEPS, SERVICE_ROUNDS, SERVICE_STEPS, FILE_BYTES):
        raise ValueError(f"unexpected hello contract: {hello.group(0)}")

    index = 1
    tids = []
    control = {}
    workers = {}

    def next_line(label):
        nonlocal index
        if index >= len(lines):
            raise ValueError(f"missing {label}")
        value = lines[index]
        index += 1
        return value

    for cpu in range(cpus):
        line = next_line("participant")
        match = _PARTICIPANT_RE.fullmatch(line)
        if not match:
            raise ValueError(f"unexpected participant line: {line!r}")
        got_cpu, tid = map(int, match.groups())
        if got_cpu != cpu:
            raise ValueError(f"participant cpu={got_cpu}, expected {cpu}")
        if tid <= 0 or tid in tids:
            raise ValueError(f"invalid or duplicate participant tid={tid}")
        tids.append(tid)
    for cpu in range(cpus):
        line = next_line("control")
        match = _CONTROL_RE.fullmatch(line)
        if not match:
            raise ValueError(f"unexpected control line: {line!r}")
        got_cpu, rounds, progress, checksum = match.groups()
        got_cpu, rounds, progress = int(got_cpu), int(rounds), int(progress)
        checksum = int(checksum, 16)
        if got_cpu != cpu:
            raise ValueError(f"control cpu={got_cpu}, expected {cpu}")
        expected = expected_phase_checksum(cpu, 0, CONTROL_ROUNDS, CONTROL_STEPS)
        if (rounds, progress, checksum) != (CONTROL_ROUNDS, CONTROL_ROUNDS, expected):
            raise ValueError(
                f"control cpu={cpu} mismatch: rounds={rounds} progress={progress} "
                f"checksum={checksum:016x}, expected rounds={CONTROL_ROUNDS} "
                f"progress={CONTROL_ROUNDS} checksum={expected:016x}")
        control[cpu] = checksum
    for cpu in range(1, cpus):
        line = next_line("service worker")
        match = _WORKER_RE.fullmatch(line)
        if not match:
            raise ValueError(f"unexpected service worker line: {line!r}")
        got_cpu, rounds, progress, checksum = match.groups()
        got_cpu, rounds, progress = int(got_cpu), int(rounds), int(progress)
        checksum = int(checksum, 16)
        if got_cpu != cpu:
            raise ValueError(f"service worker cpu={got_cpu}, expected {cpu}")
        expected = expected_phase_checksum(cpu, 1, SERVICE_ROUNDS, SERVICE_STEPS)
        if (rounds, progress, checksum) != (SERVICE_ROUNDS, SERVICE_ROUNDS, expected):
            raise ValueError(
                f"service worker cpu={cpu} mismatch: rounds={rounds} progress={progress} "
                f"checksum={checksum:016x}, expected rounds={SERVICE_ROUNDS} "
                f"progress={SERVICE_ROUNDS} checksum={expected:016x}")
        workers[cpu] = checksum
    line = next_line("service owner")
    match = _OWNER_RE.fullmatch(line)
    if not match:
        raise ValueError(f"unexpected service owner line: {line!r}")
    service_calls, final_offset, seek_hash = match.groups()
    service_calls, final_offset, seek_hash = int(service_calls), int(final_offset), int(seek_hash, 16)
    expected_hash = expected_seek_checksum()
    expected_final = service_offset(SERVICE_ROUNDS)
    if (service_calls, final_offset, seek_hash) != (SERVICE_ROUNDS, expected_final, expected_hash):
        raise ValueError(
            f"service owner mismatch: calls={service_calls} final_offset={final_offset} "
            f"checksum={seek_hash:016x}, expected calls={SERVICE_ROUNDS} "
            f"final_offset={expected_final} checksum={expected_hash:016x}")
    line = next_line("summary")
    match = _OK_RE.fullmatch(line)
    if not match:
        raise ValueError(f"unexpected summary line: {line!r}")
    values = match.groups()
    cpus_out, participants_out, control_rounds_out, service_rounds_out, lseek_calls = map(int, values[:5])
    lseek_final = int(values[5])
    lseek_checksum = int(values[6], 16)
    control_total = int(values[7], 16)
    service_total = int(values[8], 16)
    expected_control_total, expected_service_total, _ = expected_totals(cpus)
    if (cpus_out, participants_out, control_rounds_out, service_rounds_out) != (
            cpus, cpus, CONTROL_ROUNDS, SERVICE_ROUNDS):
        raise ValueError(f"unexpected summary contract: {line!r}")
    if lseek_calls != SERVICE_ROUNDS + 2 or lseek_final != expected_final:
        raise ValueError(f"unexpected summary lseek totals: {line!r}")
    if lseek_checksum != expected_hash:
        raise ValueError(f"summary lseek checksum mismatch: {line!r}")
    if control_total != expected_control_total or service_total != expected_service_total:
        raise ValueError(f"summary aggregate checksum mismatch: {line!r}")
    exercise = None
    if native_exercise:
        line = next_line("native exercise owner")
        match = _EXERCISE_OWNER_RE.fullmatch(line)
        if not match:
            raise ValueError(f"unexpected native exercise owner line: {line!r}")
        calls, ex_rounds, ex_progress, mem_unit, sysinfo_hash = match.groups()
        calls = int(calls)
        ex_rounds = int(ex_rounds)
        ex_progress = int(ex_progress)
        mem_unit = int(mem_unit)
        sysinfo_hash = int(sysinfo_hash, 16)
        expected_sysinfo = expected_sysinfo_checksum()
        if (calls, ex_rounds, ex_progress, mem_unit) != (
                SERVICE_ROUNDS, SERVICE_ROUNDS, SERVICE_ROUNDS, 1):
            raise ValueError(f"native exercise owner mismatch: {line!r}")
        if sysinfo_hash != expected_sysinfo:
            raise ValueError(
                f"native exercise sysinfo checksum {sysinfo_hash:016x} != {expected_sysinfo:016x}")
        exercise_workers = {}
        for cpu in range(1, cpus):
            line = next_line("native exercise worker")
            match = _EXERCISE_WORKER_RE.fullmatch(line)
            if not match:
                raise ValueError(f"unexpected native exercise worker line: {line!r}")
            got_cpu, rounds, progress, checksum = match.groups()
            got_cpu, rounds, progress = int(got_cpu), int(rounds), int(progress)
            checksum = int(checksum, 16)
            expected = expected_phase_checksum(cpu, 2, SERVICE_ROUNDS, SERVICE_STEPS)
            if got_cpu != cpu or (rounds, progress, checksum) != (
                    SERVICE_ROUNDS, SERVICE_ROUNDS, expected):
                raise ValueError(
                    f"native exercise worker cpu={cpu} mismatch: rounds={rounds} progress={progress} "
                    f"checksum={checksum:016x}, expected rounds={SERVICE_ROUNDS} "
                    f"progress={SERVICE_ROUNDS} checksum={expected:016x}")
            exercise_workers[cpu] = checksum
        exercise = dict(calls=calls, rounds=ex_rounds, progress=ex_progress,
                        mem_unit=mem_unit, sysinfo_checksum=sysinfo_hash,
                        worker_checksums=exercise_workers)
    if index != len(lines):
        raise ValueError(f"unexpected extra guest output line: {lines[index]!r}")
    result = dict(cpus=cpus, tids=tuple(tids), control=control, workers=workers,
                  service_calls=service_calls, final_offset=final_offset, seek_checksum=seek_hash,
                  lseek_calls=lseek_calls, control_total=control_total, service_total=service_total)
    if exercise is not None:
        result["native_exercise"] = exercise
    return result


def _require_int(row, key):
    if key not in row:
        raise RuntimeError(f"Missing service field {key}: {row}")
    value = row[key]
    if not isinstance(value, int) or isinstance(value, bool):
        raise RuntimeError(f"Malformed service field {key}: {row}")
    return value


def validate_profile(vcpus, rows, rounds, summary):
    """Validate existing B28 svcProfile/smpProfile evidence.

    B29 guest-stop telemetry is parsed separately from raw log lines and is
    never inferred from these aggregate counters.
    """
    if vcpus not in VCPUS:
        raise RuntimeError(f"stop baseline supports vCPU counts {VCPUS}, got {vcpus}")
    if not isinstance(rows, list) or not rows:
        raise RuntimeError(f"Missing Browser svcProfile rows: {rows!r}")
    seen = {}
    lseek = {}
    lseek_rows = []
    deferred_total = 0
    direct_total = 0
    for row in rows:
        if not isinstance(row, dict):
            raise RuntimeError(f"Malformed Browser service row: {row!r}")
        nr = _require_int(row, "nr")
        calls = _require_int(row, "calls")
        owner_us = _require_int(row, "owner_us")
        join_us = _require_int(row, "join_us")
        pending = _require_int(row, "pending")
        driver = _require_int(row, "driver")
        reason = row.get("reason")
        if not isinstance(reason, str) or not reason:
            raise RuntimeError(f"Malformed Browser service reason: {row!r}")
        if calls <= 0 or not 0 <= pending <= calls or not 0 <= driver <= calls:
            raise RuntimeError(f"Invalid Browser service call counts: {row!r}")
        if owner_us < 0 or join_us < 0:
            raise RuntimeError(f"Negative Browser service time: {row!r}")
        if reason == DIRECT and (owner_us or join_us or pending or driver):
            raise RuntimeError(f"Nonzero fields on direct Browser service row: {row!r}")
        key = (nr, reason)
        if key in seen:
            raise RuntimeError(f"Duplicate Browser service row: {row!r}")
        seen[key] = calls
        if reason == DIRECT:
            direct_total += calls
        elif reason != SOLO:
            deferred_total += calls
        if nr == LSEEK_NR:
            lseek[reason] = lseek.get(reason, 0) + calls
            lseek_rows.append(dict(row))
    total_lseek = sum(lseek.values())
    solo_lseek = lseek.get(SOLO, 0)
    direct_lseek = lseek.get(DIRECT, 0)
    fallback_lseek = total_lseek - solo_lseek - direct_lseek
    owner_reasons = {reason: calls for reason, calls in lseek.items() if reason not in (SOLO, DIRECT)}
    expected_total = SERVICE_ROUNDS + 2
    if total_lseek != expected_total:
        raise RuntimeError(f"Expected {expected_total} lseek calls, got {total_lseek}: {lseek}")
    if solo_lseek != 2:
        raise RuntimeError(f"Expected 2 solo lseek calls (setup/final), got {solo_lseek}: {lseek}")
    if direct_lseek != 0:
        raise RuntimeError(f"lseek must not be handled directly by Rust: {lseek}")
    if fallback_lseek != SERVICE_ROUNDS:
        raise RuntimeError(f"Expected {SERVICE_ROUNDS} parallel owner lseek fallbacks, got {fallback_lseek}: {lseek}")
    if owner_reasons != {EXPECTED_LSEEK_FALLBACK_REASON: SERVICE_ROUNDS}:
        raise RuntimeError(f"Unexpected lseek owner fallback reasons: {lseek}")

    if not isinstance(rounds, dict):
        raise RuntimeError(f"Missing Browser service rounds: {rounds!r}")
    if set(rounds) != _ROUND_KEYS:
        raise RuntimeError(f"Unexpected Browser service round fields: {sorted(rounds)}")
    for key in sorted(_ROUND_KEYS):
        value = rounds[key]
        if not isinstance(value, int) or isinstance(value, bool) or value < 0:
            raise RuntimeError(f"Missing or invalid Browser service round field {key}: {rounds!r}")
    if rounds["rounds"] < SERVICE_ROUNDS:
        raise RuntimeError(
            f"Expected at least {SERVICE_ROUNDS} service rounds for {SERVICE_ROUNDS} fallback lseeks: {rounds!r}")
    if rounds["unserved"] != 0:
        raise RuntimeError(f"Deferred service calls were not handled: {rounds!r}")
    check_owner_counters(vcpus, rounds)

    if not isinstance(summary, dict):
        raise RuntimeError(f"Missing Browser smpProfile summary: {summary!r}")
    if "vcpus" in summary:
        reporter_vcpus = summary["vcpus"]
        if (not isinstance(reporter_vcpus, int) or isinstance(reporter_vcpus, bool)
                or reporter_vcpus != vcpus):
            raise RuntimeError(f"Browser smpProfile vCPUs {reporter_vcpus!r} != {vcpus}")
    if "svc_deferred" not in summary:
        raise RuntimeError(f"Missing svc_deferred in Browser smpProfile summary: {summary!r}")
    deferred = summary["svc_deferred"]
    if not isinstance(deferred, int) or isinstance(deferred, bool) or deferred < 0:
        raise RuntimeError(f"Malformed svc_deferred in Browser smpProfile summary: {summary!r}")
    if deferred != deferred_total:
        raise RuntimeError(f"Service rows and svc_deferred disagree: {deferred_total} vs {deferred}")
    if deferred < fallback_lseek:
        raise RuntimeError(f"svc_deferred {deferred} is below lseek fallback count {fallback_lseek}")
    handled = 0
    for key in HANDLED_COUNTERS:
        if key not in summary:
            raise RuntimeError(f"Missing {key} in Browser smpProfile summary: {summary!r}")
        value = summary[key]
        if not isinstance(value, int) or isinstance(value, bool) or value < 0:
            raise RuntimeError(f"Malformed {key} in Browser smpProfile summary: {summary!r}")
        handled += value
    if handled != direct_total:
        raise RuntimeError(f"Direct service rows {direct_total} != lane handled counters {handled}")
    return {
        "vcpus": vcpus,
        "lseek_nr": LSEEK_NR,
        "lseek_total": total_lseek,
        "lseek_solo": solo_lseek,
        "lseek_direct": direct_lseek,
        "lseek_owner_fallbacks": fallback_lseek,
        "lseek_owner_reasons": owner_reasons,
        "lseek_rows": lseek_rows,
        "services": [dict(row) for row in rows],
        "rounds": rounds["rounds"],
        "rounds_evidence": dict(rounds),
        "joined_us": rounds["joined_us"],
        "unserved": rounds["unserved"],
        "pending_returns": rounds["pending_returns"],
        "urgent_drains": rounds["urgent_drains"],
        "svc_deferred": deferred,
        "smp": summary,
    }


def _canonical_console_line(line):
    value = str(line).strip()
    while True:
        match = _CONSOLE_PREFIX_RE.match(value)
        if not match:
            return value
        value = value[match.end():].strip()


def _parse_fields(payload, label, line, required=None):
    fields = {}
    for token in payload.split():
        match = _FIELD_RE.fullmatch(token)
        if not match:
            raise RuntimeError(f"Malformed {label} token {token!r}: {line}")
        key, value = match.groups()
        if key in fields:
            raise RuntimeError(f"Duplicate {label} field {key}: {line}")
        fields[key] = int(value)
    if required is not None and set(fields) != required:
        raise RuntimeError(f"Unexpected {label} fields {sorted(fields)}: {line}")
    return fields


def _strict_profile_records(log):
    row_count = 0
    rounds = []
    owners = []
    for raw in log:
        line = _canonical_console_line(raw)
        if "[browser-svc-rounds]" in line:
            if not line.startswith("[browser-svc-rounds]"):
                raise RuntimeError(f"Malformed Browser svcProfile rounds record: {raw!r}")
            rounds.append(_parse_fields(line[len("[browser-svc-rounds]"):], "svcProfile rounds",
                                        line, _ROUNDS_FIELDS))
        elif "[browser-svc-owner]" in line:
            if not line.startswith("[browser-svc-owner]"):
                raise RuntimeError(f"Malformed Browser svcProfile owner record: {raw!r}")
            owners.append(_parse_fields(line[len("[browser-svc-owner]"):], "svcProfile owner",
                                        line, _OWNER_FIELDS))
        elif "[browser-svc]" in line:
            if not _SVC_ROW_RE.fullmatch(line):
                raise RuntimeError(f"Malformed Browser svcProfile row: {raw!r}")
            row_count += 1
    if row_count == 0:
        raise RuntimeError("Missing Browser svcProfile rows")
    if len(rounds) != 1:
        raise RuntimeError(f"Expected one Browser svcProfile rounds record, got {rounds}")
    if len(owners) != 1:
        raise RuntimeError(f"Expected one Browser svcProfile owner record, got {owners}")
    return {**rounds[0], **owners[0]}


def _validate_jit_markers(log, vcpus):
    seen = {}
    for raw in log:
        line = _canonical_console_line(raw)
        if "jit_installed" not in line:
            continue
        match = _JIT_MARKER_RE.fullmatch(line)
        if not match:
            raise RuntimeError(f"Malformed Browser JIT marker: {raw!r}")
        lane = int(match.group(1))
        if lane >= vcpus:
            raise RuntimeError(f"Foreign Browser JIT lane {lane} for {vcpus} vCPUs: {raw!r}")
        if lane in seen:
            raise RuntimeError(f"Duplicate Browser JIT marker for lane {lane}: {raw!r}")
        seen[lane] = line
    missing = [lane for lane in range(vcpus) if lane not in seen]
    if missing:
        raise RuntimeError(f"Missing parallel JIT install on lane(s) {missing}: {log[-30:]}")
    return tuple(range(vcpus))


def _parse_guest_stop_records(log, vcpus):
    if vcpus not in VCPUS:
        raise RuntimeError(f"stop trace supports vCPU counts {VCPUS}, got {vcpus}")
    lane_limit = (1 << vcpus) - 1
    records = []
    generations = set()
    for raw in log:
        line = _canonical_console_line(raw)
        if "[guest-stop]" not in line:
            continue
        if not line.startswith("[guest-stop]"):
            raise RuntimeError(f"Malformed guest stop record: {raw!r}")
        match = _GUEST_STOP_RE.fullmatch(line)
        if not match:
            raise RuntimeError(f"Malformed guest stop record: {raw!r}")
        record = dict(zip(_STOP_FIELDS, map(int, match.groups())))
        if record["version"] != STOP_TRACE_VERSION:
            raise RuntimeError(f"Unsupported guest stop version: {record!r}")
        generation = record["generation"]
        if not 0 < generation <= MASK64:
            raise RuntimeError(f"Invalid guest stop generation: {record!r}")
        if generation in generations:
            raise RuntimeError(f"Duplicate guest stop generation {generation}: {record!r}")
        generations.add(generation)
        reason = record["reason"]
        if reason not in (STOP_REASON_NORMAL, STOP_REASON_SERVICE, STOP_REASON_FAULT_REPLAY,
                          STOP_REASON_WAIT, STOP_REASON_URGENT, STOP_REASON_MODE2):
            raise RuntimeError(f"Invalid guest stop reason: {record!r}")
        if record["terminal"] != STOP_TERMINAL_SUCCESS:
            raise RuntimeError(f"Guest stop terminal status is not success: {record!r}")
        if record["failed"] != 0 or record["failed_lane"] != STOP_FAILED_LANE_NONE:
            raise RuntimeError(f"Guest stop record reports failure: {record!r}")
        active = record["active"]
        if not 0 <= active <= lane_limit:
            raise RuntimeError(f"Invalid guest stop active mask: {record!r}")
        if reason != STOP_REASON_NORMAL and active == 0:
            raise RuntimeError(f"Stop cause on zero active mask: {record!r}")
        bits = record["bits"]
        if not 0 <= bits <= STOP_BITS_VALID:
            raise RuntimeError(f"Invalid guest stop bits: {record!r}")
        if not 0 <= record["duration_ns"] <= MASK64:
            raise RuntimeError(f"Invalid guest stop duration: {record!r}")
        lane = record["lane"]
        tid = record["tid"]
        if lane != STOP_LANE_NONE and not 0 <= lane < vcpus:
            raise RuntimeError(f"Invalid guest stop lane: {record!r}")
        if tid != STOP_TID_NONE and not 1 <= tid <= 0x7FFFFFFF:
            raise RuntimeError(f"Invalid guest stop tid: {record!r}")
        peers = record["peers"]
        remaining = record["remaining"]
        if not 0 <= peers <= lane_limit or not 0 <= remaining <= lane_limit:
            raise RuntimeError(f"Invalid guest stop peer masks: {record!r}")
        if lane == STOP_LANE_NONE:
            if tid != STOP_TID_NONE:
                raise RuntimeError(f"Senderless guest stop names a tid: {record!r}")
            if reason == STOP_REASON_NORMAL:
                if (peers != 0 or remaining != 0 or record["duration_ns"] != 0
                        or bits != 0):
                    raise RuntimeError(f"Normal guest stop has nonzero cause fields: {record!r}")
            else:
                if reason == STOP_REASON_MODE2:
                    pass
                elif reason in (STOP_REASON_SERVICE, STOP_REASON_URGENT):
                    required = STOP_BIT_SERVICE if reason == STOP_REASON_SERVICE else STOP_BIT_URGENT
                    if bits & required == 0:
                        raise RuntimeError(f"Ambient guest stop lacks matching stop bit: {record!r}")
                else:
                    raise RuntimeError(f"Senderless guest stop reason is not ambient/mode2: {record!r}")
                if peers != active:
                    raise RuntimeError(f"Senderless guest stop peers != active: {record!r}")
                if remaining & ~peers:
                    raise RuntimeError(f"Guest stop remaining tickets outside peers: {record!r}")
        else:
            if reason == STOP_REASON_NORMAL:
                raise RuntimeError(f"Normal guest stop names a lane: {record!r}")
            if reason == STOP_REASON_MODE2:
                raise RuntimeError(f"Mode2 guest stop names a lane: {record!r}")
            if active & (1 << lane) == 0:
                raise RuntimeError(f"Guest stop lane is not active: {record!r}")
            if peers != active & ~(1 << lane):
                raise RuntimeError(f"Guest stop peers mismatch active/lane: {record!r}")
            if remaining & ~peers:
                raise RuntimeError(f"Guest stop remaining tickets outside peers: {record!r}")
        records.append(record)
    return records


def _summarize_stop_trace(records):
    by_reason = {}
    patterns = {}
    attributed = 0
    ambient = 0
    normal = 0
    mode2 = 0
    stops = 0
    events = []
    for record in records:
        event = dict(record)
        events.append(event)
        reason = event["reason"]
        is_ambient = (reason in (STOP_REASON_SERVICE, STOP_REASON_URGENT)
                      and event["lane"] == STOP_LANE_NONE)
        bucket = by_reason.setdefault(str(reason), {
            "reason": reason,
            "name": STOP_REASON_NAMES[reason],
            "count": 0,
            "attributed": 0,
            "ambient": 0,
            "durations_ns": [],
        })
        bucket["count"] += 1
        bucket["durations_ns"].append(event["duration_ns"])
        if reason == STOP_REASON_NORMAL:
            normal += 1
        else:
            stops += 1
            if event["lane"] != STOP_LANE_NONE:
                attributed += 1
                bucket["attributed"] += 1
            elif is_ambient:
                ambient += 1
                bucket["ambient"] += 1
            if reason == STOP_REASON_MODE2:
                mode2 += 1
        key = (reason, event["peers"], event["remaining"])
        pattern = patterns.get(key)
        if pattern is None:
            pattern = {
                "reason": reason,
                "name": STOP_REASON_NAMES[reason],
                "peers": event["peers"],
                "remaining": event["remaining"],
                "count": 0,
            }
            patterns[key] = pattern
        pattern["count"] += 1
    return {
        "record_count": len(records),
        "stops": stops,
        "normal_terminals": normal,
        "attributed_stops": attributed,
        "ambient_stops": ambient,
        "mode2_stops": mode2,
        "by_reason": {key: by_reason[key] for key in sorted(by_reason, key=int)},
        "remaining_peer_patterns": [patterns[key] for key in sorted(patterns)],
        "events": events,
    }


def validate_no_stop_trace(log, label):
    for raw in log:
        line = _canonical_console_line(raw)
        if "[guest-stop]" in line:
            raise RuntimeError(f"Unexpected {label} guest stop record while disabled: {raw!r}")


def validate_stop_trace(log, vcpus):
    records = _parse_guest_stop_records(log, vcpus)
    if not records:
        raise RuntimeError("Missing B29 guest stop trace records")
    if not any(record["reason"] == STOP_REASON_SERVICE
               and record["active"].bit_count() >= 2 for record in records):
        raise RuntimeError("Missing multi-lane guest stop service/rendezvous evidence")
    return _summarize_stop_trace(records)


def validate_browser_console(log, vcpus, stop_trace=False):
    strict_rounds = _strict_profile_records(log)
    rows, rounds = read_services(log)
    if rounds != strict_rounds:
        raise RuntimeError(f"Browser svcProfile rounds disagree with raw records: {rounds} vs {strict_rounds}")
    summaries = []
    for raw in log:
        line = _canonical_console_line(raw)
        if "[browser-smp] repeated=" in line:
            summaries.append(line)
    if len(summaries) != 1:
        raise RuntimeError(f"Expected one Browser smpProfile summary, got {summaries}")
    summary_line = summaries[0]
    if not summary_line.startswith("[browser-smp]"):
        raise RuntimeError(f"Malformed Browser smpProfile summary: {summary_line!r}")
    counters = _parse_fields(summary_line[len("[browser-smp]"):], "smpProfile summary", summary_line)
    if "repeated" not in counters:
        raise RuntimeError(f"Missing repeated counter in Browser smpProfile summary: {summary_line}")
    lanes = _validate_jit_markers(log, vcpus)
    profile = validate_profile(vcpus, rows, rounds, counters)
    profile["jit_installed_lanes"] = lanes
    if stop_trace:
        trace = validate_stop_trace(log, vcpus)
        if trace["stops"] < profile["rounds"]:
            raise RuntimeError(
                f"Browser guest stop trace has {trace['stops']} non-normal tickets "
                f"below profiled service rounds {profile['rounds']}")
        profile["stop_trace"] = trace
    else:
        validate_no_stop_trace(log, "Browser")
    return profile


def compile_guest(zig, output, native_exercise=False):
    command = [zig, "cc", "-target", "aarch64-linux-musl", "-O3", "-static", "-pthread", "-std=c11",
               "-Wall", "-Wextra", "-Werror", "-s"]
    if native_exercise:
        command.append("-DSTOP_BASELINE_NATIVE_SYSINFO_EXERCISE=1")
    command.extend(["-o", str(output), str(HERE / "stop_baseline.c")])
    subprocess.run(command, check=True)
    return output


def probe_query(vcpus, stop_trace=False):
    query = f"vcpus={vcpus}&smpProfile=1&svcProfile=1"
    return query + "&stopTrace=1" if stop_trace else query


def run_browser(browser, site, guest, vcpus, stop_trace=False):
    with tempfile.TemporaryDirectory() as tmp:
        fixture = Path(tmp)
        write_fixture(fixture, guest.read_bytes())
        handler = functools.partial(handler_for(fixture), directory=str(site))
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            page = browser.new_page()
            result = page.locator("pre")
            log = []
            page_errors = []
            workers = []
            page.on("worker", lambda worker: workers.append(worker.url))
            page.on("console", lambda message: log.append(message.text))
            page.on("pageerror", lambda error: page_errors.append(str(error)))
            try:
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?{probe_query(vcpus, stop_trace)}")
                page.wait_for_selector("pre[data-exit], pre[data-error]", state="attached",
                                       timeout=WAIT_TIMEOUT_MS)
                if result.get_attribute("data-exit") != "0":
                    raise RuntimeError(f"{result.get_attribute('data-error') or 'guest failed'}\n"
                                       f"{result.text_content() or ''}\n{log[-30:]}")
                if page_errors:
                    raise RuntimeError(f"uncaught page errors: {page_errors}\n{log[-30:]}")
                if any("[WasmJIT]" in line and "failed" in line for line in log):
                    raise RuntimeError(f"Browser execution error\n{log[-30:]}")
                peers = sum("/dotnet.native." in url for url in workers)
                if peers != vcpus:
                    raise RuntimeError(f"expected {vcpus} pthread workers, got {workers}")
                output = result.text_content() or ""
                guest_result = validate_guest_output(output, vcpus)
                profile = validate_browser_console(log, vcpus, stop_trace=stop_trace)
                return guest_result, profile
            except Exception as exc:
                raise RuntimeError(
                    f"{exc}\n{result.inner_text()}\n{log[-30:]}\n{page_errors}") from exc
            finally:
                page.close()
                server.shutdown()
                thread.join()


def native_environment(stop_trace=False):
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(("PODISH_", "FIBERCPU_", "DYLD_", "DOTNET_STARTUP_HOOKS"))}
    env.pop("FIBERISH_TRACE_GUEST_STOPS", None)
    env.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0")
    if stop_trace:
        env["FIBERISH_TRACE_GUEST_STOPS"] = "1"
    return env


def run_native(cli, dotnet, guest, vcpus, stop_trace=False, native_exercise=None):
    if native_exercise is None:
        native_exercise = stop_trace
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp) / "root"
        (root / "bin").mkdir(parents=True)
        target = root / "bin" / "sh"
        target.write_bytes(guest.read_bytes())
        target.chmod(0o755)
        command = [str(cli)] if cli.suffix != ".dll" else [dotnet, str(cli)]
        result = subprocess.run(
            [*command, "run", "--rm", "--rootfs", str(root), "--log-driver", "none", "--memory", "1G",
             "--vcpus", str(vcpus), "-XX:JitMode=region", "--", "/bin/sh"],
            capture_output=True, text=True, timeout=WAIT_TIMEOUT_MS / 1000,
            env=native_environment(stop_trace))
        if result.returncode != 0:
            raise RuntimeError(f"Native guest exited {result.returncode}\n{result.stdout}\n{result.stderr}")
        guest_result = validate_guest_output(result.stdout, vcpus, native_exercise=native_exercise)
        stderr_lines = result.stderr.splitlines()
        if stop_trace:
            trace = validate_stop_trace(stderr_lines, vcpus)
            if native_exercise and trace["stops"] < SERVICE_ROUNDS:
                # The Native exercise performs one causal owner-service sysinfo
                # call per round; this is a lower bound, not exact attribution.
                raise RuntimeError(
                    f"Native sysinfo exercise trace has {trace['stops']} non-normal terminal "
                    f"events, expected at least {SERVICE_ROUNDS}")
        else:
            validate_no_stop_trace(stderr_lines, "Native")
            trace = None
        return guest_result, trace


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published SMP wwwroot")
    parser.add_argument("--cli", type=Path, help="Native Podish CLI executable or Podish.Cli.dll")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--chromium", type=Path, help="Chrome executable (defaults to channel chrome)")
    parser.add_argument("--zig", default="zig")
    parser.add_argument("--vcpus", type=int, nargs="+", default=list(VCPUS))
    parser.add_argument("--out", type=Path, help="Write JSON evidence report")
    parser.add_argument("--stop-trace", action="store_true",
                        help="Enable B29 guest-stop tracing and require raw records from each host")
    args = parser.parse_args()
    if any(vcpus not in VCPUS for vcpus in args.vcpus):
        parser.error(f"stop_baseline supports vCPU counts {VCPUS}")
    failures = []
    report = {"runs": []}
    with tempfile.TemporaryDirectory() as tmp:
        guest = compile_guest(args.zig, Path(tmp) / "stop_baseline")
        digest = hashlib.sha256(guest.read_bytes()).hexdigest()
        native_guest = None
        if args.cli and args.stop_trace:
            native_guest = compile_guest(
                args.zig, Path(tmp) / "stop_baseline_native_exercise", native_exercise=True)
        launch = {"executable_path": str(args.chromium)} if args.chromium else {"channel": "chrome"}
        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(**launch)
            try:
                print(f"ELF sha256={digest} Chrome={browser.version}", flush=True)
                report.update(sha256=digest, chrome=browser.version)
                if native_guest is not None:
                    exercise_digest = hashlib.sha256(native_guest.read_bytes()).hexdigest()
                    report["native_exercise_sha256"] = exercise_digest
                    print(f"Native exercise ELF sha256={exercise_digest} workload=lseek-control+sysinfo-exercise",
                          flush=True)
                for vcpus in args.vcpus:
                    try:
                        guest_result, profile = run_browser(
                            browser, args.site, guest, vcpus, stop_trace=args.stop_trace)
                        trace = profile.pop("stop_trace", None)
                        entry = {"host": "browser", "vcpus": vcpus, "workload": "browser-lseek-control",
                                 "guest": guest_result, "profile": profile}
                        if trace is not None:
                            entry["stop_trace"] = trace
                        report["runs"].append(entry)
                        print(f"browser vcpus={vcpus} workload=browser-lseek-control", flush=True)
                        print(json.dumps(entry, sort_keys=True), flush=True)
                    except Exception as exc:
                        failures.append(f"browser vcpus={vcpus}: {exc}")
                        print(f"browser vcpus={vcpus} FAILED\n{exc}", flush=True)
                if args.cli:
                    for vcpus in args.vcpus:
                        try:
                            exercise = args.stop_trace
                            run_guest = native_guest if exercise else guest
                            guest_result, trace = run_native(
                                args.cli, args.dotnet, run_guest, vcpus, stop_trace=args.stop_trace)
                            workload = ("native-lseek-control+sysinfo-exercise" if exercise
                                        else "native-lseek-control")
                            entry = {"host": "native", "vcpus": vcpus, "workload": workload,
                                     "guest": guest_result}
                            if exercise:
                                entry["service_exercise"] = guest_result["native_exercise"]
                            if trace is not None:
                                entry["stop_trace"] = trace
                            report["runs"].append(entry)
                            print(f"native vcpus={vcpus} workload={workload}", flush=True)
                            print(json.dumps(entry, sort_keys=True), flush=True)
                        except Exception as exc:
                            failures.append(f"native vcpus={vcpus}: {exc}")
                            print(f"native vcpus={vcpus} FAILED\n{exc}", flush=True)
            finally:
                browser.close()
    if args.out:
        args.out.write_text(json.dumps(report, indent=2, sort_keys=True) + "\n")
    if failures:
        raise SystemExit(f"{len(failures)} stop-baseline run(s) failed:\n" + "\n".join(failures))


if __name__ == "__main__":
    main()
