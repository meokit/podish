#!/usr/bin/env python3
"""Exercise the welcome page, mobile layout, SAB UI transport, and real OPFS reset.

Serve the Vite frontend or built assets with COOP/COEP. The synthetic worker
only replaces the emulator runtime; the UI, input ring and storage worker are real.
"""
import argparse
from pathlib import Path
from playwright.sync_api import sync_playwright, expect

parser = argparse.ArgumentParser()
parser.add_argument("--url", default="http://127.0.0.1:5174")
parser.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
parser.add_argument("--out", type=Path, required=True)
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=True)

WORKER = """
import {attachQueue, EVENT_CONTROL, EVENT_NAVIGATION} from '/sab-ring.mjs';
let input, config;
onmessage = ({data}) => {
    if (data.type === 'init-sab') {
        input = attachQueue(data.inputBuffer, data.inputCapacity);
        postMessage({type: 'ready'});
    }
    if (data.type === 'invoke') {
        config = JSON.parse(data.args[1]);
        console.info("UI host navigation:" + config.browserHostNavigation);
        postMessage({type: 'response', id: data.id, ok: true,
            result: JSON.stringify({ok: true, containerId: 'ui-test'})});
    }
    if (data.type === 'run-session') {
        const [width, height] = config.orientation === 'portrait' ? [540,960] : [960,540];
        const pixels = new Uint8ClampedArray(width * height * 4);
        for (let i = 0; i < pixels.length; i += 4) pixels.set([57, 100, 88, 255], i);
        postMessage({type:'desktop-frame', width, height, pixels}, [pixels.buffer]);
        setInterval(() => {
            for (let packet; (packet = input.tryReadPacket());) {
                if (packet.eventType === EVENT_NAVIGATION)
                    console.info('UI navigation:' + new DataView(packet.payload.buffer,
                        packet.payload.byteOffset, packet.payload.byteLength).getUint16(0,true));
                if (packet.eventType === EVENT_CONTROL && packet.payload[0] === 1)
                    postMessage({type:'terminal', terminal:{code:0, storageStatus:config.dataVolumeId ? 1 : 0, storageMessage:''}});
            }
        }, 10);
    }
};
"""

with sync_playwright() as p:
    browser = p.chromium.launch(executable_path=args.chrome, headless=True)
    context = browser.new_context(viewport={"width": 390, "height": 844}, is_mobile=True, has_touch=True)
    page = context.new_page()
    errors, keys, host_navigation = [], [], []
    page.on("pageerror", lambda error: errors.append(str(error)))
    page.on("console", lambda message: keys.append(int(message.text.split(":")[1]))
            if message.text.startswith("UI navigation:") else None)
    page.on("console", lambda message: host_navigation.append(message.text.split(":")[1])
            if message.text.startswith("UI host navigation:") else None)
    context.route("**/podish-worker.mjs*", lambda route: route.fulfill(
        content_type="text/javascript", body=WORKER,
        headers={"Cross-Origin-Embedder-Policy": "require-corp", "Cross-Origin-Opener-Policy": "same-origin"}))
    page.goto(args.url.rstrip("/") + "/?devices=android&imageCache=off")
    start = page.get_by_role("button", name="Start Android", exact=True)
    expect(start).to_be_enabled()
    assert page.evaluate("crossOriginIsolated")
    expect(page.get_by_role("heading", name="Welcome to Podish")).to_be_visible()
    assert not page.get_by_label("Prepared image path").is_visible()
    expect(page.get_by_label("Screen orientation")).to_have_value("portrait")
    page.get_by_label("Screen orientation").select_option("portrait")
    page.get_by_label("Memory").select_option("2048")
    page.screenshot(path=str(args.out / "welcome-mobile.png"))
    start.click()
    expect(page.locator(".android-status")).to_have_text("First frame received")
    expect(page.get_by_role("heading", name="Welcome to Podish")).to_have_count(0)
    canvas = page.locator("canvas")
    box = canvas.bounding_box()
    nav = page.locator(".android-nav").bounding_box()
    assert box["x"] >= 16 and box["x"] + box["width"] <= 390 - 16
    assert box["y"] >= 12 and box["y"] + box["height"] <= nav["y"]
    assert nav["y"] + nav["height"] <= 844 - 12
    assert abs(box["width"] / box["height"] - 540 / 960) < .003
    page.screenshot(path=str(args.out / "running-mobile.png"))
    for label in ("Back", "Home", "Recent apps"):
        page.get_by_role("button", name=label, exact=True).tap()
    page.wait_for_timeout(300)
    assert keys == [158, 172, 580], keys
    assert host_navigation == ["true"], host_navigation

    # Rotate the host without changing Android's requested dimensions.
    page.set_viewport_size({"width": 844, "height": 390})
    box = canvas.bounding_box()
    assert abs(box["width"] / box["height"] - 540 / 960) < .003
    assert box["x"] >= 16
    page.screenshot(path=str(args.out / "running-landscape-host.png"))
    page.set_viewport_size({"width": 390, "height": 844})
    page.get_by_role("button", name="Settings", exact=True).click()
    dialog = page.get_by_role("dialog", name="Emulator settings")
    expect(dialog).to_be_visible()
    expect(dialog.get_by_label("Memory")).to_be_enabled()
    page.screenshot(path=str(args.out / "settings-mobile.png"))
    dialog.get_by_role("button", name="Done").click()
    expect(canvas).to_be_visible()
    # Apply a new preference in the running settings; restart only after
    # the simulated worker reports its storage close completed.
    page.get_by_role("button", name="Settings", exact=True).click()
    dialog.get_by_label("Memory").select_option("1536")
    dialog.get_by_role("button", name="Apply & restart").click()
    expect(page.locator(".android-status")).to_have_text("First frame received")
    page.get_by_role("button", name="Settings", exact=True).click()
    expect(dialog.get_by_label("Memory")).to_have_value("1536")
    dialog.get_by_role("button", name="Done").click()

    # Real OPFS directories: seed two volumes, make sure cancelling does nothing,
    # and reset the selected one only after stopping the guest.
    volume = page.evaluate("""async () => {
        const profile = JSON.parse(localStorage.getItem('podish.android.preferences.v1'));
        const parent = await (await navigator.storage.getDirectory()).getDirectoryHandle('podish-data-volumes-v1', {create:true});
        for (const id of [profile.dataVolumeId, 'do-not-reset']) {
            const dir = await parent.getDirectoryHandle(id, {create:true});
            const file = await dir.getFileHandle('metadata.sqlite3', {create:true});
            const writer = await file.createWritable();
            await writer.write('test data'); await writer.close();
        }
        return profile.dataVolumeId;
    }""")
    page.get_by_role("button", name="Settings", exact=True).click()
    page.once("dialog", lambda prompt: prompt.dismiss())
    dialog.get_by_role("button", name="Reset Android data").click()
    expect(dialog).to_be_visible()
    page.once("dialog", lambda prompt: prompt.accept())
    dialog.get_by_role("button", name="Reset Android data").click()
    expect(page.get_by_text("Android data reset. The next launch will start fresh.")).to_be_visible()
    assert page.evaluate("""async id => {
        const parent = await (await navigator.storage.getDirectory()).getDirectoryHandle('podish-data-volumes-v1');
        const selected = await parent.getDirectoryHandle(id);
        const other = await parent.getDirectoryHandle('do-not-reset');
        const names = []; for await (const name of selected.keys()) names.push(name);
        return names.length === 1 && names[0] === 'lease.lock' &&
            (await (await other.getFileHandle('metadata.sqlite3')).getFile()).size === 9;
    }""", volume)

    # A stopped emulator in another tab has no right to erase a leased volume.
    page.evaluate("""async id => {
        const worker = new Worker(URL.createObjectURL(new Blob([
            'onmessage=async ({data})=>{const root=await navigator.storage.getDirectory();' +
            'const dir=await (await root.getDirectoryHandle("podish-data-volumes-v1")).getDirectoryHandle(data);' +
            'const f=await dir.getFileHandle("lease.lock"); self.lease=await f.createSyncAccessHandle();postMessage("locked");}'
        ], {type:"text/javascript"})));
        window.holder = worker;
        await new Promise(resolve => {worker.onmessage=resolve;worker.postMessage(id)});
    }""", volume)
    page.once("dialog", lambda prompt: prompt.accept())
    page.get_by_role("button", name="Reset Android data").click()
    expect(page.get_by_text("Data reset failed:", exact=False)).to_contain_text("in use by another session")
    page.evaluate("window.holder.terminate()")
    # An unsupported historical flat-file volume must not produce a false
    # reset success or delete data using a different lock protocol.
    page.evaluate("""async () => {
        const parent = await (await navigator.storage.getDirectory()).getDirectoryHandle('podish-data-volumes-v1');
        await parent.getFileHandle('legacy-reset-test.volume', {create:true});
    }""")
    page.get_by_text("Advanced settings", exact=True).click()
    page.get_by_label("Persistent data volume ID").fill("legacy-reset-test")
    page.once("dialog", lambda prompt: prompt.accept())
    page.get_by_role("button", name="Reset Android data").click()
    expect(page.get_by_text("Data reset failed:", exact=False)).to_contain_text("Unsupported old data volume layout")
    page.reload()
    expect(page.get_by_label("Memory")).to_have_value("1536")
    expect(page.get_by_label("Screen orientation")).to_have_value("portrait")
    page.set_viewport_size({"width": 1280, "height": 800})
    page.screenshot(path=str(args.out / "welcome-desktop.png"))
    page.get_by_text("Advanced settings", exact=True).click()
    guest_nav = page.get_by_label("Show Android's own navigation bar")
    expect(guest_nav).not_to_be_checked()
    guest_nav.check()
    start.click()
    expect(page.locator(".android-status")).to_have_text("First frame received")
    assert host_navigation[-1] == "false", host_navigation
    page.get_by_role("button", name="Settings", exact=True).click()
    dialog.get_by_role("button", name="Stop Android").click()
    expect(page.locator(".android-status")).to_have_text("Stopped")
    assert not errors, errors
    print("PASS: welcome, persistence, mobile safe margins/rotation, three SAB keys, settings, stop and leased OPFS reset")
    browser.close()
