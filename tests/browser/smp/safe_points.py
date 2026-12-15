#!/usr/bin/env python3
"""Run the B26/B27 safe-point acceptance guest on Chromium and Native AArch64.

Cases are isolated inside the guest so every failure or unsupported case is
reported without masking earlier results. The runner requires exact structured
checksums/payloads and does not infer scheduling from timings or from the
number of prewarmed workers (which may change in batch 25).
"""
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

CASE_NAMES = ("signals", "timerfd", "group_exit", "mm_reuse", "fork_cow")
DATA_ROUNDS = 24
DATA_WORDS = 1024
CODE_ROUNDS = 12
CODE_PAYLOAD_SUM = sum(0x100 + round_no for round_no in range(1, CODE_ROUNDS + 1))
FORK_PAGES = 2
FORK_WORDS = 1024
WAIT_TIMEOUT_MS = 180000


def expected_mm_data_checksum():
    total = 0
    for round_no in range(1, DATA_ROUNDS + 1):
        seed = (0x9E3779B9 * round_no + 0x12345678) & 0xFFFFFFFF
        round_sum = 0
        for index in range(DATA_WORDS):
            round_sum = (round_sum + (seed ^ ((index * 2654435761) & 0xFFFFFFFF))) & 0xFFFFFFFF
        total = (total + round_sum) & 0xFFFFFFFF
    return total


def expected_fork_checksum():
    total = 0
    for index in range(FORK_PAGES * FORK_WORDS):
        total += 0x13579BDF ^ ((index * 0x9E3779B1) & 0xFFFFFFFF)
    return total


EXPECTED_MM_DATA = expected_mm_data_checksum()
EXPECTED_FORK = expected_fork_checksum()

_CASE_RE = re.compile(r"safe-points-case name=([a-z_]+) status=([a-z]+)(?: .*)?")
_SIGNALS_RE = re.compile(
    r"safe-points-signals-ok owner_tid=([0-9]+) targeted_tid=([0-9]+) process_tid=([0-9]+) "
    r"targeted_count=([0-9]+) process_count=([0-9]+) restart_payload=([0-9]+)"
)
_TIMERFD_RE = re.compile(
    r"safe-points-timerfd-ok owner_tid=([0-9]+) order=([0-9]+) count_a=([0-9]+) "
    r"count_b=([0-9]+) payload=([0-9]+)"
)
_EXIT_RE = re.compile(
    r"safe-points-exit-ok owner_tid=([0-9]+) child_status=([0-9]+) sleeping=([0-9]+) payload=([0-9]+)"
)
_MM_RE = re.compile(
    r"safe-points-mm-ok owner_tid=([0-9]+) data_rounds=([0-9]+) code_rounds=([0-9]+) "
    r"data_checksum=([0-9]+) code_checksum=([0-9]+)"
)
_FORK_RE = re.compile(
    r"safe-points-fork-cow-ok owner_tid=([0-9]+) child_status=([0-9]+) "
    r"payload_checksum=([0-9]+) peer_checks=([0-9]+) peer_bad=([0-9]+)"
)
_SUMMARY_RE = re.compile(
    r"safe-points-summary cases=([0-9]+) ok=([0-9]+) failed=([0-9]+) unsupported=([0-9]+)"
)


def validate_output(output):
    lines = [line.strip() for line in output.splitlines() if line.strip()]
    cases = {}
    ok_lines = {}
    summary = None
    for line in lines:
        match = _CASE_RE.fullmatch(line)
        if match:
            name, status = match.groups()
            if name in cases:
                raise ValueError(f"duplicate case result for {name}")
            if name not in CASE_NAMES:
                raise ValueError(f"unknown case name {name}")
            cases[name] = status
            continue
        match = _SUMMARY_RE.fullmatch(line)
        if match:
            if summary is not None:
                raise ValueError("duplicate safe-points summary")
            summary = tuple(map(int, match.groups()))
            continue
        match = _SIGNALS_RE.fullmatch(line)
        if match:
            owner, targeted, process, targeted_count, process_count, payload = map(int, match.groups())
            if owner <= 0 or targeted <= 0 or process <= 0:
                raise ValueError("signals: invalid TIDs")
            if owner in (targeted, process) or targeted == process:
                raise ValueError("signals: owner/target/process TIDs are not distinct")
            if (targeted_count, process_count, payload) != (1, 1, 90):
                raise ValueError(f"signals: unexpected values {match.groups()}")
            ok_lines.setdefault("signals_ok", line)
            continue
        match = _TIMERFD_RE.fullmatch(line)
        if match:
            owner, order, count_a, count_b, payload = map(int, match.groups())
            if owner <= 0 or (order, count_a, count_b, payload) != (12, 1, 1, 258):
                raise ValueError(f"timerfd: unexpected values {match.groups()}")
            ok_lines.setdefault("timerfd_ok", line)
            continue
        match = _EXIT_RE.fullmatch(line)
        if match:
            owner, child_status, sleeping, payload = map(int, match.groups())
            if owner <= 0 or (child_status, sleeping, payload) != (42, 1, 42):
                raise ValueError(f"group_exit: unexpected values {match.groups()}")
            ok_lines.setdefault("group_exit_ok", line)
            continue
        match = _MM_RE.fullmatch(line)
        if match:
            owner, data_rounds, code_rounds, data_checksum, code_checksum = map(int, match.groups())
            if owner <= 0 or data_rounds != DATA_ROUNDS or code_rounds != CODE_ROUNDS:
                raise ValueError(f"mm_reuse: unexpected rounds {match.groups()}")
            if data_checksum != EXPECTED_MM_DATA or code_checksum != CODE_PAYLOAD_SUM:
                raise ValueError(
                    f"mm_reuse: checksum {data_checksum}/{code_checksum} != "
                    f"{EXPECTED_MM_DATA}/{CODE_PAYLOAD_SUM}")
            ok_lines.setdefault("mm_reuse_ok", line)
            continue
        match = _FORK_RE.fullmatch(line)
        if match:
            owner, child_status, payload_checksum, peer_checks, peer_bad = map(int, match.groups())
            if owner <= 0 or child_status != 42 or peer_bad != 0 or peer_checks <= 0:
                raise ValueError(f"fork_cow: unexpected values {match.groups()}")
            if payload_checksum != EXPECTED_FORK:
                raise ValueError(f"fork_cow: payload checksum {payload_checksum} != {EXPECTED_FORK}")
            ok_lines.setdefault("fork_cow_ok", line)
            continue
        if line.startswith("safe-points-") and ("-unsupported" in line or "-failed" in line):
            continue
        raise ValueError(f"unexpected guest output line: {line!r}")
    problems = []
    for name in CASE_NAMES:
        if cases.get(name) != "ok":
            problems.append(f"case {name} status={cases.get(name, 'missing')}")
        if f"{name}_ok" not in ok_lines:
            problems.append(f"case {name} missing ok line")
    if summary != (len(CASE_NAMES), len(CASE_NAMES), 0, 0):
        problems.append(f"summary={summary}")
    if problems:
        raise RuntimeError("safe-points guest failure: " + "; ".join(problems) + f"\n{output}")
    return cases, summary


def compile_guest(zig, output):
    subprocess.run(
        [zig, "cc", "-target", "aarch64-linux-musl", "-O3", "-static", "-pthread", "-std=c11",
         "-Wall", "-Wextra", "-Werror", "-s", "-o", str(output), str(HERE / "safe_points.c")],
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
            log = []
            page_errors = []
            page.on("console", lambda message: log.append(message.text))
            page.on("pageerror", lambda error: page_errors.append(str(error)))
            try:
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?vcpus={vcpus}&smpProfile=0")
                page.wait_for_selector("pre[data-exit], pre[data-error]", state="attached",
                                       timeout=WAIT_TIMEOUT_MS)
                output = result.text_content() or ""
                if result.get_attribute("data-exit") != "0":
                    error = result.get_attribute("data-error") or "guest failed"
                    raise RuntimeError(f"{error}\n{output}\n{log[-30:]}")
                if page_errors:
                    raise RuntimeError(f"uncaught page errors: {page_errors}\n{output}")
                if any("[WasmJIT]" in line and "failed" in line for line in log):
                    raise RuntimeError(f"Browser execution error\n{output}\n{log[-30:]}")
                cases, summary = validate_output(output)
                return output, cases, summary
            except Exception as exc:
                raise RuntimeError(f"{exc}\n{result.inner_text()}\n{log[-30:]}\n{page_errors}") from exc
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
               if not key.startswith(("PODISH_", "FIBERCPU_", "DYLD_", "DOTNET_STARTUP_HOOKS"))}
        env.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0")
        result = subprocess.run(
            [*command, "run", "--rm", "--rootfs", str(root), "--log-driver", "none", "--memory", "1G",
             "--vcpus", str(vcpus), "-XX:JitMode=region", "--", "/bin/sh"],
            capture_output=True, text=True, timeout=WAIT_TIMEOUT_MS / 1000, env=env)
        if result.returncode != 0:
            raise RuntimeError(f"Native guest exited {result.returncode}\n{result.stdout}\n{result.stderr}")
        cases, summary = validate_output(result.stdout)
        return result.stdout, cases, summary


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published SMP wwwroot")
    parser.add_argument("--cli", type=Path, help="Native Podish CLI executable or Podish.Cli.dll")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--chromium", type=Path, help="Chrome executable (defaults to channel chrome)")
    parser.add_argument("--zig", default="zig")
    parser.add_argument("--vcpus", type=int, nargs="+", default=[1, 2, 4])
    args = parser.parse_args()
    if any(vcpus < 1 or vcpus > 4 for vcpus in args.vcpus):
        parser.error("safe_points supports 1-4 vCPUs")
    failures = []
    with tempfile.TemporaryDirectory() as tmp:
        guest = compile_guest(args.zig, Path(tmp) / "safe_points_guest")
        digest = hashlib.sha256(guest.read_bytes()).hexdigest()
        launch = {"executable_path": str(args.chromium)} if args.chromium else {"channel": "chrome"}
        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(**launch)
            try:
                print(f"ELF sha256={digest} Chrome={browser.version}", flush=True)
                for vcpus in args.vcpus:
                    try:
                        output, _, _ = run_browser(browser, args.site, guest, vcpus)
                        print(f"browser vcpus={vcpus}", flush=True)
                        print(output.strip(), flush=True)
                    except Exception as exc:
                        failures.append(f"browser vcpus={vcpus}: {exc}")
                        print(f"browser vcpus={vcpus} FAILED\n{exc}", flush=True)
                if args.cli:
                    for vcpus in args.vcpus:
                        try:
                            output, _, _ = run_native(args.cli, args.dotnet, guest, vcpus)
                            print(f"native vcpus={vcpus}", flush=True)
                            print(output.strip(), flush=True)
                        except Exception as exc:
                            failures.append(f"native vcpus={vcpus}: {exc}")
                            print(f"native vcpus={vcpus} FAILED\n{exc}", flush=True)
            finally:
                browser.close()
    if failures:
        raise SystemExit(f"{len(failures)} run(s) failed:\n" + "\n".join(failures))


if __name__ == "__main__":
    main()
