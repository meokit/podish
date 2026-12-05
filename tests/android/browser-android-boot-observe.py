#!/usr/bin/env python3
"""Observe a real prepared Android image. Frame delivery != Android boot completion."""
import argparse
from pathlib import Path
import time
from playwright.sync_api import sync_playwright, expect

parser = argparse.ArgumentParser()
parser.add_argument("--url", required=True)
parser.add_argument("--image", required=True, help="Trusted same-origin prepared Android image.json")
parser.add_argument("--out", type=Path, required=True)
parser.add_argument("--chrome")
parser.add_argument("--timeout", type=int, default=720)
parser.add_argument("--after-frame", type=int, default=300)
parser.add_argument("--profile-host", action="store_true", help="Sample Chromium CPU/RSS, HTTP ranges and sync Wasm module creation (requires psutil)")
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=True)

with sync_playwright() as p:
    browser = p.chromium.launch(headless=True, executable_path=args.chrome)
    page = browser.new_page(viewport={"width": 1440, "height": 900}, device_scale_factor=1)
    origin = time.monotonic()
    page.on("console", lambda message: print(f"T+{time.monotonic() - origin:.3f}", "CONSOLE", message.type, message.text, flush=True))
    if args.profile_host:
        import psutil
        import re
        root = psutil.Process()
        previous_cpu = {}
        last_sample = origin
        ranges = [0, 0, 0.0]
        def record_range(request):
            if "/blobs/" not in request.url:
                return
            match = re.fullmatch(r"bytes=(\d+)-(\d+)", request.headers.get("range", ""))
            if match:
                ranges[0] += 1
                ranges[1] += int(match[2]) - int(match[1]) + 1
                ranges[2] += max(0, request.timing["responseEnd"])
        page.on("requestfinished", record_range)
        def sample_host(elapsed):
            global previous_cpu, last_sample
            now = time.monotonic()
            current_cpu = {}
            renderer_rss = total_rss = 0
            renderer_cpu = total_cpu = 0.0
            for proc in root.children(recursive=True):
                try:
                    cmd = proc.cmdline()
                    if not cmd:
                        continue
                    executable = Path(cmd[0]).name.lower()
                    if not any(token in executable for token in ("chrome", "chromium", "headless_shell")):
                        continue
                    renderer = "--type=renderer" in cmd
                    times = proc.cpu_times()
                    cpu = times.user + times.system
                    current_cpu[proc.pid] = cpu
                    delta = cpu - previous_cpu.get(proc.pid, cpu)
                    rss = proc.memory_info().rss
                    total_cpu += delta
                    total_rss += rss
                    if renderer:
                        renderer_cpu += delta
                        renderer_rss += rss
                except (psutil.NoSuchProcess, psutil.AccessDenied):
                    continue
            print(f"T+{elapsed}s HOST interval={now-last_sample:.2f}s renderer_cpu={renderer_cpu:.2f}s "
                  f"chrome_cpu={total_cpu:.2f}s renderer_rss={renderer_rss} chrome_rss={total_rss} "
                  f"ranges={ranges[0]} requested_bytes={ranges[1]} aggregate_response_ms={ranges[2]:.1f}", flush=True)
            previous_cpu = current_cpu
            last_sample = now
            ranges[:] = [0, 0, 0.0]
        # The ARM JIT creates synchronous WebAssembly modules in the worker.
        # Measure that operation without replacing the module bytes or guest logic.
        def instrument_worker(route):
            response = route.fetch()
            source = response.text()
            route.fulfill(response=response, body="""
const bootModuleStats = {count: 0, bytes: 0, ms: 0, last: performance.now()};
WebAssembly.Module = new Proxy(WebAssembly.Module, {
    construct(target, args, newTarget) {
        const start = performance.now();
        const result = Reflect.construct(target, args, newTarget);
        const end = performance.now();
        bootModuleStats.count++;
        bootModuleStats.bytes += args[0].byteLength || 0;
        bootModuleStats.ms += end - start;
        if (end - bootModuleStats.last >= 20000) {
            console.warn('[boot profile modules] ' + JSON.stringify(bootModuleStats));
            bootModuleStats.last = end;
        }
        return result;
    }
});
""" + source)
        page.route("**/podish-worker.mjs", instrument_worker)
    page.on("pageerror", lambda exc: print("PAGE ERROR", exc, flush=True))
    page.on("dialog", lambda dialog: dialog.accept())
    page.goto(args.url.rstrip("/") + "/?devices=android")
    page.get_by_role("button", name="Create your first device").click()
    page.get_by_label("Device name").fill("Android 13 software boot")
    page.get_by_label("Prepared image path").fill(args.image)
    page.get_by_role("button", name="Save device").click()
    page.get_by_role("button", name="Start device").click()
    start = time.monotonic()
    if args.profile_host:
        sample_host(0)
        next_sample = 20
    first = None
    previous = None
    last_capture = -30
    while True:
        elapsed = int(time.monotonic() - start)
        if args.profile_host and elapsed >= next_sample:
            sample_host(elapsed)
            next_sample = elapsed + 20
        status = page.locator(".android-status").inner_text()
        if status != previous:
            print(f"T+{elapsed}s {status}: {page.locator('.android-session-detail').inner_text()}", flush=True)
            previous = status
        if status == "First frame received":
            if first is None:
                first = elapsed
                page.locator(".android-app").evaluate("(el) => el.scrollTop = 0")
                page.screenshot(path=str(args.out / "first-frame.png"))
                page.locator("canvas").screenshot(path=str(args.out / "first-frame-canvas.png"))
                print(f"T+{elapsed}s real guest frame captured", flush=True)
            if elapsed - last_capture >= 30:
                page.locator("canvas").screenshot(path=str(args.out / f"canvas-{elapsed:04}.png"))
                last_capture = elapsed
        if elapsed >= args.timeout or (first is not None and elapsed - first >= args.after_frame):
            break
        if status in ("Session failed", "Session exited"):
            break
        # Playwright dispatches console and worker output while waiting.
        page.wait_for_timeout(2000)
    page.locator(".android-app").evaluate("(el) => el.scrollTop = 0")
    page.screenshot(path=str(args.out / "final.png"))
    print(f"RESULT first_frame_seconds={first} final_status={status}", flush=True)
    if status in ("First frame received", "Session started · waiting for display"):
        page.get_by_role("button", name="Stop session").click()
        expect(page.locator(".android-status")).to_have_text("Stopped", timeout=15000)
        print("STOP", page.locator(".android-session-detail").inner_text(), flush=True)
    elif status in ("Preparing runtime", "Loading image"):
        page.get_by_role("button", name="Cancel launch").click()
    browser.close()
