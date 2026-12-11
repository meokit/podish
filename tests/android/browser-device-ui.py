#!/usr/bin/env python3
"""UI + real Wasm/SAB/Wayland smoke. Serve the synthetic fixture first (see docs)."""
import argparse
import json
from pathlib import Path
from playwright.sync_api import sync_playwright, expect

parser = argparse.ArgumentParser()
parser.add_argument("--url", default="http://127.0.0.1:8081")
parser.add_argument("--image", default="/probe/image.json")
parser.add_argument("--exit-image", default=None)
parser.add_argument("--out", required=True, type=Path)
parser.add_argument("--chrome", default=None, help="Optional installed Chromium/Chrome executable")
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=True)
base = args.url.rstrip("/")
device_url = base + "/?devices=android"
expected_pixels = [[233, 72, 67, 255], [86, 191, 134, 255], [43, 117, 219, 255]]

with sync_playwright() as p:
    browser = p.chromium.launch(headless=True, executable_path=args.chrome)
    context = browser.new_context(viewport={"width": 1440, "height": 900}, device_scale_factor=1)
    page = context.new_page()
    requests = []
    page.on("request", lambda request: requests.append(request.url))
    page.on("pageerror", lambda exc: print("PAGE ERROR:", exc, flush=True))
    page.on("console", lambda message: print(message.type, message.text[:800], flush=True)
            if message.type in ("error", "warn", "warning") or "first Wayland" in message.text else None)
    page.on("dialog", lambda dialog: dialog.accept())
    page.goto(device_url)
    expect(page.get_by_role("button", name="Create your first device")).to_be_visible()
    assert page.evaluate("crossOriginIsolated")
    assert page.locator(".android-app").evaluate("(element) => getComputedStyle(element).backgroundColor") == "rgb(16, 22, 28)"
    assert not any("/_framework/" in url or "fonts.googleapis.com" in url for url in requests)

    def screenshot(name, top=True):
        if top:
            page.locator(".android-app").evaluate("(element) => element.scrollTop = 0")
        page.screenshot(path=str(args.out / name))

    def status(value, timeout=30000):
        expect(page.locator(".android-status")).to_have_text(value, timeout=timeout)

    def button(name):
        return page.get_by_role("button", name=name, exact=True)

    def check_frame(width, height):
        status("First frame received", 120000)
        canvas = page.locator("canvas")
        result = canvas.evaluate("""c => ({
            width: c.width, height: c.height,
            pixels: [0.2,0.5,0.8].map(x => Array.from(c.getContext('2d').getImageData(
                Math.floor(c.width*x), Math.floor(c.height/2), 1, 1).data))
        })""")
        assert (result["width"], result["height"]) == (width, height), result
        assert result["pixels"] == expected_pixels, result
        print("PASS actual synthetic guest SHM frame", result, flush=True)

    def stop():
        button("Stop session").click()
        status("Stopped", 15000)
        print("PASS stop:", page.locator(".android-session-detail").inner_text(), flush=True)
        expect(page.get_by_label("Device name")).to_be_enabled()

    screenshot("empty-desktop.png")
    page.get_by_role("button", name="Create your first device").click()
    page.get_by_label("Device name").fill("Pocket Arcade")
    page.get_by_label("Prepared image path").fill("https://not-allowed.example/image.json")
    expect(page.get_by_role("alert")).to_contain_text("same-origin")
    expect(button("Save device")).to_be_disabled()
    page.get_by_label("Prepared image path").fill("/missing/image.json")
    page.get_by_label("Persistent data volume ID").fill("invalid/id")
    expect(page.get_by_role("alert")).to_contain_text("volume ID")
    page.get_by_label("Persistent data volume ID").fill("pocket-arcade")
    page.get_by_label("Data quota (bytes, 0 = unlimited)").fill("67108864")
    page.get_by_label("External storage mode").select_option("fuse")
    page.get_by_role("button", name="Portrait").click()
    button("2 GiB").click()
    page.get_by_text("Advanced preferences").click()
    button("15 fps").click()
    button("Save device").click()
    page.reload()
    expect(page.get_by_label("Device name")).to_have_value("Pocket Arcade")
    expect(page.get_by_label("Prepared image path")).to_have_value("/missing/image.json")
    expect(page.get_by_label("Persistent data volume ID")).to_have_value("pocket-arcade")
    expect(page.get_by_label("Data quota (bytes, 0 = unlimited)")).to_have_value("67108864")
    expect(page.get_by_label("External storage mode")).to_have_value("fuse")
    expect(page.get_by_role("button", name="Portrait")).to_have_attribute("aria-pressed", "true")
    expect(button("2 GiB")).to_have_attribute("aria-pressed", "true")
    page.get_by_text("Advanced preferences").click()
    expect(button("15 fps")).to_have_attribute("aria-pressed", "true")
    screenshot("profile-desktop.png")
    with page.expect_download() as download:
        button("Export JSON").click()
    exported = args.out / "exported-profile.json"
    download.value.save_as(exported)
    config = json.loads(exported.read_text())
    assert config["memoryMiB"] == 2048
    assert config["dataVolumeId"] == "pocket-arcade"
    assert config["dataQuotaBytes"] == 67108864
    assert config["externalStorage"] == "fuse"
    # The tiny legacy display fixture needs a temporary root; the real
    # separated-storage Android boot is covered by browser-separated-storage.py.
    page.get_by_label("Persistent data volume ID").fill("")
    page.get_by_label("External storage mode").select_option("guest")
    button("Save changes").click()
    print("PASS persistent profile settings, quota, mode, export and reload", flush=True)
    page.set_viewport_size({"width": 390, "height": 844})
    assert page.evaluate('document.querySelector(".android-app").scrollWidth <= 390')
    assert page.locator(".android-workspace").evaluate("(element) => getComputedStyle(element).display") == "block"
    screenshot("profile-mobile.png")
    page.get_by_label("Device name").scroll_into_view_if_needed()
    screenshot("settings-mobile.png", top=False)
    page.set_viewport_size({"width": 1440, "height": 900})
    button("Start device").click()
    expect(page.get_by_label("Device name")).to_be_disabled()
    status("Session failed", 120000)
    button("Diagnostics").click()
    screenshot("failure-desktop.png")
    expect(page.get_by_label("Device name")).to_be_enabled()
    print("PASS create, validate, save, reload, export, responsive layout and real missing-image failure", flush=True)

    page.get_by_label("Prepared image path").fill(args.image)
    button("Save changes").click()
    button("Start device").click()
    check_frame(540, 960)
    screenshot("portrait-frame.png")
    stop()
    page.get_by_role("button", name="Landscape").click()
    button("1.5 GiB").click()
    button("30 fps").click()
    button("Save changes").click()
    button("Start device").click()
    check_frame(960, 540)
    screenshot("landscape-frame.png")
    stop()
    button("Start device").click()
    button("Cancel launch").click(timeout=10000)
    status("Cancelled")
    print("PASS cancel preparation and fresh worker after previous stop", flush=True)

    if args.exit_image:
        page.get_by_label("Prepared image path").fill(args.exit_image)
        button("Save changes").click()
        button("Start device").click()
        status("Session exited", 120000)
        expect(page.locator(".android-session-detail")).to_contain_text("code 0")
        print("PASS actual guest exit code", flush=True)

    # Import the exported file as a new profile (no execution on import).
    page.locator('input[type="file"]').set_input_files(str(exported))
    expect(page.get_by_label("Prepared image path")).to_have_value("/missing/image.json")
    button("Save device").click()
    expect(page.locator(".android-device-list button")).to_have_count(2)
    button("Remove").click()
    expect(page.locator(".android-device-list button")).to_have_count(1)
    print("PASS import and remove profile", flush=True)
    page.close()

    # The unchanged legacy Android software entry must present the same actual pixels.
    legacy = context.new_page()
    legacy.goto(base + "/?android=" + args.image)
    legacy.wait_for_function("""() => {
        const c = document.querySelector('canvas[aria-label="Android desktop"]');
        if (!c) return false;
        const g = c.getContext('2d');
        return g && c.width === 960 && c.height === 540 && g.getImageData(100,270,1,1).data[0] === 233;
    }""", timeout=120000)
    legacy.screenshot(path=str(args.out / "legacy-frame.png"))
    print("PASS legacy Android software entry", flush=True)
    browser.close()
