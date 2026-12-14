#!/usr/bin/env python3
"""Paired Browser timings with and without direct Rust dispatch on the same guest ELF."""
import argparse
import hashlib
import json
from pathlib import Path
import re
from statistics import median
import tempfile

from playwright.sync_api import sync_playwright

from compare import compile_stress, run_browser


def compare(browser, site, guest, mode, iterations, count, repeat):
    samples = {True: [], False: []}
    for trial in range(repeat):
        # Alternate order to reduce systematic bias from caches and thermal changes.
        for direct in ((True, False) if trial % 2 == 0 else (False, True)):
            output = run_browser(browser, site, guest, count, False, disable_rust_svc=not direct)
            match = re.search(rf"syscall-{mode}=(\d+) time=(\d+\.\d+)", output)
            if not match or int(match[1]) != 10 * iterations or float(match[2]) <= 0:
                raise RuntimeError(f"Invalid timing or checksum: {output}")
            samples[direct].append(round(1000 * float(match[2]), 3))
    print(json.dumps(dict(chrome=browser.version, mode=mode, vcpus=count, iterations=iterations,
                          sha256=hashlib.sha256(guest.read_bytes()).hexdigest(),
                          direct_ms=samples[True], deferred_ms=samples[False],
                          speedup=round(median(samples[False]) / median(samples[True]), 3))), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path)
    parser.add_argument("--mode", choices=("identity", "clock", "dup"), help="Run only the selected workload")
    parser.add_argument("--repeat", type=int, default=3)
    parser.add_argument("--iterations", type=int, default=5000)
    args = parser.parse_args()
    if args.repeat < 1 or args.iterations < 1:
        parser.error("repeat and iterations must be positive")
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as p:
        guest = Path(tmp) / "guest"
        browser = p.chromium.launch(channel="chrome")
        try:
            modes = (args.mode,) if args.mode else ("identity", "clock", "dup")
            for mode in modes:
                compile_stress(guest, "syscall", [mode, str(args.iterations)])
                for count in (2, 4):
                    compare(browser, args.site, guest, mode, args.iterations, count, args.repeat)
        finally:
            browser.close()
