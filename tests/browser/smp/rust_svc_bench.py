#!/usr/bin/env python3
"""Paired Browser timings of main and the refactor using the same guest ELF."""
import argparse
import hashlib
import json
from pathlib import Path
import re
from statistics import median
import tempfile

from playwright.sync_api import sync_playwright

from compare import compile_stress, run_browser


def compare(browser, site, main, guest, mode, iterations, count, repeat):
    samples = {"main": [], "branch": []}
    sites = {"main": main, "branch": site}
    for trial in range(repeat):
        # Alternate order to reduce systematic bias from caches and thermal changes.
        for revision in (("branch", "main") if trial % 2 == 0 else ("main", "branch")):
            output = run_browser(browser, sites[revision], guest, count, False)
            match = re.search(rf"syscall-{mode}=(\d+) time=(\d+\.\d+)", output)
            if not match or int(match[1]) != 10 * iterations or float(match[2]) <= 0:
                raise RuntimeError(f"Invalid timing or checksum: {output}")
            samples[revision].append(round(1000 * float(match[2]), 3))
    print(json.dumps(dict(chrome=browser.version, mode=mode, vcpus=count, iterations=iterations,
                          sha256=hashlib.sha256(guest.read_bytes()).hexdigest(),
                          branch_ms=samples["branch"], main_ms=samples["main"],
                          speedup=round(median(samples["main"]) / median(samples["branch"]), 3))), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published branch wwwroot")
    parser.add_argument("--main", type=Path, required=True, help="Separate wwwroot published from main")
    parser.add_argument("--mode", choices=("identity", "clock", "dup"), help="Run only the selected workload")
    parser.add_argument("--repeat", type=int, default=3)
    parser.add_argument("--iterations", type=int, default=5000)
    args = parser.parse_args()
    if not args.site.is_dir() or not args.main.is_dir() or args.main.samefile(args.site):
        parser.error("provide distinct published directories for main and the branch")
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
                    compare(browser, args.site, args.main, guest, mode, args.iterations, count, args.repeat)
        finally:
            browser.close()
