#!/usr/bin/env python3
"""UI + real Wasm/SAB/Wayland smoke. Serve the synthetic fixture first (see docs)."""
import argparse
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
    expect(page.get_by_role("button", name="Start Android")).to_be_visible()
    assert page.evaluate("crossOriginIsolated")
    assert page.locator(".android-app").evaluate("(element) => getComputedStyle(element).backgroundColor") == "rgb(16, 22, 28)"
    assert not any("/_framework/" in url or "fonts.googleapis.com" in url for url in requests)

    def screenshot(name, top=True):
        if top:
            page.locator(".android-app").evaluate("(element) => element.scrollTop = 0")
        page.screenshot(path=str(args.out / name))

    def status(value, timeout=30000):
        try:
            expect(page.locator(".android-status")).to_have_text(value, timeout=timeout)
        except AssertionError:
            print("Session detail:", page.locator(".android-session-detail").all_text_contents(), flush=True)
            print("Diagnostics:", page.locator(".android-diagnostics pre").all_text_contents(), flush=True)
            raise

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

    def advanced():
        summary = page.get_by_text("Advanced settings", exact=True)
        if not page.get_by_label("Prepared image path").is_visible():
            summary.click()

    def stop():
        button("Settings").click()
        button("Stop Android").click()
        status("Stopped", 15000)
        print("PASS stop:", page.locator(".android-session-detail").inner_text(), flush=True)
        expect(page.get_by_label("Memory")).to_be_enabled()

    screenshot("welcome-desktop.png")
    advanced()
    page.get_by_label("Prepared image path").fill("https://not-allowed.example/image.json")
    expect(page.get_by_role("alert")).to_contain_text("same-origin")
    expect(button("Start Android")).to_be_disabled()
    page.get_by_label("Prepared image path").fill("/missing/image.json")
    page.get_by_label("Persistent data volume ID").fill("invalid/id")
    expect(page.get_by_role("alert")).to_contain_text("volume ID")
    page.get_by_label("Persistent data volume ID").fill("pocket-arcade")
    page.get_by_label("Data quota (bytes, 0 = unlimited)").fill("67108864")
    page.get_by_label("External storage mode").select_option("fuse")
    page.get_by_label("Screen orientation").select_option("portrait")
    page.get_by_label("Memory").select_option("2048")
    expect(page.get_by_label("Frame rate limit")).to_have_value("60")
    page.get_by_label("Frame rate limit").select_option("15")
    button("Start Android").click()
    status("Session failed", 120000)
    page.reload()
    advanced()
    expect(page.get_by_label("Prepared image path")).to_have_value("/missing/image.json")
    expect(page.get_by_label("Persistent data volume ID")).to_have_value("pocket-arcade")
    expect(page.get_by_label("Data quota (bytes, 0 = unlimited)")).to_have_value("67108864")
    expect(page.get_by_label("External storage mode")).to_have_value("fuse")
    expect(page.get_by_label("Screen orientation")).to_have_value("portrait")
    expect(page.get_by_label("Memory")).to_have_value("2048")
    expect(page.get_by_label("Frame rate limit")).to_have_value("15")
    print("PASS settings validation, missing-image failure and persistence", flush=True)

    # The synthetic display fixture needs a temporary root.
    page.get_by_label("Prepared image path").fill(args.image)
    page.get_by_label("Persistent data volume ID").fill("")
    page.get_by_label("External storage mode").select_option("guest")
    page.get_by_text("Advanced settings", exact=True).click()
    page.set_viewport_size({"width": 390, "height": 844})
    assert page.evaluate('document.querySelector(".android-app").scrollWidth <= 390')
    screenshot("welcome-mobile.png")
    button("Start Android").click()
    check_frame(540, 960)
    screenshot("portrait-frame.png")
    rect = page.locator("canvas").bounding_box()
    assert rect["x"] >= 16 and rect["x"] + rect["width"] <= 390 - 16
    button("Settings").click()
    screenshot("settings-mobile.png")
    button("Done").click()
    stop()
    page.set_viewport_size({"width": 1440, "height": 900})
    page.get_by_label("Screen orientation").select_option("landscape")
    page.get_by_label("Memory").select_option("1536")
    advanced()
    page.get_by_label("Frame rate limit").select_option("30")
    button("Start Android").click()
    check_frame(960, 540)
    screenshot("landscape-frame.png")
    stop()
    # Cancel during runtime preparation via the settings sheet.
    button("Start Android").click()
    button("Settings").click()
    cancel = button("Cancel launch")
    if cancel.is_visible():
        cancel.click()
        status("Cancelled")
    else:
        button("Stop Android").click()
        status("Stopped", 15000)
    print("PASS cancellation/stop and fresh worker after previous stop", flush=True)

    if args.exit_image:
        advanced()
        page.get_by_label("Prepared image path").fill(args.exit_image)
        button("Start Android").click()
        status("Session exited", 120000)
        expect(page.locator(".android-session-detail")).to_contain_text("code 0")
        print("PASS actual guest exit code", flush=True)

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
