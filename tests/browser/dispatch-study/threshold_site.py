"""Create a local Android test site with a different embedded JIT threshold and slot count."""

import argparse
import base64
import gzip
import hashlib
from pathlib import Path
import re
import shutil

import brotli


def digest(content):
    return b"sha256-" + base64.b64encode(hashlib.sha256(content).digest())


def prepare(site, out, threshold, slots=None):
    if out.exists() or site.resolve() in out.resolve().parents:
        raise ValueError("Use a fresh output path outside the source site")
    framework = site / "wwwroot/_framework"
    (core,) = framework.glob("Podish.Core.*.wasm")
    loader = framework / "dotnet.js"
    data = core.read_bytes()
    # Keep the embedded resource length and all Webcil offsets unchanged.
    # Pad outside the JSON string so the native option is an exact decimal.
    options = {"JitHotThreshold": threshold}
    if slots is not None:
        if not 256 <= slots <= 32768:
            raise ValueError("WasmJitBatchSlots must be in 256..32768")
        options["WasmJitBatchSlots"] = slots
    updated = data
    for key, value in options.items():
        (field,) = re.findall(rb'"' + key.encode() + rb'=[0-9]+"', updated)
        replacement = f'"{key}={value}"'.encode()
        if value < 1 or len(replacement) > len(field):
            raise ValueError(f"{key} must fit the existing numeric field")
        updated = updated.replace(field, replacement.ljust(len(field)))
    manifest = loader.read_bytes()
    if manifest.count(digest(data)) != 1:
        raise ValueError("Expected one matching Podish.Core hash in dotnet.js")
    shutil.copytree(site, out)
    for source, content in [
        (core, updated),
        (loader, manifest.replace(digest(data), digest(updated))),
    ]:
        path = out / source.relative_to(site)
        path.write_bytes(content)
        Path(str(path) + ".br").write_bytes(brotli.compress(content, quality=5))
        Path(str(path) + ".gz").write_bytes(
            gzip.compress(content, compresslevel=6, mtime=0)
        )
    print(core.name, options, digest(updated).decode())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument("threshold", type=int)
    parser.add_argument("--slots", type=int)
    args = parser.parse_args()
    prepare(args.site, args.out, args.threshold, args.slots)
