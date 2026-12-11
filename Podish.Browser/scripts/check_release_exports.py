#!/usr/bin/env python3
"""Fail a Release publish that still exports qualification probes or the data plane."""
import argparse
import sys
from pathlib import Path

FORBIDDEN = {
    "CopyControlDns",
    "RunControlCodecSelfTest",
    "RunDerpTransportProbe",
    "RunDerpSessionProbe",
    "RunNetnsDnsSelfTest",
    "RunTunnelPump",
    "RunTunnelSelfTest",
    "RunWireGuardSelfTest",
    "PrepareTailnetDataPlane",
    "PrepareTailnetExitDataPlane",
    "PrepareLiveTailnetDataPlane",
    "PollTailnetRelay",
    "StopTailnetDataPlane",
}


def contains_symbol(data, symbol):
    """[JSExport] bindings are rooted metadata, not wasm export-section entries.

    The managed assembly travels as webcil inside the module, and the JSExport
    names survive there as UTF-8 method names. A trimmed Release assembly that
    still binds the probe keeps the name; one that does not export it drops it.
    """
    return symbol.encode("utf-8") in data


def read_uleb(data, offset):
    result = shift = 0
    while True:
        byte = data[offset]
        offset += 1
        result |= (byte & 0x7F) << shift
        if not byte & 0x80:
            return result, offset
        shift += 7


def wasm_exports(path):
    data = path.read_bytes()
    if data[:4] != b"\0asm":
        raise ValueError(f"not a wasm module: {path}")
    offset = 8
    while offset < len(data):
        section = data[offset]
        size, offset = read_uleb(data, offset + 1)
        end = offset + size
        if section == 7:  # export section
            count, cursor = read_uleb(data, offset)
            names = []
            for _ in range(count):
                length, cursor = read_uleb(data, cursor)
                names.append(data[cursor:cursor + length].decode("utf-8", "replace"))
                cursor += length
                cursor += 1  # kind
                _, cursor = read_uleb(data, cursor)  # index
            return names
        offset = end
    return []


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wwwroot", type=Path)
    args = parser.parse_args()
    modules = sorted(args.wwwroot.glob("_framework/*.wasm"))
    if not modules:
        print(f"no wasm modules under {args.wwwroot}/_framework", file=sys.stderr)
        return 1
    failures = []
    for module in modules:
        data = module.read_bytes()
        leaked = sorted(name for name in FORBIDDEN if contains_symbol(data, name))
        if leaked:
            failures.append((module.name, leaked))
    if failures:
        for name, leaked in failures:
            print(f"FAIL  {name} exports qualification symbols: {', '.join(leaked)}", file=sys.stderr)
        print("Rebuild without PodishQualificationTools for a Release publish.", file=sys.stderr)
        return 1
    print(f"OK  {len(modules)} wasm modules export no qualification symbols")
    return 0


if __name__ == "__main__":
    sys.exit(main())
