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
from compiler import Compiler, leb, section, vec


def read(data, pos):
    result = 0
    for shift in range(0, 35, 7):
        x = data[pos]
        pos += 1
        result |= (x & 127) << shift
        if x < 128:
            return result, pos
    raise ValueError("Malformed Wasm u32")


def order_cases(members, selected, pairs):
    # A Wasm br_if can jump forward to a later case. Put strong sources
    # first and drop backward edges, which also excludes self cycles.
    candidates = {}
    for slot in selected:
        row = pairs.get(str(slot), {})
        if row:
            best = max(row, key=row.get)
            if int(best) in members and row[best] >= max(200, 0.6 * sum(row.values())):
                candidates[slot] = int(best)
    members = sorted(members, key=lambda s: s not in candidates)
    index = {s: i for i, s in enumerate(members)}
    return members, {s: t for s, t in candidates.items() if index[s] < index[t]}


def rewrite(path, symbols, width, *, branches=False, counts=None, pairs=None):
    c = Compiler(path, symbols, native=True, branches=branches)
    if branches:
        # End at the general test-bit branch so widening the window also
        # includes the secondary load/store bank.
        last = max(i for i, name in c.names.items() if name.startswith("IntegerLogic<(Kind)20,"))
        base = max(1, last + 1 - width)
    else:
        base = max(
            i for i, name in c.names.items() if name.startswith("IntegerLogic<(Kind)2, 32u, 0, -1, false")
        )

    def eligible(i):
        return base <= i < base + width and (counts is None or counts.get(str(i), 0) >= 30)

    selected = {i for i in c.cases if eligible(i)}
    members = sorted(selected | {i for i in c.terminals if eligible(i)})
    print(f"{len(selected)} entries, {len(members)-len(selected)} direct exits")
    members, predictions = order_cases(members, selected, pairs or {})
    print("Predicted successors", predictions)
    if not selected:
        raise ValueError("Empty dispatch window")
    raw = path.read_bytes()
    imports = subprocess.check_output(["wasm-objdump", "-x", "-j", "Import", path], text=True)
    imported = imports.count(" - func[")
    output = bytearray(raw[:8])
    pos = 8
    changed = []
    while pos < len(raw):
        kind = raw[pos]
        size, pos = read(raw, pos + 1)
        payload = raw[pos : pos + size]
        pos += size
        if kind in (3, 9, 10):
            changed.append(kind)
            count, start = read(payload, 0)
            if kind == 3:
                # Append to preserve function indices, direct calls and symbols.
                new_id = imported + count
                types = {}
                offset = start
                for j in range(imported, new_id):
                    types[j], offset = read(payload, offset)
                if offset != len(payload) or any(types[c.mapping[i]] != 0 for i in members):
                    raise ValueError("Expected type 0 handler ABI")
                payload = leb(count + 1) + payload[start:] + b"\0"
            elif kind == 9:
                # Require one active funcref segment starting at table slot 1.
                if count != 1 or payload[start : start + 4] != bytes.fromhex("00 41 01 0b"):
                    raise ValueError("Unexpected element segment")
                total, offset = read(payload, start + 4)
                updated = bytearray(payload[:offset])
                for slot in range(1, total + 1):
                    index, offset = read(payload, offset)
                    if c.mapping[slot] != index:
                        raise ValueError("Unexpected slot")
                    updated += leb(new_id if slot in selected else index)
                if offset != len(payload):
                    raise ValueError("Unexpected trailing elements")
                payload = updated
            else:
                loop = c.loop(members, dense=True, window=(base, width), predictions=predictions)
                payload = leb(count + 1) + payload[start:] + vec(loop)
        output += section(kind, payload)
    if changed != [3, 9, 10]:
        raise ValueError("Missing Wasm sections")
    print(f"Function {new_id}, base {base}, {len(members)}/{width} handlers, {len(loop)} bytes")
    return bytes(output), new_id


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
