#!/usr/bin/env python3
"""Verify both product settings paths; intercept public key discovery, never enroll."""
import argparse
import functools
import json
from http.server import ThreadingHTTPServer
from pathlib import Path
import sys
from threading import Thread

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from serve_browserwasm import CoopCoepHandler


class Handler(CoopCoepHandler):
    def log_message(self, *_args):
        pass

    def do_GET(self):
        try:
            super().do_GET()
        except (BrokenPipeError, ConnectionResetError):
            pass


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    parser.add_argument("--chromium", type=Path)
    args = parser.parse_args()
    handler = functools.partial(Handler, directory=str(args.wwwroot.resolve()))
    evidence = {}
    with ThreadingHTTPServer(("127.0.0.1", 0), handler) as server, sync_playwright() as p:
        Thread(target=server.serve_forever, daemon=True).start()
        browser = p.chromium.launch(executable_path=args.chromium)
        for label, query in [("linux", "?network=tailscale"), ("android", "?devices=android")]:
            context = browser.new_context()
            requests = []

            def refuse_control(route):
                # No request reaches the official service, during a Release smoke test.
                requests.append(route.request.url)
                route.fulfill(status=503, headers={"Access-Control-Allow-Origin": "*"}, body="test refusal")

            context.route("https://controlplane.tailscale.com/**", refuse_control)
            page = context.new_page()
            page.goto(f"http://127.0.0.1:{server.server_address[1]}/{query}")
            sign_in = page.get_by_role("button", name="Sign in with Tailscale")
            sign_in.wait_for(timeout=120000)
            assert page.evaluate("crossOriginIsolated")
            if label == "linux":
                assert page.get_by_role("dialog", name="Terminal settings").is_visible()
                start = page.get_by_role("button", name="Start guest without Tailscale")
            else:
                start = page.get_by_role("button", name="Start Android")
            sign_in.click(timeout=120000)
            failure = "Could not start or complete Tailscale authorization."
            page.get_by_text(failure, exact=True).wait_for(timeout=120000)
            assert start.is_disabled(), "Failed login silently enabled guest start"
            assert requests == ["https://controlplane.tailscale.com/key?v=131"]
            page.get_by_role("button", name="Sign in again").click()
            page.get_by_text(failure, exact=True).wait_for(timeout=120000)
            assert requests == ["https://controlplane.tailscale.com/key?v=131"] * 2
            page.get_by_role("button", name="Dismiss").click()
            assert start.is_enabled(), "Explicit offline fallback not available after dismissal"
            evidence[label] = {"loginButton": True, "controlKeyRequestsIntercepted": len(requests),
                               "failedLoginBlocksStart": True, "explicitOfflineDismiss": True}
            context.close()
        browser.close()
    print(json.dumps(evidence, indent=2))


if __name__ == "__main__":
    main()
