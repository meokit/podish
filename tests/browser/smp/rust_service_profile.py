#!/usr/bin/env python3
"""Check Browser service attribution against known AArch64 syscall counts."""
import argparse
import hashlib
import json
from pathlib import Path
import tempfile

from playwright.sync_api import sync_playwright

from compare import CPUS, HERE, compile_guest, run_browser


def check_profile(count, rows, metrics, steps):
    # Linux AArch64 numbers. Check complete workloads even if a thread
    # finishes a phase on its own and switches from parallel to solo.
    seek, pread, uid = 62, 67, 174
    counts = {}
    for row in rows:
        key = row["nr"], row["reason"]
        if key in counts or row["calls"] <= 0 or not 0 <= row["pending"] <= row["calls"]:
            raise RuntimeError(f"Invalid or duplicate service record: {row}")
        if not 0 <= row["driver"] <= row["calls"] or (row["nr"] == pread and row["driver"] != row["calls"]):
            raise RuntimeError(f"Incorrect file driver dispatch count: {row}")
        if row["owner_us"] < 0 or row["join_us"] < 0:
            raise RuntimeError(f"Negative service time: {row}")
        counts[key] = row["calls"]
    for nr, expected in ((seek, steps + 2), (pread, 2 * steps), (uid, 2 * steps + 1)):
        actual = sum(n for (number, _), n in counts.items() if nr == number)
        if actual != expected:
            raise RuntimeError(f"Expected {expected} calls to {nr}, got {actual}: {counts}")
    if counts.get((seek, "solo"), 0) < 2 or not sum(row["owner_us"] for row in rows):
        raise RuntimeError(f"Missing solo seeks or owner timing: {rows}")
    if count == 1:
        if any(reason != "solo" for _, reason in counts):
            raise RuntimeError(f"Unexpected parallel service on one vCPU: {counts}")
        return
    for key in ((seek, "other"), (pread, "output"), (pread, "source"), (uid, "direct"), (uid, "filtered")):
        if not counts.get(key):
            raise RuntimeError(f"Missing service {key}: {counts}")
    deferred = sum(n for (_, reason), n in counts.items() if reason not in ("solo", "direct"))
    direct = sum(n for (_, reason), n in counts.items() if reason == "direct")
    handled = sum(metrics[0][k] for k in ("rust_identity", "rust_queries", "rust_clocks", "rust_futex",
                                          "rust_fd", "rust_dups", "rust_closes", "rust_preads", "rust_reads"))
    if deferred != metrics[0]["svc_deferred"] or direct != handled:
        raise RuntimeError(f"Service counts disagree with lane counters: {counts} vs {metrics}")


def check_owner_counters(count, rounds):
    if not {"pending_returns", "urgent_drains"} <= rounds.keys():
        raise RuntimeError(f"Missing Browser service owner counters: {rounds}")
    pending_returns = rounds["pending_returns"]
    urgent_drains = rounds["urgent_drains"]
    if not isinstance(pending_returns, int) or not isinstance(urgent_drains, int):
        raise RuntimeError(f"Malformed Browser service owner counters: {rounds}")
    if pending_returns < 0 or urgent_drains < 0 or urgent_drains > pending_returns:
        raise RuntimeError(f"Invalid Browser service owner counters: {rounds}")
    if count == 1:
        if pending_returns != 0:
            raise RuntimeError(f"Unexpected owner pending returns on one vCPU: {rounds}")
    elif pending_returns <= 0:
        raise RuntimeError(f"Missing owner pending returns on SMP: {rounds}")


def verify(browser, site, guest):
    steps = 8 * 32
    for count in CPUS:
        metrics, rows, rounds = [], [], {}
        output = run_browser(browser, site, guest, count, True, metrics, service_profile=rows, service_rounds=rounds)
        if f"rust-service-profile-ok cpus={count} steps={steps}" not in output:
            raise RuntimeError(f"Unexpected guest output: {output}")
        check_profile(count, rows, metrics, steps)
        check_owner_counters(count, rounds)
        if rounds["unserved"] or bool(rounds["rounds"]) != (count > 1) or (count > 1 and not rounds["joined_us"]):
            raise RuntimeError(f"Unexpected service round totals: {rounds}")
        print(json.dumps(dict(vcpus=count, services=rows, **rounds)), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published SMP wwwroot")
    parser.add_argument("--guest", type=Path, help="Profile a standalone static AArch64 ELF instead of the checks")
    parser.add_argument("--vcpus", type=int, choices=(1, 2, 3, 4), default=4, help="Worker count for --guest")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as p:
        browser = p.chromium.launch(channel="chrome")
        try:
            if args.guest:
                rows, rounds = [], {}
                output = run_browser(browser, args.site, args.guest, args.vcpus, False,
                                     service_profile=rows, service_rounds=rounds)
                rows.sort(key=lambda row: row["owner_us"], reverse=True)
                print(json.dumps(dict(vcpus=args.vcpus, chrome=browser.version, output=output,
                                      sha256=hashlib.sha256(args.guest.read_bytes()).hexdigest(),
                                      services=rows, **rounds)))
            else:
                guest = Path(tmp) / "guest"
                compile_guest(guest, HERE / "rust_service_profile.c")
                verify(browser, args.site, guest)
        finally:
            browser.close()
