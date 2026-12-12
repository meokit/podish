#!/usr/bin/env python3
"""Exercise snapshot files with real Chromium OPFS and independent workers."""
import argparse
import functools
import http.server
from pathlib import Path
import sys
import tempfile
import threading

from playwright.sync_api import sync_playwright

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "scripts"))
from serve_browserwasm import CoopCoepHandler


class TestHandler(CoopCoepHandler):
    def log_message(self, format, *args):
        pass


INSTALL_FIXTURE = """() => {
    window.makeSnapshotWriter = () => {
        const source = `
            import {createSnapshot, commitSnapshot} from '${location.origin}/podish-snapshots.mjs';
            import {dataVolumeImports} from '${location.origin}/podish-data-volume.mjs';
            self.onmessage = async ({data: {metadata, commit}}) => {
                try {
                    const staging = await createSnapshot(metadata);
                    const heap = new Uint8Array(new SharedArrayBuffer(1024 * 1024 + 257));
                    for (let i = 0; i < heap.length; i++) heap[i] = (i * 47 + 19) % 251;
                    const io = dataVolumeImports(() => heap);
                    if (io.dataVolumeWrite(staging.token, 0, 0, heap.length) !== heap.length)
                        throw new Error('Short snapshot staging write');
                    self.postMessage(commit ? await commitSnapshot(staging.snapshotId, staging.token) : staging.snapshotId);
                } catch (error) { self.postMessage({error: String(error)}); }
            };
        `;
        const url = URL.createObjectURL(new Blob([source], {type: 'text/javascript'}));
        const worker = new Worker(url, {type: 'module'});
        URL.revokeObjectURL(url);
        return worker;
    };
    window.writeCheckpoint = (worker, args) => new Promise((resolve, reject) => {
        worker.addEventListener('message', ({data}) => data?.error ? reject(new Error(data.error)) : resolve(data), {once: true});
        worker.addEventListener('error', reject, {once: true});
        worker.postMessage(args);
    });
}"""


def exercise(browser, origin, destination):
    source = browser.new_context(accept_downloads=True)
    page = source.new_page()
    page.goto(origin)
    page.evaluate(INSTALL_FIXTURE)
    capture = page.evaluate("""async () => {
        const metadata = {name: 'OPFS fixture', requestId: 'source-capture', architecture: 'aarch64',
            imageDigest: 'image-a', indexDigest: 'index-b', mountFingerprint: 'overlay-c',
            deviceAbi: 'test-v1', displayBackend: 'none', dataMode: 'temporary'};
        const library = await import('/snapshot-library.mjs');
        const interrupted = makeSnapshotWriter();
        const uncommittedId = await writeCheckpoint(interrupted, {metadata, commit: false});
        interrupted.terminate();
        if ((await library.listSnapshots()).length) throw new Error('Uncommitted snapshot is visible');
        const writer = makeSnapshotWriter();
        const committed = await writeCheckpoint(writer, {metadata, commit: true});
        writer.terminate();
        return {uncommittedId, committed};
    }""")
    assert capture["committed"]["state"]["byteLength"] == 1024 * 1024 + 257
    page.reload()
    manifest = page.evaluate("""async () => {
        const library = await import('/snapshot-library.mjs');
        const [entry, unexpected] = await library.listSnapshots();
        if (unexpected) throw new Error('Unexpected snapshot in library');
        const {file, name} = await library.exportSnapshot(entry.snapshotId);
        const link = document.createElement('a');
        link.href = URL.createObjectURL(file);
        link.download = name;
        link.textContent = 'Download snapshot';
        document.body.append(link);
        return entry;
    }""")
    assert manifest["snapshotId"] == capture["committed"]["snapshotId"]
    with page.expect_download() as pending:
        page.get_by_role("link", name="Download snapshot").click()
    pending.value.save_as(destination)
    source.close()

    fresh = browser.new_context()
    page = fresh.new_page()
    page.goto(origin)
    page.locator("body").evaluate("""body => {
        const input = document.createElement('input');
        input.type = 'file';
        body.append(input);
    }""")
    page.locator('input[type="file"]').set_input_files(destination)
    result = page.evaluate("""async () => {
        const library = await import('/snapshot-library.mjs');
        if ((await library.listSnapshots()).length) throw new Error('Source and destination share storage');
        const file = document.querySelector('input').files[0];
        try {
            await library.importSnapshot(file, {imageDigest: 'wrong'});
            throw new Error('Imported a mismatched snapshot');
        } catch (error) {
            if (error.code !== 'INCOMPATIBLE_IMAGE') throw error;
        }
        const imported = await library.importSnapshot(file, {imageDigest: 'image-a'});
        const entries = await library.listSnapshots();
        if (entries.length !== 1) throw new Error('Unexpected number of imports');
        await library.deleteSnapshot(imported.snapshotId);
        if ((await library.listSnapshots()).length) throw new Error('Deleted snapshot is visible');
        return imported;
    }""")
    fresh.close()
    assert result["snapshotId"] != manifest["snapshotId"]
    assert result["state"] == manifest["state"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--chrome", help="Chromium executable (defaults to Playwright Chromium)")
    args = parser.parse_args()
    static = REPO / "Podish.Browser/frontend/public"
    handler = functools.partial(TestHandler, directory=str(static))
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler) as server, tempfile.TemporaryDirectory() as tmp:
        server_thread = threading.Thread(target=server.serve_forever, daemon=True)
        server_thread.start()
        try:
            origin = f"http://127.0.0.1:{server.server_port}"
            with sync_playwright() as playwright:
                browser = playwright.chromium.launch(headless=True, executable_path=args.chrome)
                try:
                    exercise(browser, origin, Path(tmp) / "download.podish-snapshot")
                finally:
                    browser.close()
        finally:
            server.shutdown()
            server_thread.join()
    print("PASS Chromium OPFS interrupted write, reload, download, fresh-profile import, and delete")


if __name__ == "__main__":
    main()
