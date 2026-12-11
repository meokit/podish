#!/usr/bin/env python3
"""Observe a real prepared Android image. Frame delivery != Android boot completion."""
import argparse
import re
from pathlib import Path
import time
from playwright.sync_api import sync_playwright, expect
from browser_boot_milestones import boot_milestones

parser = argparse.ArgumentParser()
parser.add_argument("--url", required=True)
parser.add_argument("--image", required=True, help="Trusted same-origin prepared Android image.json")
parser.add_argument("--out", type=Path, required=True)
parser.add_argument("--chrome")
parser.add_argument("--timeout", type=int, default=720)
parser.add_argument("--after-frame", type=int, default=300)
parser.add_argument("--require-boot-completed", action="store_true", help="Fail if the prepared image never reports actual boot_completed=1")
parser.add_argument("--require-launcher-displayed", action="store_true", help="Fail if the guest never logs Displayed com.android.launcher3/ (visual verification still required)")
parser.add_argument("--profile-host", action="store_true", help="Sample Chromium CPU/RSS, HTTP ranges and sync Wasm module creation (requires psutil)")
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=True)

with sync_playwright() as p:
    browser = p.chromium.launch(headless=True, executable_path=args.chrome)
    page = browser.new_page(viewport={"width": 1440, "height": 900}, device_scale_factor=1)
    origin = time.monotonic()
    observed = {"boot_completed": None, "launcher_displayed": None}
    def observe_console(message):
        elapsed = time.monotonic() - origin
        value = message.text
        print(f"T+{elapsed:.3f}", "CONSOLE", message.type, value, flush=True)
        for event in boot_milestones(value):
            if observed[event] is None:
                observed[event] = elapsed
    page.on("console", observe_console)
    if args.profile_host:
        import psutil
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
    page.get_by_text("Advanced settings", exact=True).click()
    page.get_by_label("Prepared image path").fill(args.image)
    page.get_by_label("Persistent data volume ID").fill("")  # historical temporary boot baseline
    page.get_by_role("button", name="Start Android", exact=True).click()
    expect(page.locator(".android-status")).to_be_attached()
    start = time.monotonic()
    if args.profile_host:
        sample_host(0)
        next_sample = 20
    first = None
    previous = None
    last_capture = -30
    milestone_captures = set()
    while True:
        elapsed = int(time.monotonic() - start)
        if args.profile_host and elapsed >= next_sample:
            sample_host(elapsed)
            next_sample = elapsed + 20
        status = page.locator(".android-status").inner_text()
        if status != previous:
            print(f"T+{elapsed}s {status}: {page.locator('.android-session-detail').all_text_contents()}", flush=True)
            previous = status
        if status == "First frame received":
            if first is None:
                first = elapsed
                page.locator(".android-app").evaluate("(el) => el.scrollTop = 0")
                page.screenshot(path=str(args.out / "first-frame.png"))
                page.locator("canvas").screenshot(path=str(args.out / "first-frame-canvas.png"))
                print(f"T+{elapsed}s real guest frame captured", flush=True)
            for event, timestamp in observed.items():
                if timestamp is not None and event not in milestone_captures:
                    page.locator("canvas").screenshot(path=str(args.out / f"{event}-canvas.png"))
                    milestone_captures.add(event)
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
    print(f"RESULT first_frame_seconds={first} final_status={status} "
          f"guest_boot_completed_seconds={observed['boot_completed']} "
          f"guest_launcher_displayed_seconds={observed['launcher_displayed']}", flush=True)
    if status in ("First frame received", "Starting Android"):
        page.get_by_role("button", name="Settings", exact=True).click()
        page.get_by_role("button", name="Stop Android", exact=True).click()
        expect(page.locator(".android-status")).to_have_text("Stopped", timeout=15000)
        print("STOP", page.locator(".android-session-detail").inner_text(), flush=True)
    elif status in ("Preparing runtime", "Loading Android"):
        page.get_by_role("button", name="Settings", exact=True).click()
        page.get_by_role("button", name="Cancel launch").click()
    browser.close()
    if args.require_boot_completed and observed["boot_completed"] is None:
        raise SystemExit("Guest boot_completed=1 was not observed")
    if args.require_launcher_displayed and observed["launcher_displayed"] is None:
        raise SystemExit("Guest Launcher3 displayed log was not observed")
