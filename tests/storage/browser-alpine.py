#!/usr/bin/env python3
"""Real browser Alpine persistent volume probe against a published WASM bundle.

Mount configuration is supplied by the tested browser's diagnostic launch
entrypoint. The script creates its own loopback origin and browser profile.
It records TAR HTTP requests at the server, with HTTP caching disabled.
"""
import argparse
from collections import Counter
from functools import partial
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import shlex
import sqlite3
import sys
import tarfile
from threading import Thread, Lock
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler

PAGE = """<!doctype html><meta charset="utf-8"><pre></pre>
<script type="module">
import {createPodishWorkerClient} from '/src/worker-client.js';
const result = document.querySelector('pre');
const decoder = new TextDecoder();
const client = createPodishWorkerClient();
window.runGuest = async (method, args, script) => {
  client.onOutput((_, data) => result.textContent += decoder.decode(data, {stream:true}));
  client.onControl(data => {
    if (data[0] === 2 && data.length >= 5)
      result.dataset.exit = new DataView(data.buffer, data.byteOffset).getInt32(1, true);
  });
  client.onError(error => result.dataset.error = String(error));
  try {
    const session = JSON.parse(await client.invoke(method, args));
    if (!session.ok) throw Error(session.error);
    client.startRunLoop();
    const bytes = new TextEncoder().encode(script);
    if (await client.writeInput(bytes) <= 0) throw Error('input was not accepted');
  } catch (error) { result.dataset.error = error.message; }
};
window.uploadVolume = async (id, quota) => {
    const file = new File(['synthetic file upload\\n'], 'upload.txt', {type:'text/plain'});
    await client.importDataVolumeFile(id, quota, file);
    // Upload must not overwrite existing files.
    let duplicateRejected = false;
    try { await client.importDataVolumeFile(id, quota, file); }
    catch (e) { duplicateRejected = /already exists/.test(String(e)); }
    if (!duplicateRejected) throw Error('Upload did not reject duplicate filename');
};
window.exportVolume = async (id, gzip) => {
    const archive = await client.exportDataVolume(id, gzip);
    const link = document.createElement('a');
    link.href = URL.createObjectURL(archive.file);
    link.download = gzip ? 'alpine-data.tar.gz' : 'alpine-data.tar';
    document.body.append(link);
    window.releaseArchive = async () => {
        URL.revokeObjectURL(link.href);
        link.remove();
        await archive.dispose();
    };
    link.click();
};
window.readVolumeLayout = async id => {
    const root = await navigator.storage.getDirectory();
    const volumes = await root.getDirectoryHandle('podish-data-volumes-v1');
    const volume = await volumes.getDirectoryHandle(id);
    const metadata = await volume.getFileHandle('metadata.sqlite3');
    const live = await volume.getDirectoryHandle('live');
    const names = [];
    for await (const [name] of live.entries()) names.push(name);
    return {data: Array.from(new Uint8Array(await (await metadata.getFile()).arrayBuffer())), names};
};
window.endGuest = () => client.terminate();
</script>"""

def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--wwwroot", required=True, type=Path)
    p.add_argument("--image", required=True, type=Path)
    p.add_argument("--out", required=True, type=Path)
    p.add_argument("--method", required=True, help="Browser export launching volume-mounted Alpine shell")
    p.add_argument("--args", required=True, help="JSON argument array; IMAGE is replaced with absolute image URL")
    p.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
    p.add_argument("--query", default="rawwasm=1")
    p.add_argument("--posix-probe", action="store_true")
    p.add_argument("--upload-volume", help="Upload a synthetic file to this stopped volume after phase one")
    p.add_argument("--export-volume", help="After successful second guest, download and inspect the complete stopped volume")
    p.add_argument("--cache-only", action="store_true", help="Run read-only command with legacy shell and assert zero warm TAR requests")
    p.add_argument("--quota-only", action="store_true", help="Validate adjustable volume quota across three workers")
    args = p.parse_args()
    if args.quota_only and (args.cache_only or args.posix_probe or args.upload_volume or args.export_volume):
        p.error("--quota-only cannot be combined with other probe modes")
    quota_scripts = {
        "initial": (4096, 'set -eu; if dd if=/dev/zero of=/data/q bs=1024 count=8; then exit 1; fi; test "$(stat -c %s /data/q)" = 4096; sync; echo ALPINE_QUOTA_PASS'),
        "grow": (8192, 'set -eu; test "$(stat -c %s /data/q)" = 4096; dd if=/dev/zero of=/data/q bs=1024 count=8; test "$(stat -c %s /data/q)" = 8192; sync; echo ALPINE_QUOTA_PASS'),
        "shrink": (2048, 'set -eu; test "$(stat -c %s /data/q)" = 8192; if echo z >> /data/q; then exit 1; fi; rm /data/q; dd if=/dev/zero of=/data/q2 bs=1024 count=2; sync; echo ALPINE_QUOTA_PASS'),
    }
    args.out.mkdir(parents=True, exist_ok=False)
    counts = Counter()
    lock = Lock()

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
            path = urlsplit(self.path).path
            if path == "/probe":
                payload = PAGE.encode()
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)
                return
            if path.startswith("/fixture/"):
                with lock:
                    counts[path] += 1
            try:
                super().do_GET()
            except (BrokenPipeError, ConnectionResetError):
                return
        def log_message(self, format, *values):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), partial(Handler, directory=str(args.wwwroot))) as server:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        origin = f"http://127.0.0.1:{server.server_port}"
        config = [origin + "/fixture/image.json" if a == "IMAGE" else a for a in json.loads(args.args)]
        try:
            with sync_playwright() as p:
                browser = p.chromium.launch(executable_path=args.chrome, headless=True)
                context = browser.new_context()
                all_counts = {}
                for phase in (tuple(quota_scripts) if args.quota_only else ("write", "read")):
                    page = context.new_page()
                    logs = []
                    page.on("console", lambda message: logs.append(f"{message.type}: {message.text}"))
                    page.on("pageerror", lambda error: logs.append(f"PAGE ERROR: {error}"))
                    try:
                        page.goto(f"{origin}/probe?{args.query}", wait_until="domcontentloaded")
                        page.wait_for_function("typeof window.runGuest === 'function'")
                        assert page.evaluate("crossOriginIsolated")
                        if args.quota_only:
                            quota, script = quota_scripts[phase]
                            config[2] = quota
                        else:
                            script = (HERE / f"alpine-{phase}.sh").read_text()
                        if args.cache_only:
                            script = "set -eu; test \"$(cat /etc/alpine-release)\" = 3.22.0; echo ALPINE_CACHE_PASS"
                        if args.posix_probe and not args.cache_only:
                            script += f"\n/bin/podish-storage-probe {phase}\n"
                        if phase == "read" and args.upload_volume:
                            script += '\ntest "$(cat /data/inbox/upload.txt)" = "synthetic file upload"\n'
                        # Interactive guest shell executes a script with its own
                        # exit status; the final control packet is authoritative,
                        # rather than text echoed by the terminal.
                        cmd = "sh -c " + shlex.quote(script) + "; exit $?\n"
                        page.evaluate("args => window.runGuest(...args)", [args.method, config, cmd])
                        page.wait_for_function("document.querySelector('pre').dataset.exit !== undefined || document.querySelector('pre').dataset.error !== undefined", timeout=120000)
                        result = page.locator("pre")
                        output = result.inner_text()
                        (args.out / f"{phase}.log").write_text(output)
                        if result.get_attribute("data-error"):
                            raise RuntimeError(result.get_attribute("data-error"))
                        assert result.get_attribute("data-exit") == "0", output
                        marker = "ALPINE_QUOTA_PASS" if args.quota_only else ("ALPINE_CACHE_PASS" if args.cache_only else f"ALPINE_STORAGE_{phase.upper()}_PASS")
                        assert marker in output, output
                        if args.posix_probe and not args.cache_only:
                            assert f"ALPINE_POSIX_{phase.upper()}_PASS" in output, output
                        print(f"PASS real Browser Alpine {phase}")
                        if phase == "write" and args.upload_volume:
                            page.evaluate("args => window.uploadVolume(...args)", [args.upload_volume, config[2]])
                            print("PASS Browser stopped-volume upload and duplicate rejection")
                        if phase == "read" and args.export_volume:
                            for gzip in (False, True):
                                with page.expect_download(timeout=90000) as download:
                                    page.evaluate("args => window.exportVolume(...args)", [args.export_volume, gzip])
                                archive = args.out / ("alpine-data.tar.gz" if gzip else "alpine-data.tar")
                                download.value.save_as(str(archive))
                                page.evaluate("window.releaseArchive()")
                                with tarfile.open(archive) as tar:
                                    members = {m.name.removeprefix("./"): m for m in tar.getmembers()}
                                    file = members["persist/file"]
                                    assert (file.uid, file.gid, file.mode) == (1234, 2345, 0o640)
                                    assert tar.extractfile(file).read() == b"podish-persistent-alpine\n"
                                    assert members["persist/renamed"].islnk()
                                    assert members["persist/sym"].issym() and members["persist/sym"].linkname == "file"
                                    assert "tmp/storage-transient" not in members
                                    if args.upload_volume:
                                        assert tar.extractfile(members["inbox/upload.txt"]).read() == b"synthetic file upload\n"
                                print(f"PASS Browser stopped-volume TAR {'gzip' if gzip else 'plain'} download + metadata")
                            layout = page.evaluate("id => window.readVolumeLayout(id)", args.export_volume)
                            db = args.out / "metadata.sqlite3"
                            db.write_bytes(bytes(layout["data"]))
                            with sqlite3.connect(f"file:{db}?mode=ro&immutable=1", uri=True) as conn:
                                assert conn.execute("SELECT v FROM meta WHERE k='schema_version'").fetchone() == ("4",)
                                inline = conn.execute("SELECT ino, data FROM inode_inline").fetchall()
                                assert b"podish-persistent-alpine\n" in [data for _, data in inline]
                                if args.upload_volume:
                                    assert b"synthetic file upload\n" in [data for _, data in inline]
                                assert all(f"{ino}.bin" not in layout["names"] for ino, _ in inline)
                            print("PASS Browser OPFS SQLite v4, inline payload rows and no duplicate external files")
                    finally:
                        try:
                            page.evaluate("window.endGuest?.()")
                        except Exception:
                            pass
                        page.close()
                        (args.out / f"{phase}-console.log").write_text("\n".join(logs))
                        with lock:
                            all_counts[phase] = dict(counts)
                            counts.clear()
                            (args.out / "image-http-requests.json").write_text(json.dumps(all_counts, indent=2))
                if args.cache_only:
                    cold = sum(n for path, n in all_counts["write"].items() if "/blobs/" in path)
                    warm = sum(n for path, n in all_counts["read"].items() if "/blobs/" in path)
                    assert cold > 0 and warm == 0, all_counts
                    print(f"PASS actual Alpine cold TAR requests={cold}, warm TAR requests={warm}")
                browser.close()
        finally:
            server.shutdown()
            thread.join()
    if args.quota_only:
        print("PASS Browser Alpine quota initial, grow, shrink across three workers")
    elif not args.cache_only:
        print("PASS two Browser workers, persistent per-device /data, isolated tmpfs and ro root")

if __name__ == "__main__":
    main()
