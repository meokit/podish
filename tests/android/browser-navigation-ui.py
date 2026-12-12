#!/usr/bin/env python3
"""Verify the three HTML navigation keys reach real guest evdev records."""
import argparse
from playwright.sync_api import sync_playwright, expect

parser = argparse.ArgumentParser()
parser.add_argument("--url", default="http://127.0.0.1:8081")
parser.add_argument("--image", default="/navigation/image.json")
parser.add_argument("--chrome", default="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
args = parser.parse_args()

with sync_playwright() as p:
    browser = p.chromium.launch(executable_path=args.chrome, headless=True)
    page = browser.new_page(viewport={"width": 390, "height": 844}, is_mobile=True, has_touch=True)
    page.on("pageerror", lambda error: print("PAGE ERROR:", error, flush=True))
    page.goto(args.url.rstrip("/") + "/?devices=android")
    page.get_by_text("Advanced settings", exact=True).click()
    page.get_by_label("Prepared image path").fill(args.image)
    page.get_by_label("Persistent data volume ID").fill("")
    page.get_by_role("button", name="Start Android", exact=True).click()
    expect(page.locator(".android-status")).to_have_text("First frame received", timeout=120000)
    for label in ("Back", "Home", "Recent apps"):
        page.get_by_role("button", name=label, exact=True).tap()
    expect(page.locator(".android-status")).to_have_text("Session exited", timeout=30000)
    expect(page.locator(".android-session-detail")).to_contain_text("code 0")
    print("PASS: all three navigation actions reached the real guest evdev device", flush=True)
    browser.close()
