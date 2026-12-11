#!/usr/bin/env python3
"""Create the dedicated Pages project/domain if absent, without replacing DNS records."""
import argparse
import json
import os
import re
import urllib.error
import urllib.request

PROJECT = "andish"
DOMAIN = "andish.meokit.com"


def request(path, method="GET", data=None, *, allow_missing=False):
    account = os.environ.get("CLOUDFLARE_ACCOUNT_ID", "")
    token = os.environ.get("CLOUDFLARE_API_TOKEN", "")
    if not re.fullmatch(r"[0-9a-fA-F]{32}", account) or not token:
        raise SystemExit("Set CLOUDFLARE_ACCOUNT_ID and CLOUDFLARE_API_TOKEN")
    url = f"https://api.cloudflare.com/client/v4/accounts/{account}/pages/projects{path}"
    req = urllib.request.Request(url, data=json.dumps(data).encode() if data else None,
                                 method=method, headers={
                                     "Authorization": "Bearer " + token,
                                     "Content-Type": "application/json",
                                 })
    try:
        with urllib.request.urlopen(req, timeout=60) as result:
            answer = json.load(result)
    except urllib.error.HTTPError as error:
        if allow_missing and error.code == 404:
            return None
        raise SystemExit(f"Cloudflare Pages {method} {path}: HTTP {error.code}") from None
    if not answer.get("success"):
        raise SystemExit(f"Cloudflare Pages {method} {path} did not succeed")
    return answer["result"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project-only", action="store_true")
    args = parser.parse_args()
    project = request("/" + PROJECT, allow_missing=True)
    if project is None:
        project = request("", "POST", {"name": PROJECT, "production_branch": "main"})
        print(f"Created Pages project {PROJECT}")
    if project.get("production_branch") != "main":
        raise SystemExit("Existing andish project does not use production branch main; refusing to change it.")
    if args.project_only:
        return
    path = f"/{PROJECT}/domains"
    domain = request(f"{path}/{DOMAIN}", allow_missing=True)
    if domain is None:
        domain = request(path, "POST", {"name": DOMAIN})
        print(f"Attached {DOMAIN} to {PROJECT}")
    print(f"{DOMAIN}: {domain.get('status', 'unknown')}")
    print("If pending, verify the custom domain in Cloudflare and configure its CNAME to andish.pages.dev. "
          "Existing unrelated DNS records are not edited by this script.")


if __name__ == "__main__":
    main()
