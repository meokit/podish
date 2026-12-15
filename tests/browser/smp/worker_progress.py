#!/usr/bin/env python3
"""Run the shared worker-progress guest on Chromium and optionally Native CLI.

The guest stresses task churn above the vCPU count, pinned work beside a parked
reader, futex sleep/wake handoffs, task identity, affinity, cross-thread signal
interruption/restart, and thread exit.  All progress checks are causal: a parked
task is observed sleeping through procfs before signals or independent work, and
futex wakes retry until one registered waiter is actually awakened.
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

THREADS = 12
WAVES = 3
ROUNDS = 8
DETERMINISTIC_STEPS = 256
DETERMINISTIC_PAYLOAD = 0x5A5A
STRESS_PAYLOAD = 0x1234
FUTEX_SIGNAL_PAYLOAD = 0x4321
PIPE_BYTE = 0x5A


def expected_checksums(vcpus):
    deterministic = DETERMINISTIC_STEPS * (DETERMINISTIC_STEPS + 1) // 2 * vcpus * (vcpus + 1) // 2
    stress = WAVES * (
        THREADS * 1000 * ROUNDS * (ROUNDS + 1) // 2 + ROUNDS * THREADS * (THREADS - 1) // 2
    )
    signal = FUTEX_SIGNAL_PAYLOAD + PIPE_BYTE
    return deterministic, stress, signal, deterministic + stress + signal


def validate_output(output, vcpus):
    deterministic, stress, signal, total = expected_checksums(vcpus)
    lines = [line.strip() for line in output.splitlines() if line.strip()]
    match = re.fullmatch(
        r"deterministic-ok cpus=(\d+) pinned=(\d+) progress=(\d+) checksum=(\d+) payload=(\d+)",
        lines[0] if lines else "")
    if not match:
        raise RuntimeError(f"missing deterministic result: {output}")
    if tuple(map(int, match.groups())) != (
            vcpus, vcpus, vcpus * DETERMINISTIC_STEPS, deterministic, DETERMINISTIC_PAYLOAD):
        raise RuntimeError(f"unexpected deterministic result: {match.group(0)}")
    match = re.fullmatch(
        r"stress-ok cpus=(\d+) waves=(\d+) threads=(\d+) rounds=(\d+) handoffs=(\d+) tids=(\d+) "
        r"checksum=(\d+) reader_payload=(\d+)", lines[1] if len(lines) > 1 else "")
    if not match:
        raise RuntimeError(f"missing stress result: {output}")
    if tuple(map(int, match.groups())) != (
            vcpus, WAVES, THREADS, ROUNDS, WAVES * THREADS * ROUNDS, WAVES * THREADS,
            stress, STRESS_PAYLOAD):
        raise RuntimeError(f"unexpected stress result: {match.group(0)}")
    match = re.fullmatch(
        r"signal-ok futex_payload=(\d+) interrupted=(\d+) restarted=(\d+) pipe_byte=(\d+) "
        r"pipe_reads=(\d+) main_signals=(\d+)", lines[2] if len(lines) > 2 else "")
    if not match:
        raise RuntimeError(f"missing signal result: {output}")
    if tuple(map(int, match.groups())) != (
            FUTEX_SIGNAL_PAYLOAD, 1, 1, PIPE_BYTE, 1, 0):
        raise RuntimeError(f"unexpected signal result: {match.group(0)}")
    if (lines[3] if len(lines) > 3 else "") != "exit-ok signal_exit=1 retired=1 replacement=1 main_signals=0":
        raise RuntimeError(f"missing exit result: {output}")
    match = re.fullmatch(
        r"worker-progress-ok cpus=(\d+) deterministic=(\d+) stress=(\d+) signal=(\d+) "
        r"checksum=(\d+) main_signals=(\d+)", lines[4] if len(lines) > 4 else "")
    if not match:
        raise RuntimeError(f"missing final result: {output}")
    if tuple(map(int, match.groups())) != (vcpus, deterministic, stress, signal, total, 0):
        raise RuntimeError(f"unexpected final result: {match.group(0)}")
    if len(lines) != 5:
        raise RuntimeError(f"unexpected extra output lines: {output}")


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
            workers = []
            page.on("worker", lambda worker: workers.append(worker.url))
            page.on("console", lambda message: log.append(f"console: {message.text}"))
            page.on("pageerror", lambda error: log.append(f"pageerror: {error}"))
            try:
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?vcpus={vcpus}&smpProfile=0")
                page.wait_for_selector("pre[data-exit], pre[data-error]", state="attached", timeout=90000)
                if result.get_attribute("data-exit") != "0":
                    raise RuntimeError(result.get_attribute("data-error") or "guest failed")
                if any("pageerror:" in line or ("[WasmJIT]" in line and "failed" in line) for line in log):
                    raise RuntimeError("Browser execution error")
                peers = sum("/dotnet.native." in url for url in workers)
                expected_workers = vcpus if vcpus > 1 else 0
                if peers != expected_workers:
                    raise RuntimeError(f"expected {expected_workers} pthread workers, got {workers}")
                output = result.text_content()
                validate_output(output, vcpus)
                return output
            except Exception as exc:
                raise RuntimeError(f"{exc}\n{result.inner_text()}\n{log[-30:]}") from exc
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
            capture_output=True, text=True, timeout=90, env=env)
        if result.returncode != 0:
            raise RuntimeError(f"Native guest exited {result.returncode}\n{result.stdout}\n{result.stderr}")
        validate_output(result.stdout, vcpus)
        return result.stdout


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
        parser.error("worker_progress supports 1-4 vCPUs")
    with tempfile.TemporaryDirectory() as tmp:
        guest = Path(tmp) / "guest"
        subprocess.run([args.zig, "cc", "-target", "aarch64-linux-musl", "-O3", "-static", "-pthread",
                        "-s", "-o", guest, HERE / "worker_progress.c"], check=True)
        digest = hashlib.sha256(guest.read_bytes()).hexdigest()
        launch = {"executable_path": str(args.chromium)} if args.chromium else {"channel": "chrome"}
        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(**launch)
            try:
                print(f"ELF sha256={digest} Chrome={browser.version}", flush=True)
                for vcpus in args.vcpus:
                    output = run_browser(browser, args.site, guest, vcpus)
                    print(f"browser vcpus={vcpus}", flush=True)
                    print(output.strip(), flush=True)
                if args.cli:
                    for vcpus in args.vcpus:
                        output = run_native(args.cli, args.dotnet, guest, vcpus)
                        print(f"native vcpus={vcpus}", flush=True)
                        print(output.strip(), flush=True)
            finally:
                browser.close()


if __name__ == "__main__":
    main()
