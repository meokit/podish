#!/usr/bin/env python3
"""Run the same real libfuse3 Alpine phase in a published Browser worker."""
import argparse
import functools
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import shlex
import sys
from threading import Thread
import time
from urllib.parse import urlsplit
from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

PAGE = """<!doctype html><meta charset="utf-8"><pre></pre>
<script type="module">
import {createPodishWorkerClient} from '/src/worker-client.js';
const client = createPodishWorkerClient();
const pre = document.querySelector('pre');
const decoder = new TextDecoder();
client.onOutput((_,data) => pre.textContent += decoder.decode(data, {stream:true}));
client.onError(error => pre.dataset.error = String(error));
client.onControl(data => {
    if (data[0] === 2 && data.length >= 5)
      pre.dataset.exit = new DataView(data.buffer,data.byteOffset).getInt32(1,true);
});
window.run = async (volume,command) => {
    try {
        const result = JSON.parse(await client.invoke('StartPersistentStoredImageShell',
            [new URL('/fixture/image.json',location.href).href,volume,67108864,24,100]));
        if (!result.ok) throw Error(result.error);
        client.startRunLoop();
        await client.writeInput(new TextEncoder().encode(command));
    } catch(e) { pre.dataset.error = String(e); }
};
window.stop = () => client.terminate();
</script>"""

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("--wwwroot", type=Path, required=True)
p.add_argument("--image", type=Path, required=True)
p.add_argument("--out", type=Path, required=True)
p.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
p.add_argument("--phase", action="append", choices=("basic", "namespace", "metadata", "mapped_read", "mapped", "permissions", "locks", "statfs", "stress", "concurrent", "disconnect", "persist_write", "persist_read"))
p.add_argument("--direct", action="store_true", help="Run identical storage stress against backing volume without FUSE")
p.add_argument("--deadline", type=float, default=60)
args = p.parse_args()
if args.direct and args.phase not in (["stress"], ["concurrent"]):
    p.error("--direct requires exactly --phase stress or --phase concurrent")
args.out.mkdir(parents=True, exist_ok=False)

class Handler(CoopCoepHandler):
    def translate_path(self, raw):
        path = urlsplit(raw).path
        if path.startswith("/fixture/"):
            return str(args.image / path.removeprefix("/fixture/"))
        if path.startswith("/src/"):
            return str(ROOT / "Podish.Browser/frontend/src" / path.removeprefix("/src/"))
        if path.startswith("/public/"):
            return super().translate_path(path.removeprefix("/public"))
        return super().translate_path(path)
    def do_GET(self):
        if urlsplit(self.path).path == "/probe":
            payload = PAGE.encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return
        try:
            return super().do_GET()
        except (BrokenPipeError, ConnectionResetError):
            pass
    def log_message(self, *_):
        pass

results = []
guest = (HERE / "guest-phase.sh").read_text()
if args.direct:
    guest = """set -eu
mkdir /data/fuse-backing
phase=$1
if [ "$phase" = concurrent ]; then
    children=""
    for worker in 0 1 2 3; do
        mkdir "/data/fuse-backing/worker-$worker"
        /bin/podish-fuse-client "/data/fuse-backing/worker-$worker" stress &
        children="$children $!"
    done
    for child in $children; do wait "$child"; done
    echo 'FUSE_CLIENT_PASS phase=concurrent'
else
    /bin/podish-fuse-client /data/fuse-backing "$phase"
fi
sync
echo 'DIRECT_PHASE_COMPLETE'
"""

with ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler, directory=str(args.wwwroot))) as server:
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        with sync_playwright() as pw:
            browser = pw.chromium.launch(executable_path=args.chrome, headless=True)
            context = browser.new_context()
            for phase in args.phase or ("basic", "namespace", "metadata", "mapped_read", "mapped", "permissions", "locks", "statfs", "stress", "concurrent", "disconnect", "persist_write", "persist_read"):
                page = context.new_page()
                logs = []
                page.on("console", lambda message: logs.append(message.text))
                page.on("pageerror", lambda error: logs.append(str(error)))
                start = time.monotonic()
                error = None
                result = page.locator("pre")
                try:
                    page.goto(f"http://127.0.0.1:{server.server_port}/probe?rawwasm=1&imageCache=off", wait_until="domcontentloaded")
                    page.wait_for_function("typeof window.run === 'function'")
                    cmd = "sh -c " + shlex.quote(guest) + " phase " + shlex.quote(phase) + "; exit $?\n"
                    volume = "fuse-persist" if phase in ("persist_write", "persist_read") else f"fuse-{phase}"
                    page.evaluate("args => window.run(...args)", [volume, cmd])
                    page.wait_for_function("document.querySelector('pre').dataset.exit !== undefined || document.querySelector('pre').dataset.error !== undefined", timeout=int(args.deadline*1000))
                except Exception as exc:
                    error = str(exc)
                text = result.inner_text()
                code = result.get_attribute("data-exit")
                error = error or result.get_attribute("data-error")
                (args.out / f"{phase}.log").write_text(text)
                # Interactive terminal input is echoed. Require markers on own
                # lines and the authoritative guest exit packet.
                lines = {line.strip() for line in text.splitlines()}
                row = dict(phase=phase, code=code, error=error, seconds=time.monotonic()-start,
                           passed=code == "0" and not error and f"FUSE_CLIENT_PASS phase={phase}" in lines and
                                  ("DIRECT_PHASE_COMPLETE" in lines if args.direct else
                                   "FUSE_ACTUAL_MOUNT_OK" in lines and "FUSE_UNMOUNT_OK" in lines and
                                   "FUSE_PHASE_COMPLETE" in lines and any(line.startswith("LIBFUSE_INIT") for line in lines)))
                results.append(row)
                print(json.dumps(row), flush=True)
                (args.out / "results.json").write_text(json.dumps(results, indent=2))
                page.evaluate("window.stop?.()")
                page.close()
                (args.out / f"{phase}-console.log").write_text("\n".join(logs))
                if phase == "basic" and "FUSE_ACTUAL_MOUNT_OK" not in lines:
                    break
            browser.close()
    finally:
        server.shutdown()
        thread.join()
if not all(row["passed"] for row in results):
    raise SystemExit(1)
