#!/usr/bin/env python3
"""Verify descriptor flags on the Browser SMP workers and the scheduler."""
import argparse
import hashlib
import json
from pathlib import Path
import tempfile

from playwright.sync_api import sync_playwright

from compare import HERE, compile_guest, run_browser


def verify(browser, site, guest):
    print(f"Chrome {browser.version}, ELF sha256={hashlib.sha256(guest.read_bytes()).hexdigest()}", flush=True)
    for count in (1, 2, 4):
        for disabled in ((False,) if count == 1 else (False, True)):
            metrics = []
            output = run_browser(browser, site, guest, count, True, metrics, disable_rust_svc=disabled)
            if f"rust-fd-ok cpus={count} threads=8 iterations=256" not in output:
                raise RuntimeError(f"Unexpected guest output: {output}")
            if count == 1:
                print(output.strip(), flush=True)
                continue
            summary = metrics[0]
            print(json.dumps(dict(disabled=disabled, **summary)), flush=True)
            if disabled and summary["rust_fd"] != 0:
                raise RuntimeError("Direct fd operations remained active with rustSvc=0")
            if not disabled and summary["rust_fd"] == 0:
                raise RuntimeError("No direct fd operations in the default configuration")
            if not summary["svc_deferred"]:
                raise RuntimeError("No deferred SVC in parallel rounds")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published SMP wwwroot")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as p:
        guest = Path(tmp) / "guest"
        compile_guest(guest, HERE / "rust_fd.c")
        browser = p.chromium.launch(channel="chrome")
        try:
            verify(browser, args.site, guest)
        finally:
            browser.close()
