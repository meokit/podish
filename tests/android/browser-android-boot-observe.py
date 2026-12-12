#!/usr/bin/env python3
"""Observe a real prepared Android image. Frame delivery != Android boot completion."""
import argparse
import json
import re
import subprocess
from pathlib import Path
import time
from urllib.parse import parse_qsl, urlencode
from playwright.sync_api import sync_playwright, expect
from browser_boot_milestones import boot_milestones

parser = argparse.ArgumentParser()
parser.add_argument("--url", required=True)
parser.add_argument("--image", required=True, help="Trusted same-origin prepared Android image.json")
parser.add_argument("--out", type=Path, required=True)
parser.add_argument("--chrome")
parser.add_argument("--query", default="", help="Explicit page query options, e.g. imageCacheRamMiB=128")
parser.add_argument("--profile-dir", type=Path, help="Dedicated Chrome user data directory; reuse only this test's temporary-device profile for warm cache tests")
parser.add_argument("--timeout", type=int, default=720)
parser.add_argument("--after-frame", type=int, default=300)
parser.add_argument("--require-boot-completed", action="store_true", help="Fail if the prepared image never reports actual boot_completed=1")
parser.add_argument("--require-init-boot-completed", action="store_true", help="Require the real init action triggered by sys.boot_completed=1")
parser.add_argument("--require-launcher-displayed", action="store_true", help="Fail if the guest never logs Displayed com.android.launcher3/ (visual verification still required)")
parser.add_argument("--profile-host", action="store_true", help="Sample Chromium CPU/RSS, HTTP ranges and sync Wasm module creation (requires psutil)")
parser.add_argument("--cpu-profile-windows", default="", help="Comma-separated owner Worker CPU profile windows in seconds, e.g. 15:35,80:100")
parser.add_argument("--native-sample", action="store_true", help="Also sample the owned Chrome renderer process on macOS during CPU windows")
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=True)

def parse_windows(value):
    windows = []
    for item in value.split(","):
        if not item: continue
        start, end = map(int, item.split(":"))
        if not 0 <= start < end:
            raise ValueError("CPU profile windows require start < end")
        windows.append((start, end))
    if any(a[1] > b[0] for a, b in zip(windows, windows[1:])):
        raise ValueError("CPU profile windows must be ordered and disjoint")
    return windows


class WorkerCpuProfiler:
    """The CDP session is scoped to this browser's own emulator Worker."""
    def __init__(self, browser, page, url):
        self.page = page
        self.cdp = browser.new_browser_cdp_session() if browser else page.context.new_cdp_session(page)
        self.responses, self.seq, self.session_id = {}, 0, None
        self.cdp.on("Target.receivedMessageFromTarget", self.on_message)
        deadline = time.monotonic() + 10
        while True:
            targets = self.cdp.send("Target.getTargets")["targetInfos"]
            worker = next((t for t in targets if t["type"] == "worker"
                           and t["url"].startswith(url.rstrip("/") + "/podish-worker.mjs")), None)
            if worker: break
            if time.monotonic() >= deadline: raise TimeoutError("No emulator Worker target")
            page.wait_for_timeout(20)
        self.session_id = self.cdp.send("Target.attachToTarget",
            {"targetId": worker["targetId"], "flatten": False})["sessionId"]
        self.send("Profiler.enable")
        self.send("Profiler.setSamplingInterval", {"interval": 1000})
        self.send("Profiler.start")

    def on_message(self, event):
        if event["sessionId"] == self.session_id:
            response = json.loads(event["message"])
            if "id" in response: self.responses[response["id"]] = response

    def send(self, method, params=None):
        self.seq += 1
        seq = self.seq
        self.cdp.send("Target.sendMessageToTarget", {"sessionId": self.session_id,
            "message": json.dumps({"id": seq, "method": method, "params": params or {}})})
        deadline = time.monotonic() + 15
        while seq not in self.responses:
            if time.monotonic() >= deadline: raise TimeoutError(method)
            self.page.wait_for_timeout(10)
        response = self.responses.pop(seq)
        if "error" in response: raise RuntimeError(response["error"])
        return response.get("result", {})

    def stop(self):
        try:
            return self.send("Profiler.stop")["profile"]
        finally:
            if self.session_id:
                self.cdp.send("Target.detachFromTarget", {"sessionId": self.session_id})
            self.cdp.detach()


windows = parse_windows(args.cpu_profile_windows)
query = dict(parse_qsl(args.query, keep_blank_values=True))
query["devices"] = "android"
navigation_url = args.url.rstrip("/") + "/?" + urlencode(query)
with sync_playwright() as p:
    viewport = {"width": 1440, "height": 900}
    if args.profile_dir:
        context = p.chromium.launch_persistent_context(str(args.profile_dir), headless=True,
            executable_path=args.chrome, viewport=viewport, device_scale_factor=1)
        browser = None
        page = context.pages[0] if context.pages else context.new_page()
    else:
        browser = p.chromium.launch(headless=True, executable_path=args.chrome)
        page = browser.new_page(viewport=viewport, device_scale_factor=1)
        context = None
    origin = time.monotonic()
    observed = {"first_frame": None, "boot_completed": None, "init_boot_completed_action": None, "launcher_displayed": None}
    cache_stats = {}
    table_growth = []
    def observe_console(message):
        elapsed = time.monotonic() - origin
        value = message.text
        print(f"T+{elapsed:.3f}", "CONSOLE", message.type, value, flush=True)
        if value.startswith("[podish/image-cache] session stats"):
            # DevTools' textual object preview truncates the extended metrics.
            try:
                stats = message.args[1].json_value()
                if isinstance(stats, dict):
                    cache_stats.update(stats)
                    print(f"T+{elapsed:.3f} IMAGE CACHE STATS " + json.dumps(stats), flush=True)
            except Exception as exc:
                print(f"T+{elapsed:.3f} cache stats unavailable: {exc}", flush=True)
        if value.startswith("[boot profile table grow] "):
            table_growth.append(json.loads(value.removeprefix("[boot profile table grow] ")))
        if observed["first_frame"] is None and value.startswith(
                ("[podish/android] first Wayland shm frame", "[podish/android] first WebGPU frame")):
            observed["first_frame"] = elapsed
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
const bootTableGrow = WebAssembly.Table.prototype.grow;
WebAssembly.Table.prototype.grow = function(delta, ...args) {
    const start = performance.now();
    const previous = bootTableGrow.call(this, delta, ...args);
    console.warn('[boot profile table grow] ' + JSON.stringify({
        delta, previous, length: this.length, ms: performance.now() - start
    }));
    return previous;
};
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
        page.route("**/podish-worker.mjs*", instrument_worker)
    page.on("pageerror", lambda exc: print("PAGE ERROR", exc, flush=True))
    page.on("dialog", lambda dialog: dialog.accept())
    page.goto(navigation_url)
    create = page.get_by_role("button", name="Create your first device")
    start_device = page.get_by_role("button", name="Start device")
    expect(create.or_(start_device)).to_be_visible()
    if create.is_visible():
        create.click()
        page.get_by_label("Device name").fill("Android 13 software boot")
        page.get_by_label("Prepared image path").fill(args.image)
        page.get_by_role("button", name="Save device").click()
    else:
        # Never operate on an arbitrary saved or persistent Android data volume.
        devices = page.evaluate("JSON.parse(localStorage.getItem('podish.android.devices.v1') || '[]')")
        if (len(devices) != 1 or devices[0]["device"]["name"] != "Android 13 software boot"
            or devices[0]["device"]["imagePath"] != args.image
            or devices[0]["device"].get("dataVolumeId") is not None):
            raise RuntimeError("Profile directory is not this observer's temporary Android device")
    start_device.click()
    start = time.monotonic()
    if args.profile_host:
        sample_host(0)
        next_sample = 20
    first = None
    previous = None
    last_capture = -30
    milestone_captures = set()
    profile_window = 0
    cpu_profiler = None
    native_samples = []
    while True:
        elapsed = int(time.monotonic() - start)
        if windows and profile_window < len(windows):
            beginning, ending = windows[profile_window]
            if cpu_profiler is None and elapsed >= beginning:
                cpu_profiler = WorkerCpuProfiler(browser, page, args.url)
                print(f"T+{elapsed} CPU PROFILE START {beginning}:{ending}", flush=True)
                if args.native_sample:
                    # Sample only the busiest renderer in this process tree.
                    import psutil
                    renderers = []
                    for proc in psutil.Process().children(recursive=True):
                        try:
                            if "--type=renderer" in proc.cmdline():
                                times = proc.cpu_times()
                                renderers.append((times.user + times.system, proc.pid))
                        except (psutil.NoSuchProcess, psutil.AccessDenied, psutil.ZombieProcess):
                            continue
                    if renderers:
                        _, pid = max(renderers)
                        out = args.out / f"native-{beginning:04}-{ending:04}.txt"
                        try:
                            with out.with_suffix(".log").open("w") as stream:
                                native_samples.append(subprocess.Popen(
                                    ["/usr/bin/sample", str(pid), "5", "1", "-file", str(out)],
                                    stdout=stream, stderr=subprocess.STDOUT))
                        except OSError as exc:
                            print(f"T+{elapsed} native sample unavailable: {exc}", flush=True)
            if cpu_profiler is not None and elapsed >= ending:
                profile = cpu_profiler.stop()
                (args.out / f"owner-{beginning:04}-{ending:04}.cpuprofile").write_text(json.dumps(profile))
                print(f"T+{elapsed} CPU PROFILE STOP {beginning}:{ending} samples={len(profile.get('samples', []))}", flush=True)
                cpu_profiler = None
                profile_window += 1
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
    if cpu_profiler is not None:
        beginning, ending = windows[profile_window]
        profile = cpu_profiler.stop()
        (args.out / f"owner-{beginning:04}-{ending:04}-partial.cpuprofile").write_text(json.dumps(profile))
    for proc in native_samples:
        try: proc.wait(timeout=10)
        except subprocess.TimeoutExpired: proc.terminate()
    print(f"RESULT first_frame_seconds={first} final_status={status} "
          f"guest_boot_completed_seconds={observed['boot_completed']} "
          f"guest_init_boot_completed_action_seconds={observed['init_boot_completed_action']} "
          f"guest_launcher_displayed_seconds={observed['launcher_displayed']}", flush=True)
    if status in ("First frame received", "Session started · waiting for display"):
        page.get_by_role("button", name="Stop session").click()
        expect(page.locator(".android-status")).to_have_text("Stopped", timeout=15000)
        print("STOP", page.locator(".android-session-detail").inner_text(), flush=True)
    elif status in ("Preparing runtime", "Loading image"):
        page.get_by_role("button", name="Cancel launch").click()
    (args.out / "result.json").write_text(json.dumps({
        "url": navigation_url, "image": args.image,
        "profile_dir": str(args.profile_dir) if args.profile_dir else None,
        "launch_seconds": start - origin, "observed_from_navigation_seconds": observed,
        "first_frame_ui_seconds": first, "final_status": status,
        "observation_seconds": elapsed, "image_cache_stats": cache_stats,
        "table_growth": table_growth
    }, indent=2) + "\n")
    if context is not None:
        context.close()
    else:
        browser.close()
    if args.require_boot_completed and observed["boot_completed"] is None:
        raise SystemExit("Guest boot_completed=1 was not observed")
    if args.require_init_boot_completed and observed["init_boot_completed_action"] is None:
        raise SystemExit("Init action on sys.boot_completed=1 was not observed")
    if args.require_launcher_displayed and observed["launcher_displayed"] is None:
        raise SystemExit("Guest Launcher3 displayed log was not observed")
