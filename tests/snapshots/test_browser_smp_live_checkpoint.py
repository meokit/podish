#!/usr/bin/env python3
"""Live multiprocessor Browser checkpoint/restore under concurrent load.

Reuses test_browser_live_checkpoint.py for fixture preparation, launch, restore
and its HTTP handler. The guest keeps CPU workers runnable while the owner and a
waiter park on futexes; the saved state must resume in a fresh Chromium context
with forward progress and an exact causal checksum.
"""

import argparse
import functools
import http.server
import re
import tempfile
import threading
import time
from pathlib import Path

from playwright.sync_api import sync_playwright

import test_browser_live_checkpoint as live
import test_live_checkpoint

HERE = Path(__file__).resolve().parent
GUEST_SOURCE = HERE / "browser-smp-guest.c"
DEFAULT_CHROME = Path("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
FNV_PRIME = 1099511628211
MASK64 = (1 << 64) - 1
TOTAL_OPS = 1 << 30

READY_RE = re.compile(
    r"SMP_LIVE_READY vcpus=(\d+) workers=(\d+) target=(\d+) progress=(\d+)")
PROGRESS_RE = re.compile(r"SMP_LIVE_PROGRESS progress=(\d+) total=(\d+)")
FINAL_RE = re.compile(
    r"SMP_LIVE_FINAL vcpus=(\d+) workers=(\d+) target=(\d+) progress=(\d+) "
    r"checksum=(0x[0-9a-f]{16}) waiter=(\d+)")


def seed_for(worker):
    return ((0xCBF29CE484222325 ^ (((worker + 1) * 0x9E3779B97F4A7C15) & MASK64))
            & MASK64)


def expected_hash(seed, count):
    result_power, result_geometric, result_weighted = 1, 0, 0
    result_length = 0
    block_power, block_geometric, block_weighted, block_length = (
        FNV_PRIME, 1, 0, 1)
    remaining = count
    while remaining:
        if remaining & 1:
            result_weighted = (
                result_weighted
                + result_power * (block_weighted + result_length * block_geometric)
            ) & MASK64
            result_geometric = (
                result_geometric + result_power * block_geometric) & MASK64
            result_power = (result_power * block_power) & MASK64
            result_length += block_length
        next_power = (block_power * block_power) & MASK64
        next_geometric = (block_geometric + block_power * block_geometric) & MASK64
        next_weighted = (
            block_weighted + block_power * (block_weighted + block_length * block_geometric)
        ) & MASK64
        block_power, block_geometric, block_weighted = (
            next_power, next_geometric, next_weighted)
        block_length <<= 1
        remaining >>= 1
    return (seed * result_power + count * result_geometric - result_weighted) & MASK64


def expected_combined_checksum(workers, target):
    combined = 0
    for worker in range(workers):
        combined = (
            combined * FNV_PRIME + expected_hash(seed_for(worker), target) + worker + 1
        ) & MASK64
    return combined


def prepare_site(site, wwwroot, cli, scratch):
    previous = test_live_checkpoint.SOURCE
    test_live_checkpoint.SOURCE = GUEST_SOURCE
    try:
        live.prepare_site(site, wwwroot, cli, scratch)
    finally:
        test_live_checkpoint.SOURCE = previous


class ConsoleCapture:
    def __init__(self, page, label, started):
        self.lines = []
        self.page_errors = []
        self.label = label
        self.started = started
        page.on("console", self._console)
        page.on("pageerror", self._page_error)

    def _console(self, message):
        self.lines.append(message.text)
        print(f"{self.label} {time.monotonic() - self.started:.3f}s "
              f"{message.type}: {message.text[:2000]}", flush=True)

    def _page_error(self, error):
        self.page_errors.append(str(error))
        print(f"{self.label} PAGE ERROR: {error}", flush=True)

    @property
    def text(self):
        return "\n".join(self.lines)


def wait_for_ready(page, capture, requested_vcpus):
    container_id = page.evaluate(live.LAUNCH, {"snapshotId": None})
    deadline = time.monotonic() + 20
    while not READY_RE.search(capture.text):
        if capture.page_errors:
            raise AssertionError(
                f"Browser page error while starting SMP guest: {capture.page_errors[0]}")
        if page.evaluate("window.snapshotExit !== null"):
            code = page.evaluate("window.snapshotExit.code")
            raise AssertionError(
                f"Guest exited before multi-vCPU readiness (exit {code}):\n{capture.text}")
        if time.monotonic() >= deadline:
            raise AssertionError(
                f"Timed out waiting for SMP guest readiness\n{capture.text}")
        page.wait_for_timeout(20)
    ready = READY_RE.search(capture.text)
    vcpus, workers, target, progress = map(int, ready.groups())
    if vcpus != requested_vcpus:
        raise AssertionError(
            f"Browser snapshot guest observed {vcpus} vCPU(s), expected {requested_vcpus}; "
            f"the source/restore page URL vcpus was not applied to PodishRunSpec.AArch64VirtualCpuCount "
            f"(Podish.Browser/BrowserExports.cs:212-214) or the worker URL did not forward vcpus "
            f"into PODISH_BROWSER_VCPUS. Guest output:\n{capture.text}")
    if workers != requested_vcpus:
        raise AssertionError(f"Guest workers={workers}, expected {requested_vcpus}")
    return container_id, {
        "vcpus": vcpus,
        "workers": workers,
        "target": target,
        "progress": progress,
    }


def progress_values(text):
    values = []
    ready = READY_RE.search(text)
    if ready:
        values.append(int(ready.group(4)))
    values.extend(int(match.group(1)) for match in PROGRESS_RE.finditer(text))
    final = FINAL_RE.search(text)
    if final:
        values.append(int(final.group(4)))
    return values


def validate_restored(capture, requested_vcpus, source_progress):
    text = capture.text
    if "BROWSER_CHECKPOINT_READY" in text:
        raise AssertionError("Restored page replayed the source readiness event")
    if "SMP_LIVE_FAIL" in text:
        raise AssertionError(f"Guest failed after restore:\n{text}")
    final_match = FINAL_RE.search(text)
    if not final_match:
        raise AssertionError(f"Missing SMP_LIVE_FINAL after restore:\n{text}")
    vcpus, workers, target, progress, checksum, waiter = final_match.groups()
    vcpus, workers, target, progress = int(vcpus), int(workers), int(target), int(progress)
    checksum = int(checksum, 16)
    waiter = int(waiter)
    if vcpus != requested_vcpus or workers != requested_vcpus:
        raise AssertionError(
            f"Restored topology mismatch: vcpus={vcpus}, workers={workers}, "
            f"expected {requested_vcpus}")
    if target * workers != TOTAL_OPS:
        raise AssertionError(f"Unexpected work target: {workers} x {target} != {TOTAL_OPS}")
    if progress != target * workers or progress <= source_progress:
        raise AssertionError(
            f"No post-restore progress: final={progress}, target={target * workers}, "
            f"source={source_progress}")
    if waiter != 1:
        raise AssertionError(f"Parked waiter result mismatch: {waiter}")
    restored_progress = [
        int(match.group(1)) for match in PROGRESS_RE.finditer(text)
    ]
    if not any(value > source_progress for value in restored_progress):
        raise AssertionError(
            f"No post-restore progress report above source progress {source_progress}: "
            f"{restored_progress}")
    expected = expected_combined_checksum(workers, target)
    if checksum != expected:
        raise AssertionError(
            f"Causal checksum mismatch: got {checksum:#018x}, expected {expected:#018x}")
    return {
        "vcpus": vcpus,
        "workers": workers,
        "target": target,
        "progress": progress,
        "checksum": checksum,
        "restored_progress_reports": restored_progress,
    }


def run_case(browser, origin, archive, requested_vcpus, timeout_ms):
    started = time.monotonic()
    context = browser.new_context(accept_downloads=True)
    context.set_default_timeout(timeout_ms)
    page = context.new_page()
    capture = ConsoleCapture(page, f"[source vcpus={requested_vcpus}]", started)
    try:
        url = origin + f"/checkpoint-test/?rawwasm=1&vcpus={requested_vcpus}"
        page.goto(url)
        if not page.evaluate("crossOriginIsolated"):
            raise AssertionError("Snapshot page is not cross-origin isolated")
        container_id, ready = wait_for_ready(page, capture, requested_vcpus)
        snapshot = page.evaluate(
            """async ({containerId, timeoutMs}) => {
                let timer;
                const timeout = new Promise((_, reject) => {
                    timer = setTimeout(() => reject(new Error('SaveSnapshot timed out')), timeoutMs);
                });
                try {
                    return await Promise.race([
                        snapshotClient.saveSnapshot(containerId, 'browser-smp-live', 'SMP live guest'),
                        timeout,
                    ]);
                } finally {
                    clearTimeout(timer);
                }
            }""",
            {"containerId": container_id, "timeoutMs": timeout_ms},
        )
        page.wait_for_function("window.snapshotExit !== null", timeout=30000)
        if page.evaluate("window.snapshotExit.code") != 75:
            raise AssertionError(
                f"Source exited with {page.evaluate('window.snapshotExit.code')}, expected 75")
        page.evaluate("snapshotClient.terminate()")
        source_text = capture.text
        if "SMP_LIVE_FINAL" in source_text or "guest resumed" in source_text:
            raise AssertionError("Source guest completed before snapshot stop")
        source_progress = max(progress_values(source_text), default=ready["progress"])
        print(
            f"[source vcpus={requested_vcpus}] snapshot={snapshot['state']['byteLength']} bytes "
            f"progress={source_progress}",
            flush=True,
        )
        page.evaluate(
            """async id => {
                const library = await import('/snapshot-library.mjs');
                const {file, name} = await library.exportSnapshot(id);
                const link = document.createElement('a');
                link.href = URL.createObjectURL(file);
                link.download = name;
                link.textContent = 'Download checkpoint';
                document.body.append(link);
            }""",
            snapshot["snapshotId"],
        )
        with page.expect_download(timeout=timeout_ms) as pending:
            page.get_by_role("link", name="Download checkpoint").click()
        pending.value.save_as(archive)
    finally:
        context.close()

    clean = browser.new_context(accept_downloads=True)
    clean.set_default_timeout(timeout_ms)
    clean_page = clean.new_page()
    clean_capture = ConsoleCapture(clean_page, f"[restore vcpus={requested_vcpus}]", started)
    try:
        clean_page.goto(url)
        if not clean_page.evaluate("crossOriginIsolated"):
            raise AssertionError("Fresh snapshot page is not cross-origin isolated")
        clean_page.locator("body").evaluate(
            "body => body.append(Object.assign(document.createElement('input'), {type: 'file'}))")
        clean_page.locator('input[type="file"]').set_input_files(archive)
        imported = clean_page.evaluate(
            """async () => {
                const library = await import('/snapshot-library.mjs');
                if ((await library.listSnapshots()).length)
                    throw new Error('Expected an empty snapshot library');
                return await library.importSnapshot(document.querySelector('input').files[0]);
            }"""
        )
        if imported["state"] != snapshot["state"]:
            raise AssertionError("Imported snapshot state differs from exported state")
        live.restore(clean_page, imported["snapshotId"])
        result = validate_restored(clean_capture, requested_vcpus, source_progress)
        print(
            f"PASS Browser AArch64 SMP live checkpoint vcpus={requested_vcpus} "
            f"source_progress={source_progress} final_progress={result['progress']} "
            f"checksum={result['checksum']:#018x}",
            flush=True,
        )
        return result
    finally:
        clean.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--wwwroot", required=True, type=Path)
    parser.add_argument("--podish-cli", required=True, type=Path,
                        help="Native CLI for preparing the fixture image")
    parser.add_argument("--chrome", type=Path,
                        default=DEFAULT_CHROME if DEFAULT_CHROME.exists() else None,
                        help="Chromium executable (defaults to the current local Chrome)")
    parser.add_argument("--vcpus", type=int, choices=(2, 4), action="append",
                        help="vCPU count to validate (default: both 2 and 4)")
    parser.add_argument("--sanity-single-vcpu", action="store_true",
                        help="Run only a 1-vCPU fixture sanity check; never satisfies the SMP target")
    parser.add_argument("--timeout", type=int, default=60,
                        help="Per-step timeout in seconds (default 60)")
    args = parser.parse_args()
    targets = [1] if args.sanity_single_vcpu else (args.vcpus or [2, 4])
    if args.sanity_single_vcpu and args.vcpus:
        parser.error("--sanity-single-vcpu cannot be combined with --vcpus")
    cli = args.podish_cli.resolve(strict=True)
    cli = ["dotnet", str(cli)] if cli.suffix == ".dll" else [str(cli)]
    timeout_ms = args.timeout * 1000
    failures = []
    with tempfile.TemporaryDirectory(prefix="podish-browser-smp-checkpoint-") as tmp:
        scratch = Path(tmp)
        site = scratch / "site"
        prepare_site(site, args.wwwroot.resolve(strict=True), cli, scratch)
        handler = functools.partial(live.TestHandler, directory=str(site))
        with http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                with sync_playwright() as playwright:
                    browser = playwright.chromium.launch(
                        headless=True, executable_path=str(args.chrome) if args.chrome else None)
                    try:
                        origin = f"http://127.0.0.1:{server.server_port}"
                        for vcpus in targets:
                            archive = scratch / f"smp-{vcpus}.podish-snapshot"
                            try:
                                run_case(browser, origin, archive, vcpus, timeout_ms)
                            except Exception as error:
                                failures.append((vcpus, error))
                                print(f"FAIL vcpus={vcpus}: {error}", flush=True)
                    finally:
                        browser.close()
            finally:
                server.shutdown()
                thread.join()
    if failures:
        summary = "\n".join(f"vcpus={vcpus}: {error}" for vcpus, error in failures)
        raise AssertionError(summary)


if __name__ == "__main__":
    main()
