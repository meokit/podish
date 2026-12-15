#!/usr/bin/env python3
"""Run the B23e ready-lease switch proof guest on Chromium and Native AArch64.

The guest pins three CPU-bound pthreads per vCPU, releases complete overcommit
rounds behind a deterministic barrier, and verifies each independent worker
checksum, TID and placement. The runner requires the opt-in ready-lease trace
(`FIBERISH_TRACE_READY_LEASES=1` Native, `smpProfile=1` Browser) to contain a
real successful switch on a peer physical lane for N=2,3,4. Baseline runs may
only certify guest correctness; they never relax this acceptance contract.
"""
from dataclasses import dataclass
import argparse
import functools
import hashlib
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

THREADS_PER_CPU = 3
ROUNDS = 8
PASSES = 16
ITERATIONS = 160000
MAX_SAMPLES_PER_LANE = 2
MAX_CPUS = 4
WAIT_TIMEOUT_MS = 180000

_DECIMAL = r"(?:0|[1-9][0-9]*)"
_POSITIVE = r"[1-9][0-9]*"

_THREAD_RE = re.compile(
    rf"lease-switch-thread index=({_DECIMAL}) cpu=({_DECIMAL}) tid=({_POSITIVE}) checksum=({_DECIMAL})"
)
_SUMMARY_RE = re.compile(
    rf"lease-switch-ok cpus=({_POSITIVE}) threads=({_POSITIVE}) rounds=({_POSITIVE}) "
    rf"passes=({_POSITIVE}) iterations=({_POSITIVE}) checksum=({_DECIMAL}) owner_tid=({_POSITIVE})"
)
_SWITCH_RE = re.compile(
    rf"\[vcpu-switch\] submission=({_POSITIVE}) lane=({_DECIMAL}) first_tid=({_POSITIVE}) "
    rf"next_tid=({_POSITIVE}) first_work=({_POSITIVE}) next_work=({_POSITIVE})"
)
_CONSOLE_PREFIX_RE = re.compile(
    r"^\s*(?:console(?:\.[A-Za-z0-9_-]+)?\s*:\s*|\[console(?:\.[A-Za-z0-9_-]+)?\]\s*)"
)


_MASK64 = (1 << 64) - 1


@functools.lru_cache(maxsize=None)
def _compute_once(seed):
    value = (0x243F6A8885A308D3 ^ seed) & _MASK64
    for _ in range(ITERATIONS):
        value ^= value >> 12
        value ^= (value << 25) & _MASK64
        value ^= value >> 27
        value = (value * 0x2545F4914F6CDD1D) & _MASK64
    return value


def expected_worker_checksum(index):
    seed = ((index + 1) * 0x9E3779B97F4A7C15) & _MASK64
    return (_compute_once(seed) * ROUNDS * PASSES) & _MASK64


@dataclass(frozen=True)
class GuestWorker:
    index: int
    cpu: int
    tid: int
    checksum: int


@dataclass(frozen=True)
class GuestResult:
    cpus: int
    threads: int
    rounds: int
    iterations: int
    checksum: int
    owner_tid: int
    workers: tuple[GuestWorker, ...]

    @property
    def worker_tids(self):
        return frozenset(worker.tid for worker in self.workers)

    @property
    def worker_cpu_by_tid(self):
        return {worker.tid: worker.cpu for worker in self.workers}


@dataclass(frozen=True)
class SwitchRow:
    submission: int
    lane: int
    first_tid: int
    next_tid: int
    first_work: int
    next_work: int


@dataclass(frozen=True)
class SwitchReport:
    rows: tuple[SwitchRow, ...]
    peer_lanes: tuple[int, ...]
    samples_per_lane: dict[int, int]


def _guest_output_lines(output):
    lines = []
    for raw in output.splitlines():
        line = raw.strip()
        if not line:
            continue
        if ("[vcpu-switch]" in line or line.startswith("[vcpu-switch-summary]")
                or line.startswith("[ready-leases]")):
            continue
        lines.append(line)
    return lines


def validate_guest_output(output, vcpus):
    if not 1 <= vcpus <= MAX_CPUS:
        raise ValueError(f"unsupported vCPU count {vcpus}")
    threads = {}
    summary = None
    for line in _guest_output_lines(output):
        match = _THREAD_RE.fullmatch(line)
        if match:
            index, cpu, tid, checksum = map(int, match.groups())
            if index in threads:
                raise ValueError(f"duplicate guest thread index {index}")
            threads[index] = GuestWorker(index, cpu, tid, checksum)
            continue
        match = _SUMMARY_RE.fullmatch(line)
        if match:
            if summary is not None:
                raise ValueError("duplicate lease-switch-ok summary")
            summary = tuple(map(int, match.groups()))
            continue
        raise ValueError(f"unexpected guest output line: {line!r}")
    if summary is None:
        raise ValueError("missing lease-switch-ok summary")
    cpus, declared_threads, rounds, passes, iterations, total, owner_tid = summary
    expected_threads = vcpus * THREADS_PER_CPU
    if cpus != vcpus:
        raise ValueError(f"guest cpus={cpus}, expected {vcpus}")
    if declared_threads != expected_threads:
        raise ValueError(f"guest threads={declared_threads}, expected {expected_threads}")
    if rounds != ROUNDS or passes != PASSES or iterations != ITERATIONS:
        raise ValueError(
            f"guest rounds/passes/iterations {rounds}/{passes}/{iterations} do not match contract")
    if owner_tid in {worker.tid for worker in threads.values()}:
        raise ValueError("guest owner_tid collides with a worker TID")
    if len(threads) != expected_threads:
        raise ValueError(f"guest reported {len(threads)} worker lines, expected {expected_threads}")
    worker_tids = set()
    ordered = []
    for index in range(expected_threads):
        worker = threads.get(index)
        if worker is None:
            raise ValueError(f"missing guest worker index {index}")
        if worker.tid <= 0 or worker.tid in worker_tids:
            raise ValueError(f"invalid or duplicate guest worker TID {worker.tid}")
        if worker.tid == owner_tid:
            raise ValueError("guest worker TID equals owner TID")
        if worker.cpu != index % vcpus:
            raise ValueError(f"worker {index} reported cpu {worker.cpu}, expected {index % vcpus}")
        expected_checksum = expected_worker_checksum(index)
        if worker.checksum != expected_checksum:
            raise ValueError(
                f"worker {index} checksum {worker.checksum} != expected {expected_checksum}")
        worker_tids.add(worker.tid)
        ordered.append(worker)
    expected_total = sum(worker.checksum for worker in ordered) & ((1 << 64) - 1)
    if total != expected_total:
        raise ValueError(f"guest total checksum {total} != sum of worker checksums {expected_total}")
    return GuestResult(cpus, declared_threads, rounds, iterations, total, owner_tid, tuple(ordered))


def extract_switch_lines(chunks):
    if isinstance(chunks, str):
        chunks = [chunks]
    lines = []
    for chunk in chunks:
        if not chunk:
            continue
        for raw in str(chunk).splitlines():
            line = raw.strip()
            if "[vcpu-switch]" in line:
                lines.append(line)
    return lines


def _canonical_switch_line(line):
    line = line.strip()
    while True:
        match = _CONSOLE_PREFIX_RE.match(line)
        if not match:
            return line
        line = line[match.end():].strip()


def validate_switches(trace_lines, guest, vcpus):
    if not 1 <= vcpus <= MAX_CPUS:
        raise ValueError(f"unsupported vCPU count {vcpus}")
    owner_tid = guest.owner_tid
    valid_tids = guest.worker_tids | {owner_tid}
    tid_cpu = guest.worker_cpu_by_tid
    tid_cpu[owner_tid] = 0  # guest main is pinned to CPU 0
    rows = []
    seen_rows = set()
    seen_submission_lane = set()
    submission_tids = {}
    samples_per_lane = {}
    for raw in trace_lines:
        for line in str(raw).splitlines():
            line = _canonical_switch_line(line)
            match = _SWITCH_RE.fullmatch(line)
            if not match:
                raise ValueError(f"malformed vcpu-switch row: {line!r}")
            row = SwitchRow(*map(int, match.groups()))
            if row.submission <= 0:
                raise ValueError("vcpu-switch submission must be nonzero")
            if not 0 <= row.lane < vcpus:
                raise ValueError(f"vcpu-switch lane {row.lane} outside 0..{vcpus - 1}")
            if row.first_tid == row.next_tid:
                raise ValueError(f"vcpu-switch tasks are not distinct: tid={row.first_tid}")
            if row.first_tid not in valid_tids or row.next_tid not in valid_tids:
                raise ValueError(f"vcpu-switch row references an unvalidated guest TID: {line!r}")
            if tid_cpu[row.first_tid] != tid_cpu[row.next_tid]:
                raise ValueError(
                    f"vcpu-switch tasks are pinned to different guest CPUs: "
                    f"{row.first_tid}@{tid_cpu[row.first_tid]} and "
                    f"{row.next_tid}@{tid_cpu[row.next_tid]}")
            if row.first_work <= 0 or row.next_work <= 0:
                raise ValueError(f"vcpu-switch row has zero charged work: {line!r}")
            if row in seen_rows:
                raise ValueError(f"duplicate vcpu-switch row: {line!r}")
            key = (row.submission, row.lane)
            if key in seen_submission_lane:
                raise ValueError(f"duplicate vcpu-switch submission/lane {key}")
            used_tids = submission_tids.setdefault(row.submission, set())
            if row.first_tid in used_tids or row.next_tid in used_tids:
                raise ValueError(
                    f"same guest task appears in multiple lanes of submission {row.submission}: {line!r}")
            used_tids.update((row.first_tid, row.next_tid))
            seen_rows.add(row)
            seen_submission_lane.add(key)
            count = samples_per_lane.get(row.lane, 0) + 1
            if count > MAX_SAMPLES_PER_LANE:
                raise ValueError(f"more than {MAX_SAMPLES_PER_LANE} vcpu-switch samples for lane {row.lane}")
            samples_per_lane[row.lane] = count
            rows.append(row)
    # An incidental row involving the guest main owner task is valid syntax and
    # consumes a lane sample, but only two validated pinned workers on a peer
    # physical lane count as positive worker-switch proof.
    peer_rows = [
        row for row in rows
        if 0 < row.lane < vcpus and row.first_tid != owner_tid and row.next_tid != owner_tid
    ]
    peer_lanes = tuple(sorted({row.lane for row in peer_rows}))
    if vcpus > 1:
        if not rows:
            raise ValueError(f"missing [vcpu-switch] trace for {vcpus} vCPUs")
        if not peer_rows:
            raise ValueError(f"missing positive peer vCPU switch proof for {vcpus} vCPUs")
    return SwitchReport(tuple(rows), peer_lanes, samples_per_lane)


def validate_run_output(guest_output, trace_chunks, vcpus):
    guest = validate_guest_output(guest_output, vcpus)
    trace_lines = extract_switch_lines(trace_chunks)
    report = validate_switches(trace_lines, guest, vcpus)
    return guest, report


def compile_guest(zig, output):
    subprocess.run(
        [zig, "cc", "-target", "aarch64-linux-musl", "-O3", "-static", "-pthread", "-std=c11",
         "-Wall", "-Wextra", "-Werror", "-s", "-o", str(output), str(HERE / "lease_switch.c")],
        check=True)
    return output


def run_browser(browser, site, guest, vcpus):
    with tempfile.TemporaryDirectory() as tmp:
        fixture = Path(tmp)
        write_fixture(fixture, guest.read_bytes())
        handler = functools.partial(handler_for(fixture), directory=str(site))
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            page = browser.new_page()
            result = page.locator("pre")
            console_lines = []
            page_errors = []
            workers = []
            page.on("worker", lambda worker: workers.append(worker.url))
            page.on("console", lambda message: console_lines.append(message.text))
            page.on("pageerror", lambda error: page_errors.append(str(error)))
            try:
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?vcpus={vcpus}&smpProfile=1")
                page.wait_for_selector("pre[data-exit], pre[data-error]", state="attached",
                                       timeout=WAIT_TIMEOUT_MS)
                if result.get_attribute("data-exit") != "0":
                    raise RuntimeError(result.get_attribute("data-error") or "guest failed")
                if page_errors:
                    raise RuntimeError(f"uncaught page errors: {page_errors}")
                if any("[WasmJIT]" in line and "failed" in line for line in console_lines):
                    raise RuntimeError("Browser execution error")
                peers = sum("/dotnet.native." in url for url in workers)
                expected_workers = vcpus if vcpus > 1 else 0
                if peers != expected_workers:
                    raise RuntimeError(f"expected {expected_workers} pthread workers, got {workers}")
                output = result.text_content() or ""
                guest_result, report = validate_run_output(output, [*console_lines, output], vcpus)
                return output, guest_result, report
            except Exception as exc:
                raise RuntimeError(
                    f"{exc}\n{result.inner_text()}\n{console_lines[-30:]}\n{page_errors}") from exc
            finally:
                page.close()
                server.shutdown()
                thread.join()


def run_native(cli, dotnet, guest, vcpus):
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp) / "root"
        (root / "bin").mkdir(parents=True)
        target = root / "bin" / "sh"
        target.write_bytes(guest.read_bytes())
        target.chmod(0o755)
        command = [str(cli)] if cli.suffix != ".dll" else [dotnet, str(cli)]
        env = {key: value for key, value in os.environ.items()
               if not key.startswith(("PODISH_", "FIBERCPU_", "DYLD_", "DOTNET_STARTUP_HOOKS"))
               and key != "FIBERISH_TRACE_READY_LEASES"}
        env.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0",
                   FIBERISH_TRACE_READY_LEASES="1")
        result = subprocess.run(
            [*command, "run", "--rm", "--rootfs", str(root), "--log-driver", "none", "--memory", "1G",
             "--vcpus", str(vcpus), "-XX:JitMode=region", "--", "/bin/sh"],
            capture_output=True, text=True, timeout=WAIT_TIMEOUT_MS / 1000, env=env)
        if result.returncode != 0:
            raise RuntimeError(f"Native guest exited {result.returncode}\n{result.stdout}\n{result.stderr}")
        guest_result, report = validate_run_output(
            result.stdout, [result.stdout, result.stderr], vcpus)
        return result.stdout, guest_result, report


def _summary(vcpus, report):
    lanes = ",".join(f"{lane}:{report.samples_per_lane[lane]}" for lane in sorted(report.samples_per_lane))
    peers = ",".join(map(str, report.peer_lanes)) or "-"
    return f"switch-summary vcpus={vcpus} switches={len(report.rows)} peer_lanes={peers} lanes={lanes or '-'}"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published SMP wwwroot")
    parser.add_argument("--cli", type=Path, help="Native Podish CLI executable or Podish.Cli.dll")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--chromium", type=Path, help="Chrome executable (defaults to channel chrome)")
    parser.add_argument("--zig", default="zig")
    parser.add_argument("--vcpus", type=int, nargs="+", default=[1, 2, 3, 4])
    args = parser.parse_args()
    if any(vcpus < 1 or vcpus > MAX_CPUS for vcpus in args.vcpus):
        parser.error("lease_switch supports 1-4 vCPUs")
    with tempfile.TemporaryDirectory() as tmp:
        guest = compile_guest(args.zig, Path(tmp) / "lease_switch_guest")
        digest = hashlib.sha256(guest.read_bytes()).hexdigest()
        launch = {"executable_path": str(args.chromium)} if args.chromium else {"channel": "chrome"}
        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(**launch)
            try:
                print(f"ELF sha256={digest} Chrome={browser.version}", flush=True)
                for vcpus in args.vcpus:
                    output, _, report = run_browser(browser, args.site, guest, vcpus)
                    print(f"browser vcpus={vcpus}", flush=True)
                    print(output.strip(), flush=True)
                    print(_summary(vcpus, report), flush=True)
                if args.cli:
                    for vcpus in args.vcpus:
                        output, _, report = run_native(args.cli, args.dotnet, guest, vcpus)
                        print(f"native vcpus={vcpus}", flush=True)
                        print(output.strip(), flush=True)
                        print(_summary(vcpus, report), flush=True)
            finally:
                browser.close()


if __name__ == "__main__":
    main()
