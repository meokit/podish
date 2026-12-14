#!/usr/bin/env python3
"""Verify descriptor lifetime and four-page memfd grants on Browser SMP."""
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
            if f"rust-fd-lifetime-ok cpus={count} checksum=4154f483" not in output:
                raise RuntimeError(f"Unexpected guest output: {output}")
            if count == 1:
                print(output.strip(), flush=True)
                continue
            summary = metrics[0]
            print(json.dumps(dict(disabled=disabled, **summary)), flush=True)
            for counter in ("rust_cross_closes", "rust_page_reads"):
                if disabled and summary[counter] != 0:
                    raise RuntimeError(f"{counter} remained active with rustSvc=0")
                if not disabled and summary[counter] == 0:
                    raise RuntimeError(f"No {counter} in the default configuration")
            if not summary["svc_deferred"]:
                raise RuntimeError("No deferred SVC in parallel rounds")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published SMP wwwroot")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as p:
        guest = Path(tmp) / "guest"
        compile_guest(guest, HERE / "rust_fd_lifetime.c")
        browser = p.chromium.launch(channel="chrome")
        try:
            verify(browser, args.site, guest)
        finally:
            browser.close()
