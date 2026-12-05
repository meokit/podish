#!/usr/bin/env python3
"""Load a synthetic ARM64 shell tar in the real legacy Browser worker."""
import argparse
from pathlib import Path
from playwright.sync_api import sync_playwright, expect

parser = argparse.ArgumentParser()
parser.add_argument("--url", required=True)
parser.add_argument("--tar", type=Path, required=True)
parser.add_argument("--out", type=Path, required=True)
parser.add_argument("--chrome")
parser.add_argument("--timeout", type=int, default=15)
parser.add_argument("--expected", default="PASS blocking I/O probe", help="Required guest success text")
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=True)

with sync_playwright() as p:
    browser = p.chromium.launch(headless=True, executable_path=args.chrome)
    page = browser.new_page(viewport={"width": 1440, "height": 900})
    page.on("console", lambda message: print(message.type, message.text, flush=True))
    page.on("pageerror", lambda exc: print("PAGE ERROR", exc, flush=True))
    page.goto(args.url.rstrip("/") + "/?import=1")
    expect(page.get_by_text("Choose a custom Linux rootfs")).to_be_visible(timeout=120000)
    page.locator('input[type="file"]').set_input_files(str(args.tar))
    page.get_by_role("button", name="Start from Rootfs").click()
    try:
        expect(page.locator(".xterm-rows")).to_contain_text(args.expected, timeout=args.timeout * 1000)
        expect(page.locator(".xterm-rows")).to_contain_text("[process exited: 0]", timeout=args.timeout * 1000)
    finally:
        output = page.locator(".xterm-rows").inner_text()
        print(output, flush=True)
        (args.out / "terminal.txt").write_text(output)
        page.screenshot(path=str(args.out / "terminal.png"))
        browser.close()
