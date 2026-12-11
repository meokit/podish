#!/usr/bin/env python3
"""Independent Stage 2 S03 Browser verification, including real OPFS restarts."""
import argparse
import functools
from http.server import ThreadingHTTPServer
import io
import json
from pathlib import Path
import re
import subprocess
import sys
import tarfile
from threading import Thread
import time
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

RC = "vendor/etc/init/podish-stage2-lifecycle.rc"
FILTER = "libc:F linker:E"
EXTRA = " vold:V StorageManagerService:V StorageSessionController:V Stage2Storage:V"
BOOTS = (("temporary", "temp", None), ("first", "A", "s03-A"),
         ("cold", "A", "s03-A"), ("first", "B", "s03-B"),
         ("cold", "A", "s03-A"))

PAGE = """<!doctype html><meta charset="utf-8"><pre></pre><canvas width="960" height="540"></canvas>
<script type="module">
import {createPodishWorkerClient} from '/src/worker-client.js';
const client = createPodishWorkerClient();
const pre = document.querySelector('pre');
client.onLog((_, message) => {
    if (message.includes('[guest kmsg]')) {
        pre.textContent += message + '\\n';
        const body = message.split('[guest kmsg]')[1].trim();
        if (body === 'S03_PASS') pre.dataset.result = 'pass';
        if (body.startsWith('S03_FAIL')) pre.dataset.result = 'fail';
    }
});
client.onError(error => pre.dataset.error = String(error));
client.onControl(data => {
    if (data[0] === 2 && data.length >= 5)
        pre.dataset.exit = new DataView(data.buffer, data.byteOffset).getInt32(1, true);
});
window.run = async (imagePath, volumeId) => {
    try {
        const url = new URL(imagePath, location.href);
        const config = {version: 1, name: 'S03 diagnostic', imagePath: url.pathname,
            memoryMiB: 1536, orientation: 'landscape', fps: 30,
            dataVolumeId: volumeId, dataQuotaBytes: volumeId === null ? 0 : 2147483648};
        await client.ready;
        const hardware = volumeId === null;
        client.attachDesktop(document.querySelector('canvas'), hardware);
        const result = JSON.parse(hardware
            ? await client.invoke('StartAndroidDesktopWithWebGpu', [url.href, 24, 80])
            : await client.invoke('StartAndroidDevice', [url.href, JSON.stringify(config), 24, 80]));
        if (!result.ok) throw Error(result.error);
        client.startRunLoop();
    } catch (error) { pre.dataset.error = String(error); }
};
window.stop = () => client.stopSession();
window.terminate = () => client.terminate();
</script>"""


def extend_log_filter(rc):
    """Only change the copied diagnostic service, never the base or P03 runner."""
    if rc.count(FILTER) != 1 or " vold:V" in rc:
        raise ValueError("Unexpected Stage 2 lifecycle logcat contract")
    return rc.replace(FILTER, FILTER + EXTRA)


def verdict(log, mode, tag):
    bodies = [line.split("[guest kmsg]", 1)[1].strip()
              for line in log.splitlines() if "[guest kmsg]" in line]
    required = ["S03_BOOT_READY", "S03_MOUNTED", "S03_UID_ISOLATION_PASS",
                "S03_SYNC_COMPLETE", "S03_PASS"]
    if mode == "cold":
        required += ["S03_COLD_BEFORE_APP", f"S03_COLD_TAG {tag}"]
        if "S03_APP_PASS" in bodies:
            raise ValueError("Cold check reran app")
    else:
        required += ["S03_FRESH_DEVICE", "S03_APP_PASS", f"S03_WRITTEN_TAG {tag}"]
    if mode == "temporary":
        required += ["S03_UNMOUNTED", "S03_REMOUNT_PASS"]
    missing = [key for key in required if key not in bodies]
    if missing or any(line.startswith("S03_FAIL") for line in bodies):
        raise ValueError(f"Missing/failed guest assertions: {missing}")
    if not any(line.startswith("S03_ALIAS_PASS uid=") for line in bodies):
        raise ValueError("Missing alias evidence")
    for tag_name in ("vold", "StorageManagerService"):
        if not re.search(r"[VDIWEF]/" + tag_name + r"\s*\(", log):
            raise ValueError(f"Missing logcat evidence for {tag_name}")
    if re.search(r"Failed to bind mount.*(?:Device or resource busy|EBUSY)", log, re.I):
        raise ValueError("vold bind EBUSY")
    return True


def alias_stats(log):
    """Record per-boot guest directory/file identities and permission bits."""
    return re.findall(r"\[guest kmsg\] S03_STAT (\d+:\d+ \d+:\d+:\d+ /[^\n]+)", log)


def lifecycle_rc(base):
    metadata = json.loads(base.read_text())
    rc = None
    for layer in metadata["Layers"]:
        with tarfile.open(base.parent / layer["BlobPath"], "r") as archive:
            try:
                item = archive.getmember(RC)
            except KeyError:
                continue
            rc = archive.extractfile(item).read().decode()
    if rc is None:
        raise ValueError("Missing Stage 2 lifecycle service")
    return rc


def append_overlay(base, overlay, image):
    subprocess.run([sys.executable, str(ROOT / "android/append-framework-overlay.py"),
                    str(base), str(overlay), str(image)], check=True)


def prepare_luanti_log_image(base, out):
    """Add only observation tags to a new diagnostic image for real-game QA."""
    rc = extend_log_filter(lifecycle_rc(base))
    rc = rc.replace(FILTER + EXTRA, FILTER + EXTRA + " MainActivity:V Utils:V UnzipService:V Luanti:V SDL:V")
    overlay = out / "luanti-logcat.tar"
    with tarfile.open(overlay, "w") as archive:
        payload = rc.encode()
        item = tarfile.TarInfo(RC)
        item.size, item.mode = len(payload), 0o644
        archive.addfile(item, io.BytesIO(payload))
    image = out / "luanti-log-image"
    append_overlay(base, overlay, image)
    return image / "image.json"


def prepare(base, apk, out, mode, tag):
    rc = lifecycle_rc(base)
    shell = (Path(__file__).with_name("browser-s03-probe.sh").read_text()
             .replace("@MODE@", mode).replace("@TAG@", tag))
    overlay = out / f"{mode}-{tag}.tar"
    with tarfile.open(overlay, "w") as archive:
        for name, value, perms in (
                (RC, extend_log_filter(rc).encode(), 0o644),
                ("podish-desktop/home-probe.sh", shell.encode(), 0o755),
                ("system/etc/podish-game.apk", apk.read_bytes(), 0o644)):
            item = tarfile.TarInfo(name)
            item.size, item.mode = len(value), perms
            archive.addfile(item, io.BytesIO(value))
    image = out / f"{mode}-{tag}"
    append_overlay(base, overlay, image)
    return image


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("wwwroot", "image", "apk", "out", "chrome"):
        parser.add_argument("--" + name, type=lambda s: Path(s).resolve(), required=True)
    parser.add_argument("--deadline", type=int, default=900)
    parser.add_argument("--persistent-only", action="store_true",
                        help="Run the four OPFS boots independently of a completed temporary trial")
    args = parser.parse_args()
    if args.out.is_relative_to(ROOT):
        parser.error("Choose a new external artifact directory")
    from playwright.sync_api import sync_playwright
    args.out.mkdir(parents=True)
    boots = BOOTS[1:] if args.persistent_only else BOOTS
    fixtures = {}
    for mode, tag, _ in boots:
        if (mode, tag) not in fixtures:
            fixtures[mode, tag] = prepare(args.image, args.apk, args.out, mode, tag)

    class Handler(CoopCoepHandler):
        def translate_path(self, raw):
            path = urlsplit(raw).path
            if path.startswith("/fixtures/"):
                translated = Path(super().translate_path(path.removeprefix("/fixtures/")))
                return str(args.out / translated.relative_to(args.wwwroot))
            if path.startswith("/src/"):
                translated = Path(super().translate_path(path.removeprefix("/src/")))
                return str(ROOT / "Podish.Browser/frontend/src" / translated.relative_to(args.wwwroot))
            if path.startswith("/public/"):
                return super().translate_path(path.removeprefix("/public"))
            return super().translate_path(raw)

        def do_GET(self):
            if urlsplit(self.path).path == "/probe":
                data = PAGE.encode()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)
            else:
                try:
                    super().do_GET()
                except (BrokenPipeError, ConnectionResetError):
                    pass

        def log_message(self, *_):
            pass

    results = []
    initial_volume_stats = {}
    with ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(
            Handler, directory=str(args.wwwroot))) as server:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            with sync_playwright() as pw:
                # Persistent browser profile; same origin and OPFS across fresh workers/pages.
                context = pw.chromium.launch_persistent_context(
                    str(args.out / "chrome-profile"), executable_path=str(args.chrome),
                    headless=True, ignore_default_args=["--use-angle"],
                    args=["--disable-background-networking"])
                try:
                    for idx, (mode, tag, volume) in enumerate(boots, 1):
                        page = context.new_page()
                        started = time.monotonic()
                        row = dict(boot=idx, mode=mode, tag=tag, volume=volume,
                                   display="software" if volume else "ANGLE-WebGPU",
                                   quota_bytes=2147483648 if volume else 0, passed=False)
                        prefix = args.out / f"boot-{idx}"
                        with prefix.with_suffix(".console.log").open("w") as logs:
                            def record(message):
                                logs.write(message.text + "\n")
                                logs.flush()
                            page.on("console", record)
                            try:
                                page.goto(f"http://127.0.0.1:{server.server_port}/probe?rawwasm=1&imageCache=off")
                                page.wait_for_function("typeof window.run === 'function'")
                                page.evaluate("([p,v]) => window.run(p,v)",
                                              [f"/fixtures/{fixtures[mode, tag].name}/image.json", volume])
                                page.wait_for_function(
                                    "document.querySelector('pre').dataset.result || document.querySelector('pre').dataset.error || document.querySelector('pre').dataset.exit",
                                    timeout=args.deadline * 1000)
                                pre = page.locator("pre")
                                if pre.get_attribute("data-result") != "pass":
                                    failure = re.findall(r"\[guest kmsg\] (S03_FAIL [^\n]+)", pre.inner_text())
                                    reason = (failure[-1] if failure else pre.get_attribute("data-error")
                                              or f"guest exit={pre.get_attribute('data-exit')}")
                                    raise ValueError(reason)
                                verdict(pre.inner_text(), mode, tag)
                                row["alias_stats"] = alias_stats(pre.inner_text())
                                if len(row["alias_stats"]) != (12 if mode == "temporary" else 6):
                                    raise ValueError("Incomplete guest alias stat evidence")
                                metadata = [entry.split(" ", 1)[1] for entry in row["alias_stats"]]
                                if volume and mode == "first":
                                    initial_volume_stats[volume] = metadata
                                elif volume and metadata != initial_volume_stats.get(volume):
                                    raise ValueError("Cold ownership/permission differs from initial boot")
                                page.evaluate("window.stop()")
                                page.wait_for_function("document.querySelector('pre').dataset.exit !== undefined", timeout=60000)
                                row["exit"] = pre.get_attribute("data-exit")
                                verdict(pre.inner_text(), mode, tag)
                                row["passed"] = True
                            except Exception as exc:
                                row["error"] = str(exc)
                            finally:
                                prefix.with_suffix(".log").write_text(page.locator("pre").inner_text())
                                page.evaluate("window.terminate?.()")
                                page.close()
                        row["seconds"] = round(time.monotonic() - started, 3)
                        results.append(row)
                        (args.out / "results.json").write_text(json.dumps(results, indent=2) + "\n")
                        print(json.dumps(row), flush=True)
                        if not row["passed"]:
                            # Temporary failure must not prevent an independent OPFS trial.
                            if mode != "temporary":
                                break
                finally:
                    context.close()
        finally:
            server.shutdown()
            thread.join()
    return 0 if len(results) == len(boots) and all(r["passed"] for r in results) else 1


if __name__ == "__main__":
    sys.exit(main())
