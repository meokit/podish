#!/usr/bin/env python3
"""Check Browser parallel AArch64 CPU renewal on a fixed pure-CPU guest."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import tempfile

from playwright.sync_api import sync_playwright

from compare import HERE, compile_guest, run_browser

MASK = (1 << 64) - 1
ITERATIONS = 16_000_000
MAIN_ITERATIONS = 24_000_000
AFFINE_MULT = 0x5851F42D4C957F2D
AFFINE_ADD = 0x14057B7EF767814F
SEED_MULT = 0x9E3779B97F4A7C15
SEED_XOR = 0xD1B54A32D192ED03
FINAL_MULT = 0x94D049BB133111EB
FINAL_ADD = 0xBF58476D1CE4E5B9
HASH_BASIS = 0x6A09E667F3BCC909


def mix(value):
    value &= MASK
    value = ((value ^ (value >> 30)) * 0xBF58476D1CE4E5B9) & MASK
    value = ((value ^ (value >> 27)) * 0x94D049BB133111EB) & MASK
    return (value ^ (value >> 31)) & MASK


def repeat_affine(mult, add, count, value):
    result_a, result_b = 1, 0
    power_a, power_b = mult, add
    while count:
        if count & 1:
            result_a, result_b = (power_a * result_a) & MASK, (power_a * result_b + power_b) & MASK
        power_a, power_b = (power_a * power_a) & MASK, (power_a * power_b + power_b) & MASK
        count >>= 1
    return (result_a * value + result_b) & MASK


def expected_worker(worker):
    seed = (((worker + 1) * SEED_MULT) & MASK) ^ SEED_XOR
    iterations = MAIN_ITERATIONS if worker == 0 else ITERATIONS
    state = repeat_affine(AFFINE_MULT, AFFINE_ADD, iterations, seed)
    return mix(state ^ ((worker * FINAL_MULT + FINAL_ADD) & MASK))


def expected_total(count):
    total = HASH_BASIS
    for worker in range(count):
        total = mix(total ^ expected_worker(worker) ^ (worker + 1))
    return total


def verify(browser, site, guest):
    print(f"Chrome {browser.version}, ELF sha256={hashlib.sha256(guest.read_bytes()).hexdigest()}", flush=True)
    for count in (2, 4):
        metrics = []
        output = run_browser(browser, site, guest, count, True, metrics)
        lines = output.splitlines()
        if len(lines) != count + 2 or lines[0] != f"renewal-cpus={count}":
            raise RuntimeError(f"Unexpected guest output: {output!r}")
        workers = {}
        for line in lines[1 : count + 1]:
            match = re.fullmatch(r"renewal-worker id=(\d+) checksum=([0-9a-f]{16})", line)
            if not match or int(match[1]) in workers:
                raise RuntimeError(f"Invalid worker record: {line!r}")
            workers[int(match[1])] = int(match[2], 16)
        expected = {worker: expected_worker(worker) for worker in range(count)}
        if workers != expected:
            raise RuntimeError(f"Worker checksum mismatch: {workers} != {expected}")
        end = re.fullmatch(r"renewal-ok cpus=(\d+) checksum=([0-9a-f]{16})", lines[-1])
        if not end or int(end[1]) != count or int(end[2], 16) != expected_total(count):
            raise RuntimeError(f"Invalid final checksum: {lines[-1]!r}")
        summary = metrics[0]
        if "renewal_advances" not in summary:
            raise RuntimeError(f"Missing renewal_advances in Browser summary: {summary}")
        if summary["renewal_advances"] <= 0:
            raise RuntimeError(f"No Browser renewal advances: {summary}")
        print(json.dumps({"vcpus": count, "renewal_advances": summary["renewal_advances"],
                          "checksum": f"{expected_total(count):016x}"}), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="Published SMP wwwroot")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp, sync_playwright() as p:
        guest = Path(tmp) / "renewal"
        compile_guest(guest, HERE / "renewal.c")
        browser = p.chromium.launch(channel="chrome")
        try:
            verify(browser, args.site, guest)
        finally:
            browser.close()
