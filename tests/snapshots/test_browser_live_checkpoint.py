#!/usr/bin/env python3
"""Save a real Linux guest and restore it through a fresh Chromium Worker."""
import argparse
import functools
import http.server
import json
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import threading
import time

from playwright.sync_api import sync_playwright

from test_browser_snapshot_storage import REPO, TestHandler
from test_live_checkpoint import build_guest


def prepare_site(site, wwwroot, cli, scratch):
    site.mkdir()
    for entry in wwwroot.iterdir():
        (site / entry.name).symlink_to(entry.resolve())
    harness = site / "checkpoint-test"
    harness.mkdir()
    sources = REPO / "Podish.Browser/frontend"
    (harness / "src").symlink_to(sources / "src")
    (harness / "public").symlink_to(sources / "public")
    (harness / "index.html").write_text("<!doctype html><title>Browser snapshot test</title>")

    guest = build_guest(scratch, "aarch64")
    archive = scratch / "rootfs.tar"
    with tarfile.open(archive, "w") as tar:
        for entry in ("dev", "proc", "sys", "etc", "tmp", "run"):
            node = tarfile.TarInfo(entry)
            node.type, node.mode = tarfile.DIRTYPE, 0o755
            tar.addfile(node)
        tar.add(guest, arcname="probe")
    store = scratch / "store"
    subprocess.run([*cli, "--root", str(store), "import", str(archive),
                    "localhost/browser-checkpoint-probe:latest"], check=True, timeout=30)
    image, = store.rglob("image.json")
    prepared = harness / "fixture"
    shutil.copytree(image.parent, prepared)
    manifest = json.loads((prepared / "image.json").read_text())
    manifest["Architecture"] = "arm64"
    (prepared / "image.json").write_text(json.dumps(manifest))


LAUNCH = """async ({snapshotId}) => {
    const {createPodishWorkerClient} = await import('/checkpoint-test/src/worker-client.js');
    const {parseExitPacket} = await import('/checkpoint-test/src/exit-notice.js');
    const client = createPodishWorkerClient();
    window.snapshotClient = client;
    window.snapshotExit = null;
    client.onControl(payload => { const exit = parseExitPacket(payload); if (exit) snapshotExit = exit; });
    const image = new URL('/checkpoint-test/fixture/image.json', location.href).href;
    const {containerId} = await client.startSnapshotLinux(image, '/probe', ['B'], snapshotId);
    client.startRunLoop();
    await client.waitSnapshotReady();
    return containerId;
}"""


def restore(page, snapshot_id):
    with page.expect_console_message(predicate=lambda message: "guest resumed" in message.text, timeout=60000):
        page.evaluate(LAUNCH, {"snapshotId": snapshot_id})
    page.wait_for_function("window.snapshotExit !== null", timeout=20000)
    assert page.evaluate("snapshotExit.code") == 42
    page.evaluate("snapshotClient.terminate()")


def exercise(browser, origin, archive):
    context = browser.new_context(accept_downloads=True)
    page = context.new_page()
    started = time.monotonic()
    queue_drift = []

    def log_console(message):
        if "Ready-queue token state drift" in message.text:
            queue_drift.append(message.text)
        print(f"{time.monotonic() - started:.3f}s {message.type}: {message.text[:2500]}", flush=True)

    page.on("pageerror", lambda error: print(f"PAGE ERROR: {error}", flush=True))
    page.on("console", log_console)
    try:
        url = origin + "/checkpoint-test/?rawwasm=1"
        page.goto(url)
        assert page.evaluate("crossOriginIsolated")
        with page.expect_console_message(predicate=lambda message: "BROWSER_CHECKPOINT_READY" in message.text,
                                         timeout=60000):
            container_id = page.evaluate(LAUNCH, {"snapshotId": None})
        print(f"{time.monotonic() - started:.3f}s requesting capture", flush=True)
        snapshot = page.evaluate("""id => snapshotClient.saveSnapshot(id, 'browser-linux-guest', 'Linux guest')""",
                                 container_id)
        page.wait_for_function("window.snapshotExit !== null", timeout=20000)
        assert page.evaluate("snapshotExit.code") == 75
        page.evaluate("snapshotClient.terminate()")
        page.reload()
        entries = page.evaluate("import('/snapshot-library.mjs').then(module => module.listSnapshots())")
        assert [entry["snapshotId"] for entry in entries] == [snapshot["snapshotId"]]
        restore(page, snapshot["snapshotId"])
        print(f"PASS Browser AArch64 process graph restored ({snapshot['state']['byteLength']} snapshot bytes)", flush=True)
        page.evaluate("""async id => {
            const library = await import('/snapshot-library.mjs');
            const {file, name} = await library.exportSnapshot(id);
            const link = document.createElement('a');
            link.href = URL.createObjectURL(file);
            link.download = name;
            link.textContent = 'Download checkpoint';
            document.body.append(link);
        }""", snapshot["snapshotId"])
        with page.expect_download() as pending:
            page.get_by_role("link", name="Download checkpoint").click()
        pending.value.save_as(archive)
    finally:
        context.close()

    clean = browser.new_context()
    try:
        page = clean.new_page()
        page.on("console", log_console)
        page.goto(url)
        page.locator("body").evaluate("body => body.append(Object.assign(document.createElement('input'), {type: 'file'}))")
        page.locator('input[type="file"]').set_input_files(archive)
        imported = page.evaluate("""async () => {
            const library = await import('/snapshot-library.mjs');
            if ((await library.listSnapshots()).length) throw new Error('Expected an empty snapshot library');
            return await library.importSnapshot(document.querySelector('input').files[0]);
        }""")
        assert imported["state"] == snapshot["state"]
        restore(page, imported["snapshotId"])
        assert not queue_drift, queue_drift
        print("PASS downloaded guest snapshot imported into a clean Chromium context and restored", flush=True)
    finally:
        clean.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--wwwroot", required=True, type=Path)
    parser.add_argument("--podish-cli", required=True, type=Path, help="Native CLI for preparing the fixture image")
    parser.add_argument("--chrome", help="Chromium executable (defaults to Playwright Chromium)")
    args = parser.parse_args()
    program = args.podish_cli.resolve(strict=True)
    cli = ["dotnet", str(program)] if program.suffix == ".dll" else [str(program)]
    with tempfile.TemporaryDirectory(prefix="podish-browser-checkpoint-") as tmp:
        scratch = Path(tmp)
        site = scratch / "site"
        prepare_site(site, args.wwwroot.resolve(strict=True), cli, scratch)
        handler = functools.partial(TestHandler, directory=str(site))
        with http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                with sync_playwright() as playwright:
                    browser = playwright.chromium.launch(headless=True, executable_path=args.chrome)
                    try:
                        exercise(browser, f"http://127.0.0.1:{server.server_port}", scratch / "guest.podish-snapshot")
                    finally:
                        browser.close()
            finally:
                server.shutdown()
                thread.join()


if __name__ == "__main__":
    main()
