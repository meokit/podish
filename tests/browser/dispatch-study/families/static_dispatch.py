"""Produce a local test publish with a static interpreter loop in the native module."""

import argparse
import base64
import gzip
import hashlib
import json
import shutil
import subprocess
from pathlib import Path
import brotli
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[4] / "Podish.Browser/scripts"))
from guarded_dispatch import rewrite


def digest(content):
    return b"sha256-" + base64.b64encode(hashlib.sha256(content).digest())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path)
    parser.add_argument("symbols", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument("--width", type=int, default=256)
    parser.add_argument(
        "--branches", action="store_true", help="Anchor the window at the general branch handlers"
    )
    parser.add_argument(
        "--hist", type=Path, help="Restrict to slots observed at least 30 times in a matching histogram"
    )
    parser.add_argument(
        "--pairs", type=Path, help="Nested histogram of next slot counts for guarded direct edges"
    )
    args = parser.parse_args()
    if not 1 <= args.width <= 4096 or args.out.exists() or args.site.resolve() in args.out.resolve().parents:
        parser.error("Expected width 1..4096 and a fresh output outside the source site")
    source = args.site / "wwwroot/_framework"
    (wasm,) = source.glob("dotnet.native.*.wasm")
    js = source / "dotnet.js"
    data, index = rewrite(
        wasm,
        args.symbols,
        args.width,
        branches=args.branches,
        pairs=json.loads(args.pairs.read_text()) if args.pairs else None,
        counts=json.loads(args.hist.read_text()) if args.hist else None,
    )
    old = digest(wasm.read_bytes())
    if old not in js.read_bytes():
        raise ValueError("Unmatched native hash")
    shutil.copytree(args.site, args.out / "site")
    for file, body in [(wasm, data), (js, js.read_bytes().replace(old, digest(data)))]:
        dest = args.out / "site/wwwroot/_framework" / file.name
        dest.write_bytes(body)
        # The Android harness requests compressed assets by name.
        Path(str(dest) + ".br").write_bytes(brotli.compress(body, quality=5))
        Path(str(dest) + ".gz").write_bytes(gzip.compress(body, compresslevel=6, mtime=0))
    (args.out / "native.symbols").write_text(
        args.symbols.read_text().rstrip() + f"\n{index}:StaticHandlerDispatch\n"
    )
    subprocess.run(
        [
            "node",
            "-e",
            'new WebAssembly.Module(require("fs").readFileSync(process.argv[1]))',
            args.out / "site/wwwroot/_framework" / wasm.name,
        ],
        check=True,
    )


if __name__ == "__main__":
    main()
