#!/usr/bin/env python3
"""Verify direct AArch64 syscalls and owner services in a Browser SMP package."""
import argparse
import hashlib
import json
from pathlib import Path
import tempfile

from playwright.sync_api import sync_playwright

from compare import HERE, compile_guest, run_browser


def verify(browser, site, guest):
    print(f"Chrome {browser.version}, ELF sha256={hashlib.sha256(guest.read_bytes()).hexdigest()}", flush=True)
    for count in (2, 4):
        metrics = []
        output = run_browser(browser, site, guest, count, True, metrics)
        if f"rust-svc-ok cpus={count} threads=8 iterations=512" not in output:
            raise RuntimeError(f"Unexpected guest output: {output}")
        summary = metrics[0]
        print(json.dumps(summary), flush=True)
        for counter in ("rust_identity", "rust_queries", "rust_clocks"):
            if summary[counter] == 0:
                raise RuntimeError(f"No {counter} in the default configuration")
        if not summary["svc_deferred"]:
            raise RuntimeError("No deferred SVC in parallel rounds")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published SMP wwwroot")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as p:
        guest = Path(tmp) / "guest"
        compile_guest(guest, HERE / "rust_svc.c")
        browser = p.chromium.launch(channel="chrome")
        try:
            verify(browser, args.site, guest)
        finally:
            browser.close()
