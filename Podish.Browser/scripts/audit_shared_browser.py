#!/usr/bin/env python3
"""Fail-closed, read-only ABI gate for the current Browser CoreCLR publish."""
import argparse
import gzip
import hashlib
import importlib.util
import json
import re
import subprocess
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location(
    "wasm_inventory", REPO / "tests/gles/shared-backing/audit-toolchain.py")
inventory = importlib.util.module_from_spec(spec)
spec.loader.exec_module(inventory)

# This is the qualified AArch64-only trimmed composite publish. Changes to the
# managed closure must update this inventory through a reviewed qualification,
# not turn the check into a count of only the modules that happen to be shared.
EXPECTED = {
    "Fiberish.Core", "Fiberish.SilkFS", "Fiberish.X86",
    "Microsoft.Extensions.DependencyInjection",
    "Microsoft.Extensions.DependencyInjection.Abstractions",
    "Microsoft.Extensions.Logging.Abstractions", "Microsoft.Extensions.Logging",
    "Microsoft.Extensions.Options", "Microsoft.Extensions.Primitives",
    "Podish.Browser", "Podish.Browser.r2r", "Podish.Core", "Podish.Wayland",
    "System.Collections.Concurrent", "System.Collections", "System.ComponentModel",
    "System.Console", "System.Formats.Tar", "System.IO.Compression", "System.IO.Compression.Brotli",
    "System.IO.Pipelines",
    "System.Linq", "System.Memory", "System.Net.Http", "System.Net.NetworkInformation",
    "System.Net.Primitives", "System.Net.Sockets", "System.Private.CoreLib",
    "System.Private.Uri", "System.Runtime.InteropServices.JavaScript",
    "System.Security.Cryptography", "System.Text.Encodings.Web", "System.Text.Json",
    "System.Threading.Channels", "dotnet.native",
}


def sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def private_module(directory, module, *scripts):
    memories = inventory.inspect(memoryview((directory / module).read_bytes()))["memories"]
    require(len(memories) == 1 and memories[0].get("defined") and not memories[0]["shared"],
            f"{module} must own an independent private Wasm memory")
    return {"memory": memories[0], "sha256": {n: sha(directory / n) for n in (module, *scripts)}}


def audit(site, angle=None, smp=False):
    # Both CPU modes use the Rust process registry and have the same exact
    # inventory. Keep accepting smp for existing CI and toolchain callers.
    expected = EXPECTED
    framework = site / "_framework"
    files = {}
    for p in sorted(framework.glob("*.wasm")):
        require(p.is_file() and not p.is_symlink(), f"Invalid Wasm file: {p.name}")
        m = re.fullmatch(r"(.+)\.([a-z0-9]{10})\.wasm", p.name)
        require(m is not None, f"Unfingerprinted Wasm file: {p.name}")
        logical = m[1]
        require(logical not in files, f"Duplicate Wasm module: {logical}")
        files[logical] = p
    require(set(files) == expected,
            f"Framework inventory differs: missing={sorted(expected - set(files))}, unexpected={sorted(set(files) - expected)}")
    # No nested/alternate copy of the managed/runtime modules.
    require(set(framework.rglob("*.wasm")) == set(files.values()), "Unexpected nested Wasm in framework")
    report = {}
    for logical, p in files.items():
        memories = inventory.inspect(memoryview(p.read_bytes()))["memories"]
        require(len(memories) == 1, f"{p.name}: expected exactly one memory declaration")
        mem = memories[0]
        require(mem["flags"] == 3 and mem["shared"] and mem["maximum"] == 65536,
                f"{p.name}: memory must be shared wasm32 with maximum 65536 pages: {mem}")
        require(mem.get("import_name") == "memory", f"{p.name}: memory must be imported")
        if logical == "dotnet.native":
            require(mem.get("import_module") == "env" and mem["minimum"] == 8192,
                    f"{p.name}: expected owner memory 8192/65536: {mem}")
        else:
            require(mem.get("import_module") == "webcil" and 0 < mem["minimum"] <= 8192,
                    f"{p.name}: incompatible WebCIL memory import: {mem}")
        report[logical] = dict(file=p.name, sha256=sha(p), memory=mem)
    require((framework / "dotnet.js").is_file(), "Missing dotnet.js startup manifest")
    # The regular HTTP path serves compressed assets. Check that none of the
    # alternate encoded Wasm files contains a different (or stale) module.
    compressed = {}
    br_files = []
    for suffix in (".gz", ".br"):
        for p in sorted(framework.rglob("*.wasm" + suffix)):
            raw = p.with_suffix("")
            require(raw in files.values() and not p.is_symlink(), f"Orphan compressed Wasm: {p.name}")
            if suffix == ".gz":
                with gzip.open(p, "rb") as stream:
                    require(hashlib.file_digest(stream, "sha256").hexdigest() == sha(raw),
                            f"Compressed Wasm differs: {p.name}")
            else:
                br_files.append(str(p))
            compressed[p.name] = sha(p)
    if br_files:
        # Node is already required by the Browser build; use its built-in
        # Brotli decoder instead of an additional third-party dependency.
        subprocess.run(["node", "-e", """
const fs = require('node:fs'), zlib = require('node:zlib');
for (const p of process.argv.slice(1)) {
    if (!zlib.brotliDecompressSync(fs.readFileSync(p)).equals(fs.readFileSync(p.slice(0, -3)))) {
        throw new Error('Compressed Wasm differs: ' + p);
    }
}
""", *br_files], check=True)
    result = dict(schema=1, expected_count=len(expected), shared_count=len(report), modules=report,
                  startup_sha256=sha(framework/"dotnet.js"), compressed_wasm_sha256=compressed)
    # Standalone workers own private memories outside the framework inventory.
    result["silk_db"] = private_module(site, "podish-silk-db.wasm", "podish-silk-db.mjs",
                                      "podish-silk-worker.mjs", "podish-silk-protocol.mjs")
    if angle is not None:
        result["angle"] = private_module(angle, "angle-webgpu.wasm", "angle-webgpu.mjs", "gles-commands.mjs")
    return result


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("site", type=Path)
    p.add_argument("--smp", action="store_true")
    p.add_argument("--angle-dir", type=Path)
    p.add_argument("--out", type=Path, required=True)
    a = p.parse_args()
    # A previous success manifest must never remain after a failed repeat.
    try:
        a.out = a.out.resolve()
        require(a.out.suffix == ".json" and a.site.resolve() not in a.out.parents,
                "ABI manifest must be a JSON file outside the site")
        a.out.unlink(missing_ok=True)
        report = audit(a.site.resolve(), a.angle_dir.resolve() if a.angle_dir else None, a.smp)
        tmp = a.out.with_suffix(".json.tmp")
        tmp.write_text(json.dumps(report, indent=2, sort_keys=True) + "\n")
        tmp.replace(a.out)
        print(f"PASS: {report['shared_count']}/{report['expected_count']} shared framework memories; ANGLE independent" if a.angle_dir
              else f"PASS: {report['shared_count']}/{report['expected_count']} shared framework memories")
    except (OSError, ValueError, IndexError, UnicodeError, EOFError, subprocess.CalledProcessError) as e:
        print(f"FAIL: browser shared-memory ABI: {e}", file=sys.stderr)
        sys.exit(1)


if __name__ == "__main__":
    main()
