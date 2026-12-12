#!/usr/bin/env python3
"""Bounded real Alpine/AArch64 Chromium/WASM storage stress and cache profile.

Supply a disposable prepared image with browser-storage-stress.c at
/bin/podish-storage-probe. The harness binds an ephemeral loopback server and
launches its own fresh browser context(s); it does not touch another origin's
persistent volume. Results are retained outside git.
"""
from __future__ import annotations
import argparse
from functools import partial
from http.server import ThreadingHTTPServer
import json
import re
from pathlib import Path
import shlex
import subprocess
import sys
import threading
import time
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

PAGE = r"""<!doctype html><meta charset="utf-8"><pre></pre>
<script type="module">
import {createPodishWorkerClient} from '/src/worker-client.js';
const client = createPodishWorkerClient();
const result = document.querySelector('pre');
const decoder = new TextDecoder();
window.profile = {events: []};
let partial = '';
client.onOutput((_, data) => {
    const text = decoder.decode(data, {stream: true});
    result.textContent += text;
    partial += text;
    const lines = partial.split('\n');
    partial = lines.pop();
    for (const line of lines) {
        if (/^STRESS_(METRIC|DURABLE_READY|RECOVERY_PASS)/.test(line.trim()))
            profile.events.push({line: line.trim(), ms: performance.now()});
    }
});
client.onControl(data => {
    if (data[0] === 2 && data.length >= 5) {
        result.dataset.exit = new DataView(data.buffer, data.byteOffset).getInt32(1, true);
        profile.exit = performance.now();
    }
});
client.onError(error => result.dataset.error = String(error));
window.run = async (method, args, command) => {
    profile.begin = performance.now();
    try {
        const session = JSON.parse(await client.invoke(method, args));
        if (!session.ok) throw Error(session.error);
        profile.invoked = performance.now();
        client.startRunLoop();
        if (await client.writeInput(new TextEncoder().encode(command)) <= 0)
            throw Error('input was not accepted');
        profile.input = performance.now();
    } catch (error) { result.dataset.error = String(error); }
};
window.stats = () => ({...profile, cache: client.getImageCacheStats()});
window.end = () => client.terminate();
window.volumeLayout = async id => {
    const root = await navigator.storage.getDirectory();
    const dir = await root.getDirectoryHandle('podish-data-volumes-v1');
    const volume = await dir.getDirectoryHandle(id);
    let bytes = 0;
    async function sum(directory) {
        for await (const [, handle] of directory.entries()) {
            if (handle.kind === 'file') bytes += (await handle.getFile()).size;
            else await sum(handle);
        }
    }
    await sum(volume);
    let liveFiles = 0;
    const live = await volume.getDirectoryHandle('live');
    for await (const [, handle] of live.entries())
        if (handle.kind === 'file') liveFiles++;
    return {bytes, liveFiles};
};
window.cacheBytes = async () => {
    const root = await navigator.storage.getDirectory();
    try {
        const dir = await root.getDirectoryHandle('podish-image-cache-v1');
        let bytes=0, files=0;
        for await (const [, handle] of dir.entries()) {
            if (handle.kind !== 'file') continue;
            bytes += (await handle.getFile()).size; files++;
        }
        return {bytes, files};
    } catch (error) {
        if (error.name === 'NotFoundError') return {bytes:0, files:0};
        throw error;
    }
};
</script>"""

# Test-only instrumentation, appended to the exact published worker module.
# It changes no guest I/O result; every flush snapshot includes cumulative
# operations. Abrupt termination can retain the latest observed flush snapshot
# even if the volume close never runs. Measured times include JS wrapper call
# and SyncAccessHandle time but NOT managed P/Invoke or COW CPU processing.
OPFS_PROFILE_JS = r"""
export function dataVolumeImports(getHeap) {
    const actual = unprofiledDataVolumeImports(getHeap);
    const stats = new Map();
    const state = token => {
        if (!stats.has(token)) stats.set(token, {});
        return stats.get(token);
    };
    const snapshot = token => console.info('OPFS_PROFILE ' + JSON.stringify({
        token, ops: state(token),
        wasmHeapBytes: getHeap().buffer.byteLength
    }));
    function measure(token, key, fn, args) {
        const t0 = performance.now();
        const result = fn(...args);
        const ms = performance.now() - t0;
        const s = state(token)[key] ??= {count:0, ms:0, bytes:0, maxMs:0, errors:0};
        s.count++; s.ms += ms; s.maxMs = Math.max(s.maxMs, ms);
        if (typeof result === 'number' && result < 0) s.errors++;
        if (/read|write/.test(key) && result > 0) s.bytes += result;
        if (/flush/.test(key) && result === 0) snapshot(token);
        return result;
    }
    // SQLite uses direct metadata SyncAccessHandles, not the payload imports.
    for (const [name, fn] of Object.entries(sqliteIo)) {
        sqliteIo[name] = (...args) => measure(Number(args[0].split('/')[2]), 'sqlite_' + name, fn, args);
    }
    const wrapped = {};
    for (const [name, fn] of Object.entries(actual)) {
        wrapped[name] = (...args) => {
            const token = args[0];
            if (name === 'dataVolumeClose') snapshot(token);
            return measure(token, name.replace('dataVolume', '').toLowerCase(), fn, args);
        };
    }
    return wrapped;
}
"""


class Rate:
    """Shared aggregate server-body rate limiter, fixed one sleep per request."""
    def __init__(self, rtt_ms, mib_sec):
        self.rtt = rtt_ms / 1000
        self.bytes_sec = mib_sec * (1024 * 1024)
        self.lock = threading.Lock()
        self.slot = 0.0

    def chunk(self, count):
        if not self.bytes_sec:
            return
        with self.lock:
            self.slot = max(self.slot, time.monotonic()) + count / self.bytes_sec
            end = self.slot
        time.sleep(max(0, end - time.monotonic()))


def proc_snapshot(browser):
    """CPU seconds from CDP, RSS from host ps (instantaneous, not peak)."""
    try:
        cdp = browser.new_browser_cdp_session()
        info = cdp.send("SystemInfo.getProcessInfo")["processInfo"]
        cdp.detach()
        ids = [str(item["id"]) for item in info]
        proc = subprocess.run(["ps", "-o", "pid=,rss=", "-p", ",".join(ids)],
                              capture_output=True, text=True, check=False)
        rss = {}
        for line in proc.stdout.splitlines():
            pid, kib = line.split()
            rss[int(pid)] = int(kib) * 1024
        return {"cpu_by_pid": {str(i["id"]): i["cpuTime"] for i in info},
                "rss_bytes": sum(rss.values()), "processes": len(info)}
    except Exception as exc:
        return {"unavailable": str(exc)}


class WorkerProfiler:
    """Scoped V8 sampling of this run's own emulator worker via nested CDP."""
    def __init__(self, browser, page, origin):
        self.page = page
        self.cdp = browser.new_browser_cdp_session()
        self.responses = {}
        self.seq = 0
        self.session_id = None
        self.cdp.on("Target.receivedMessageFromTarget", self.on_message)
        try:
            deadline = time.monotonic()+5
            while True:
                targets = self.cdp.send("Target.getTargets")["targetInfos"]
                worker = next((t for t in targets if t["type"] == "worker" and
                               t["url"].startswith(origin + "/podish-worker.mjs")), None)
                if worker:
                    break
                if time.monotonic() > deadline:
                    raise RuntimeError("No owned Podish worker target")
                page.wait_for_timeout(20)
            self.session_id = self.cdp.send("Target.attachToTarget",
                                           {"targetId": worker["targetId"], "flatten": False})["sessionId"]
            self.send("Profiler.enable")
            self.send("Profiler.setSamplingInterval", {"interval": 1000})
            self.send("Profiler.start")
        except Exception:
            self.close()
            raise

    def on_message(self, event):
        if event["sessionId"] == self.session_id:
            response = json.loads(event["message"])
            if "id" in response:
                self.responses[response["id"]] = response

    def send(self, method, params=None):
        self.seq += 1
        seq = self.seq
        self.cdp.send("Target.sendMessageToTarget", {
            "sessionId": self.session_id,
            "message": json.dumps({"id": seq, "method": method, "params": params or {}})
        })
        deadline = time.monotonic()+10
        while seq not in self.responses:
            if time.monotonic() > deadline:
                raise TimeoutError(method)
            self.page.wait_for_timeout(10)
        response = self.responses.pop(seq)
        if "error" in response:
            raise RuntimeError(response["error"])
        return response.get("result", {})

    def stop(self):
        return self.send("Profiler.stop")["profile"]

    def close(self):
        try:
            if self.session_id:
                self.cdp.send("Target.detachFromTarget", {"sessionId": self.session_id})
        finally:
            self.cdp.detach()


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--wwwroot", required=True, type=Path)
    p.add_argument("--image", required=True, type=Path)
    p.add_argument("--out", required=True, type=Path)
    p.add_argument("--frontend-root", type=Path, default=ROOT / "Podish.Browser/frontend", help="Source frontend tree to serve for the client modules")
    p.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    p.add_argument("--blocks", type=int, default=2048)
    p.add_argument("--files", type=int, default=256)
    p.add_argument("--updates", type=int, default=1024)
    p.add_argument("--rtt-ms", type=float, default=30)
    p.add_argument("--mib-sec", type=float, default=4)
    p.add_argument("--timeout-sec", type=int, default=180)
    p.add_argument("--cache-repeats", type=int, default=2)
    p.add_argument("--storage-only", action="store_true")
    p.add_argument("--persistent-profile", action="store_true", help="Use owned persistent Chromium profile; restart browser between crash and recovery (storage-only)")
    p.add_argument("--cache-pressure", action="store_true", help="Also test constrained 2 MiB cache and explicit preload refusal")
    p.add_argument("--cache-only", action="store_true")
    p.add_argument("--cache-script-file", type=Path, help="Guest shell workload for cache comparisons; must print SHA256 lines")
    p.add_argument("--min-checksums", type=int, default=1, help="Minimum SHA256 output lines for a custom workload")
    p.add_argument("--expected-checksums-file", type=Path, help="Independent expected SHA256 lines for a custom cache workload")
    p.add_argument("--cache-modes", nargs="+", choices=("off", "on", "preload"), default=("off", "on", "preload"))
    p.add_argument("--image-query", default="", help="Additional URL query parameters, e.g. imageIo=baseline")
    p.add_argument("--cpu-profile", action="store_true", help="Separate workload run with CDP V8 CPU sampling of guest worker")
    args = p.parse_args()
    if not (32 <= args.blocks <= 16384 and 4 <= args.files <= 4096 and args.files % 4 == 0
            and 0 <= args.updates <= 8192 and 0 <= args.rtt_ms <= 2000 and 0 <= args.mib_sec <= 1000
            and 1 <= args.cache_repeats <= 5 and 10 <= args.timeout_sec <= 600):
        p.error("out-of-range workload or shaping limits")
    if args.cpu_profile and (args.persistent_profile or not args.storage_only):
        p.error("--cpu-profile requires --storage-only without --persistent-profile")
    if args.persistent_profile and not args.storage_only:
        p.error("--persistent-profile requires --storage-only")
    if args.cache_script_file and (args.storage_only or args.min_checksums < 1):
        p.error("custom cache workloads require cache trials and at least one checksum")
    if args.expected_checksums_file and not args.cache_script_file:
        p.error("--expected-checksums-file requires a custom cache workload")
    expected_file_checksums = None
    if args.expected_checksums_file:
        expected_file_checksums = re.findall(r"(?m)^([0-9a-f]{64}) +(/[^\r\n]+)",
                                            args.expected_checksums_file.read_text())
        if len(expected_file_checksums) < args.min_checksums:
            p.error("Insufficient expected checksum lines")
    cache_script = args.cache_script_file.read_text() if args.cache_script_file else (
        "set -e; test $(cat /etc/alpine-release) = 3.22.0; /bin/ls -l /bin >/tmp/ls; "
        "/bin/busybox sha256sum /bin/podish-storage-probe /bin/busybox /lib/ld-musl-aarch64.so.1 >/tmp/hash; cat /tmp/hash")
    args.out.mkdir(parents=True, exist_ok=False)
    module = (args.wwwroot / "podish-data-volume.mjs").read_text()
    expected = "export function dataVolumeImports(getHeap)"
    if module.count(expected) != 1:
        p.error("published data-volume module does not match profile wrapper")
    profiled = module.replace(expected, "function unprofiledDataVolumeImports(getHeap)") + OPFS_PROFILE_JS
    (args.out / "profiled-data-volume.mjs").write_text(profiled)
    request_log = []
    lock = threading.Lock()
    rate = None

    class Handler(CoopCoepHandler):
        def translate_path(self, raw):
            path = urlsplit(raw).path
            if path.startswith("/fixture/"):
                return str(args.image / path.removeprefix("/fixture/"))
            if path.startswith("/src/"):
                return str(args.frontend_root / "src" / path.removeprefix("/src/"))
            if path.startswith("/public/"):
                return str(args.frontend_root / "public" / path.removeprefix("/public/"))
            return super().translate_path(path)

        def payload(self, data, content_type):
            self.send_response(200)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):
            path = urlsplit(self.path).path
            if path == "/probe":
                return self.payload(PAGE.encode(), "text/html; charset=utf-8")
            if path == "/podish-data-volume.mjs":
                return self.payload(profiled.encode(), "text/javascript")
            self.fixture_path = path if path.startswith("/fixture/") else None
            self.transferred = 0
            self.status = None
            start = time.monotonic()
            try:
                if self.fixture_path and rate:
                    time.sleep(rate.rtt)
                super().do_GET()
            except (BrokenPipeError, ConnectionResetError):
                pass
            finally:
                if self.fixture_path:
                    with lock:
                        request_log.append({"path": path, "range": self.headers.get("Range"),
                                            "body_bytes": self.transferred, "status": self.status,
                                            "ms": 1000 * (time.monotonic()-start)})

        def send_response(self, code, message=None):
            self.status = int(code)
            super().send_response(code, message)

        def copyfile(self, source, outputfile):
            if not self.fixture_path:
                return super().copyfile(source, outputfile)
            remaining = self.range[1] - self.range[0] + 1 if hasattr(self, "range") else None
            while remaining != 0:
                chunk = source.read(65536 if remaining is None else min(65536, remaining))
                if not chunk:
                    break
                if rate:
                    rate.chunk(len(chunk))
                outputfile.write(chunk)
                self.transferred += len(chunk)
                if remaining is not None:
                    remaining -= len(chunk)

        def log_message(self, *args):
            pass

    result = {"parameters": {k: str(v) if isinstance(v, Path) else v for k, v in vars(args).items()},
              "cases": []}
    result_path = args.out / "results.json"
    with ThreadingHTTPServer(("127.0.0.1", 0), partial(Handler, directory=str(args.wwwroot))) as server:
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        origin = f"http://127.0.0.1:{server.server_port}"
        image = origin + "/fixture/image.json"

        def run_case(browser, context, name, query, method, config, script, crash=False, volume=None, expected_error=None):
            nonlocal rate
            before = proc_snapshot(browser)
            page = context.new_page()
            logs = []
            snapshots = []
            event_start = time.monotonic()
            page.on("console", lambda m: logs.append(m.text))
            page.on("pageerror", lambda error: logs.append(f"PAGE ERROR: {error}"))
            def collect_log(message):
                if message.text.startswith("OPFS_PROFILE "):
                    snapshots.append(json.loads(message.text.removeprefix("OPFS_PROFILE ")))
            page.on("console", collect_log)
            with lock:
                begin_req = len(request_log)
            record = dict(name=name, status="failed")
            profiler = None
            try:
                page.goto(f"{origin}/probe?{query}", wait_until="domcontentloaded")
                page.wait_for_function("typeof window.run === 'function'")
                assert page.evaluate("crossOriginIsolated")
                if args.cpu_profile and name == "stress-crash":
                    profiler = WorkerProfiler(browser, page, origin)
                cmd = "sh -c " + shlex.quote(script) + "; exit $?\n"
                page.evaluate("args => { void window.run(...args); }", [method, config, cmd])
                expression = """document.querySelector('pre').dataset.error !== undefined ||
                    document.querySelector('pre').dataset.exit !== undefined"""
                if crash:
                    expression += " || profile.events.some(e=>e.line==='STRESS_DURABLE_READY')"
                page.wait_for_function(expression, timeout=args.timeout_sec * 1000)
                output = page.locator("pre").inner_text()
                record["cache_checksums"] = re.findall(r"(?m)^([0-9a-f]{64}) +(/[^\r\n]+)", output)
                if profiler:
                    profile = profiler.stop()
                    (args.out / f"{name}.cpuprofile").write_text(json.dumps(profile))
                    profiler.close()
                    profiler = None
                record["page"] = page.evaluate("window.stats()")
                record["host_wall_ms"] = 1000 * (time.monotonic()-event_start)
                record["opfs"] = snapshots[-1] if snapshots else None
                record["host_at_completion"] = proc_snapshot(browser)
                error = page.locator("pre").get_attribute("data-error")
                if expected_error:
                    assert error and expected_error in error, f"Expected {expected_error!r}, got {error!r}"
                    record["expected_error"] = error
                elif error:
                    raise RuntimeError(error)
                if expected_error:
                    pass
                elif crash:
                    assert record["page"]["events"][-1]["line"] == "STRESS_DURABLE_READY", output
                    assert "exit" not in record["page"], "unexpected graceful exit before crash"
                else:
                    assert page.locator("pre").get_attribute("data-exit") == "0", output
                if name.startswith("cache-"):
                    minimum = args.min_checksums if args.cache_script_file else 3
                    assert len(record["cache_checksums"]) >= minimum, record["cache_checksums"]
                # Terminate owned worker, not graceful-stop. This is also the
                # way the harness releases leases for normal exited sessions.
                page.evaluate("window.end()")
                if volume:
                    layout = page.evaluate("id=>window.volumeLayout(id)", volume)
                    record["volume_bytes"] = layout["bytes"]
                    record["live_files"] = layout["liveFiles"]
                record["cache_storage"] = page.evaluate("window.cacheBytes()")
                record["status"] = "pass"
                print(name, "PASS", round(record["host_wall_ms"]), "ms", flush=True)
                return record
            finally:
                if profiler:
                    profiler.close()
                (args.out / f"{name}.log").write_text(page.locator("pre").inner_text() if not page.is_closed() else "")
                (args.out / f"{name}-console.log").write_text("\n".join(logs))
                (args.out / f"{name}-opfs.json").write_text(json.dumps(snapshots, indent=2))
                if not page.is_closed():
                    page.evaluate("window.end?.()")
                    page.close()
                record["host_before"] = before
                record["host_after"] = proc_snapshot(browser)
                with lock:
                    req = request_log[begin_req:]
                    record["requests"] = {}
                    for name2, selector in (("blob", lambda r: "/blobs/" in r["path"]),
                                             ("pack", lambda r: "/packs/" in r["path"]),
                                             ("index", lambda r: "/indexes/" in r["path"]),
                                             ("metadata", lambda r: "/image.json" in r["path"]),
                                             ("manifest", lambda r: "/image-cache.json" in r["path"])):
                        record["requests"][name2] = {"count": sum(selector(r) for r in req),
                                                     "bytes": sum(r["body_bytes"] for r in req if selector(r))}
                    (args.out / f"{name}-http.json").write_text(json.dumps(req, indent=2))
                result["cases"].append(record)
                result_path.write_text(json.dumps(result, indent=2))

        try:
            with sync_playwright() as p:
                def launch_owned_context():
                    return p.chromium.launch_persistent_context(
                        str(args.out / "chromium-profile"),
                        executable_path=args.chrome, headless=True)
                if args.persistent_profile:
                    context = launch_owned_context()
                    browser = context.browser
                else:
                    browser = p.chromium.launch(executable_path=args.chrome, headless=True)
                if not args.cache_only:
                    if not args.persistent_profile:
                        context = browser.new_context()
                    volume = "stress"
                    n = f"{args.blocks} {args.files} {args.updates}"
                    quota = (args.blocks + args.files + 1024) * 4096
                    config = [image, volume, quota, 24, 80]
                    method = "StartPersistentStoredImageShell"
                    query = "rawwasm=1&imageCache=preload"
                    run_case(browser, context, "stress-crash", query, method, config,
                             f"/bin/podish-storage-probe crash {n}", crash=True, volume=volume)
                    if args.persistent_profile:
                        context.close()
                        context = launch_owned_context()
                        browser = context.browser
                    recover = run_case(browser, context, "stress-recover", query, method, config,
                                       f"/bin/podish-storage-probe recover {n}", volume=volume)
                    assert recover["page"]["events"][-1]["line"] == "STRESS_RECOVERY_PASS"
                    # Test logical quota enforcement separately, keeping the
                    # verified stress dataset untouched.
                    for label, quotas, script in (
                        ("fill", 4<<20, "set -e; if dd if=/dev/zero of=/data/q bs=65536 count=65; then exit 1; fi; test $(stat -c %s /data/q) = 4194304; sync"),
                        ("grow", 6<<20, "set -e; test $(stat -c %s /data/q) = 4194304; dd if=/dev/zero bs=65536 count=32 >>/data/q; test $(stat -c %s /data/q) = 6291456; sync"),
                        ("shrink", 3<<20, "set -e; test $(stat -c %s /data/q) = 6291456; if echo x >>/data/q; then exit 1; fi; rm /data/q; dd if=/dev/zero of=/data/q2 bs=65536 count=48; sync"),
                    ):
                        run_case(browser, context, "quota-"+label, query, method,
                                 [image, "quota", quotas, 24, 80], script, volume="quota")
                    context.close()
                if not args.storage_only:
                    # Different contexts = different isolated cache storage
                    # per repetition and policy. Warm runs reuse first context
                    # only; every run creates a fresh worker/page.
                    expected_checksums = expected_file_checksums
                    for rep in range(1, args.cache_repeats+1):
                        for mode in args.cache_modes:
                            context = browser.new_context()
                            for temp in ("cold", "warm"):
                                rate = Rate(args.rtt_ms, args.mib_sec)
                                row = run_case(browser, context, f"cache-{rep}-{mode}-{temp}",
                                         f"rawwasm=1&imageCache={mode}&{args.image_query}", "StartStoredImageShell",
                                         [image, 24, 80],
                                         cache_script)
                                if expected_checksums is None:
                                    expected_checksums = row["cache_checksums"]
                                else:
                                    assert row["cache_checksums"] == expected_checksums
                                if temp == "warm" and mode != "off":
                                    assert all(row["requests"][part]["count"] == 0
                                               for part in ("blob", "pack", "index", "metadata")), row["requests"]
                            context.close()
                    if args.cache_pressure:
                        context = browser.new_context()
                        script = "set -e; /bin/busybox sha256sum /bin/podish-storage-probe /bin/busybox /lib/ld-musl-aarch64.so.1"
                        for temp in ("cold", "warm"):
                            rate = Rate(args.rtt_ms, args.mib_sec)
                            row = run_case(browser, context, "pressure-on-" + temp,
                                           "rawwasm=1&imageCache=on&imageCacheMiB=2",
                                           "StartStoredImageShell", [image,24,80], script)
                            assert row["cache_storage"]["bytes"] <= 2 << 20
                        rate = Rate(args.rtt_ms, args.mib_sec)
                        run_case(browser, context, "pressure-preload-refusal",
                                 "rawwasm=1&imageCache=preload&imageCacheMiB=2",
                                 "StartStoredImageShell", [image,24,80], "exit 0",
                                 expected_error="preload would exceed image cache budget")
                        context.close()
                if not args.persistent_profile:
                    browser.close()
        finally:
            server.shutdown()
            thread.join()


if __name__ == "__main__":
    main()
