#!/usr/bin/env python3
"""Observe a real prepared Android image. Frame delivery != Android boot completion."""
import argparse
from pathlib import Path
import time
from playwright.sync_api import sync_playwright, expect

parser = argparse.ArgumentParser()
parser.add_argument("--url", required=True)
parser.add_argument("--image", required=True, help="Trusted same-origin prepared Android image.json")
parser.add_argument("--out", type=Path, required=True)
parser.add_argument("--chrome")
parser.add_argument("--timeout", type=int, default=720)
parser.add_argument("--after-frame", type=int, default=300)
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=True)

with sync_playwright() as p:
    browser = p.chromium.launch(headless=True, executable_path=args.chrome)
    page = browser.new_page(viewport={"width": 1440, "height": 900}, device_scale_factor=1)
    page.on("console", lambda message: print("CONSOLE", message.type, message.text, flush=True))
    page.on("pageerror", lambda exc: print("PAGE ERROR", exc, flush=True))
    page.on("dialog", lambda dialog: dialog.accept())
    page.goto(args.url.rstrip("/") + "/?devices=android")
    page.get_by_role("button", name="Create your first device").click()
    page.get_by_label("Device name").fill("Android 13 software boot")
    page.get_by_label("Prepared image path").fill(args.image)
    page.get_by_role("button", name="Save device").click()
    page.get_by_role("button", name="Start device").click()
    start = time.monotonic()
    first = None
    previous = None
    last_capture = -30
    while True:
        elapsed = int(time.monotonic() - start)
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
    print(f"RESULT first_frame_seconds={first} final_status={status}", flush=True)
    if status in ("First frame received", "Session started · waiting for display"):
        page.get_by_role("button", name="Stop session").click()
        expect(page.locator(".android-status")).to_have_text("Stopped", timeout=15000)
        print("STOP", page.locator(".android-session-detail").inner_text(), flush=True)
    elif status in ("Preparing runtime", "Loading image"):
        page.get_by_role("button", name="Cancel launch").click()
    browser.close()
