#!/usr/bin/env python3
"""Exercise a published browser guest and compare the same AArch64 ELF on Native."""
import argparse
import functools
import hashlib
import json
import os
from pathlib import Path
import re
from statistics import median
import subprocess
import sys
import tempfile
from threading import Event, Thread

from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
from cold_file_io import ProbeServer, handler_for, write_fixture

CPUS = (1, 2, 4)
CASES = ("compute", "buffer")


def read_services(log):
    rows = []
    rounds = None
    owner = None
    for line in log:
        if "[browser-svc-owner]" in line:
            if owner is not None:
                raise RuntimeError(f"Duplicate Browser service owner record: {line}")
            counters = {}
            for token in line.split("[browser-svc-owner]", 1)[1].split():
                match = re.fullmatch(r"(\w+)=(\d+)", token)
                if not match or match[1] in counters:
                    raise RuntimeError(f"Invalid Browser service owner record: {line}")
                counters[match[1]] = int(match[2])
            if set(counters) != {"pending_returns", "urgent_drains"}:
                raise RuntimeError(f"Invalid Browser service owner record: {line}")
            owner = counters
        elif "[browser-svc]" in line:
            match = re.search(r"\[browser-svc\] nr=(-?\d+) reason=(\w+) calls=(\d+) owner_us=(\d+) join_us=(\d+) pending=(\d+) driver=(\d+)", line)
            if not match:
                raise RuntimeError(f"Invalid service record: {line}")
            rows.append(dict(nr=int(match[1]), reason=match[2], calls=int(match[3]), owner_us=int(match[4]),
                             join_us=int(match[5]), pending=int(match[6]), driver=int(match[7])))
        elif "[browser-svc-rounds]" in line:
            rounds = {k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", line.split("[browser-svc-rounds]")[1])}
    if not rows or rounds is None or not {"rounds", "joined_us", "unserved"} <= rounds.keys():
        raise RuntimeError("Missing Browser service profile")
    if owner is not None:
        overlap = owner.keys() & rounds.keys()
        if overlap:
            raise RuntimeError(f"Conflicting Browser service owner counters: {sorted(overlap)}")
        rounds.update(owner)
    return rows, rounds


def run_browser(browser, site, guest, count, profile, metrics=None, *, service_profile=None, service_rounds=None):
    with tempfile.TemporaryDirectory() as tmp:
        fixture = Path(tmp)
        write_fixture(fixture, guest.read_bytes())
        release = Event()
        release.set()
        handler = functools.partial(handler_for(fixture, Event(), release), directory=str(site))
        with ProbeServer(("127.0.0.1", 0), handler) as server:
            Thread(target=server.serve_forever, daemon=True).start()
            page = browser.new_page()
            log = []
            workers = []
            page.on("worker", lambda worker: workers.append(worker.url))
            page.on("console", lambda msg: log.append(msg.text))
            page.on("pageerror", lambda exc: log.append(f"pageerror: {exc}"))
            try:
                query = f"vcpus={count}&smpProfile={int(profile)}"
                if service_profile is not None:
                    query += "&svcProfile=1"
                page.goto(f"http://127.0.0.1:{server.server_port}/probe?{query}")
                page.wait_for_selector("pre[data-exit],pre[data-error]", state="attached", timeout=60000)
                result = page.locator("pre")
                if result.get_attribute("data-exit") != "0":
                    raise RuntimeError(result.evaluate("e => e.outerHTML"))
                if any("pageerror:" in line or "[WasmJIT]" in line and "failed" in line for line in log):
                    raise RuntimeError("Browser execution error")
                peers = sum("/dotnet.native." in url for url in workers)
                expected_workers = count if count > 1 else 0
                if peers != expected_workers:
                    raise RuntimeError(f"Expected {expected_workers} pthread workers, got {workers}")
                if profile and count > 1:
                    for i in range(count):
                        if not any(f"[browser-smp] lane={i} jit_installed" in line for line in log):
                            raise RuntimeError(f"No parallel JIT install on lane {i}")
                    if metrics is not None:
                        summary = next((line for line in log if "[browser-smp] repeated=" in line), None)
                        if not summary:
                            raise RuntimeError("Missing Browser scheduling and JIT counters")
                        metrics.append(dict(vcpus=count, **{k: int(v) for k, v in re.findall(r"(\w+)=(\d+)", summary)}))
                if service_profile is not None:
                    rows, rounds = read_services(log)
                    service_profile.extend(rows)
                    if service_rounds is not None:
                        service_rounds.update(rounds)
                return result.text_content()
            except Exception:
                print(*log[-25:], sep="\n", file=sys.stderr)
                raise
            finally:
                page.close()
                server.shutdown()


def compile_guest(guest, src, scale=1):
    subprocess.run(["zig", "cc", "-target", "aarch64-linux-musl", "-O3", "-static", "-pthread",
                    f"-DSCALE={scale}", "-s", "-o", guest, src], check=True)


def compile_stress(guest, name, args):
    src = HERE.parents[1] / "aarch64" / f"smp-{name}-stress.c"
    wrapper = guest.parent / "stress.c"
    argv = ", ".join(json.dumps(arg) for arg in [name, *args])
    wrapper.write_text(f'''#define main stress_main
#include "{src}"
#undef main
int main(void) {{
    char *args[] = {{{argv}, NULL}};
    return stress_main({len(args) + 1}, args);
}}
''')
    compile_guest(guest, wrapper)
    wrapper.unlink()


def stress(browser, site, guest):
    for name, args in [("futex", ["200"]), ("futex", ["200", "queued"]),
                       ("fault", ["128"]), ("fault", ["64", "--processes"]),
                       ("syscall", ["fd", "100"]), ("syscall", ["clock", "100"])]:
        compile_stress(guest, name, args)
        print(name, *args, run_browser(browser, site, guest, 4, False).strip(), flush=True)


def run_native(args, root, count, trace=None):
    env = {key: val for key, val in os.environ.items()
           if not key.startswith(("PODISH_", "FIBERCPU_", "DYLD_", "DOTNET_STARTUP_HOOKS"))}
    env.update(PODISH_SKIP_BLOCKS_EXPORT="1", DOTNET_TieredCompilation="0")
    if trace is not None:
        env["FIBERCPU_ARM_JIT_TRACE"] = str(trace)
    return subprocess.check_output([args.dotnet, args.cli, "run", "--rm", "--rootfs", root,
                                    "--log-driver", "none", "--memory", "1G", "--vcpus", str(count),
                                    "-XX:JitMode=region", "--", "/bin/sh"], text=True, timeout=60, env=env)


def compare(args, browser, guest):
    compile_guest(guest, HERE / "guest.c", args.scale)
    report = dict(sha256=hashlib.sha256(guest.read_bytes()).hexdigest(), chrome=browser.version,
                  cpus=CPUS, scale=args.scale, jit="region", samples_ns={}, speedups={}, relative={}, browser_profile=[])
    with tempfile.TemporaryDirectory() as tmp:
        trace = Path(tmp) / "native.trace"
        run_native(args, guest.parents[1], 4, trace)
        if not trace.exists() or "arm_parallel_install" not in trace.read_text().splitlines():
            raise RuntimeError("No Native parallel JIT installation")
    reference = None
    for repeat in range(args.repeat):
        for i in range(len(CPUS)):
            count = CPUS[(i + repeat) % len(CPUS)]
            for host in ("native", "browser"):
                text = (run_native(args, guest.parents[1], count) if host == "native" else
                        run_browser(browser, args.site, guest, count, True, report["browser_profile"]))
                rows = re.findall(r"sample (\w+) (\d+) (\d+) ([0-9a-f]{16})", text)
                checks = {(case, int(trial)): value for case, trial, ns, value in rows}
                if (f"cpus={count}" not in text or len(rows) != 14 or
                        set(checks) != {(k, t) for k in CASES for t in range(7)}):
                    raise RuntimeError(f"Invalid {host} output: {text}")
                if reference is None:
                    reference = checks
                if reference != checks:
                    raise RuntimeError(f"Checksum mismatch on {host} x{count}: {checks}")
                times = report["samples_ns"].setdefault(host, {})
                for case, trial, ns, value in rows:
                    times.setdefault(case, {}).setdefault(count, []).append(int(ns))
                print(repeat, count, host, *(f"{key}={median(times[key][count])/1e6:.3f}ms" for key in CASES),
                      flush=True)
    for host, samples in report["samples_ns"].items():
        report["speedups"][host] = {case: [median(rows[1])/median(rows[n]) for n in CPUS]
                                     for case, rows in samples.items()}
    for case in CASES:
        report["relative"][case] = [b/n for b, n in zip(report["speedups"]["browser"][case],
                                                        report["speedups"]["native"][case])]
    print(json.dumps({k: v for k, v in report.items() if k != "samples_ns"}, indent=2))
    if args.out:
        args.out.write_text(json.dumps(report, indent=2) + "\n")
    if any(min(ratios[1:]) < args.minimum for ratios in report["relative"].values()):
        raise RuntimeError(f"Browser scaling below {args.minimum:.0%} of Native")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published SMP wwwroot")
    parser.add_argument("--cli", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--repeat", type=int, default=3)
    parser.add_argument("--scale", type=int, choices=(1, 2, 4, 8), default=1)
    parser.add_argument("--minimum", type=float, default=0.90)
    parser.add_argument("--stress", action="store_true")
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    if args.repeat < 1:
        parser.error("--repeat must be positive")
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as p:
        guest = Path(tmp) / "bin/sh"
        guest.parent.mkdir()
        browser = p.chromium.launch(channel="chrome")
        if args.stress:
            stress(browser, args.site, guest)
        compare(args, browser, guest)
        browser.close()
