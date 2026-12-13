"""Generate the Browser SMP interpreter before publishing fingerprinted assets."""

import argparse
from collections import Counter
import json
from pathlib import Path
import subprocess

from dispatch_compiler import Compiler, leb, section, vec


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
    return order_predictions(members, candidates)


def order_predictions(members, candidates):
    members = sorted(members, key=lambda s: s not in candidates)
    index = {s: i for i, s in enumerate(members)}
    return members, {s: t for s, t in candidates.items() if index[s] < index[t]}


def rewrite(path, symbols, width, *, branches=False, counts=None, pairs=None, profile=None):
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

    window = range(base, base + width)
    if profile is None:
        eligible = {i for i in window if counts is None or counts.get(str(i), 0) >= 30}
    else:
        # The profile records symbols, never table addresses. Equivalent
        # folded functions may occupy several slots in a single link.
        seen = Counter()
        slots = {}
        for slot, name in sorted((c.names | c.exit_names).items()):
            key = f"{name}#{seen[name]}"
            seen[name] += 1
            if slot in window and key in profile:
                slots[key] = slot
        eligible = set(slots.values())

    selected = eligible.intersection(c.cases)
    members = sorted(selected | eligible.intersection(c.terminals))
    print(f"{len(selected)} entries, {len(members)-len(selected)} direct exits")
    if profile is None:
        members, predictions = order_cases(members, selected, pairs or {})
    else:
        edges = {slots[key]: slots[target] for key, target in profile.items()
                 if key in slots and slots[key] in selected and target in slots}
        members, predictions = order_predictions(members, edges)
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
                if offset != len(payload) or any(types[c.mapping[i]] != c.handler_type for i in members):
                    raise ValueError("Unexpected AArch64 handler signature")
                payload = leb(count + 1) + payload[start:] + leb(c.handler_type)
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
                loop = c.loop(members, dense=True, window=(base, width), predictions=predictions, handler_type=c.handler_type)
                payload = leb(count + 1) + payload[start:] + vec(loop)
        output += section(kind, payload)
    if changed != [3, 9, 10]:
        raise ValueError("Missing Wasm sections")
    print(f"Function {new_id}, base {base}, {len(members)}/{width} handlers, {len(loop)} bytes")
    return bytes(output), new_id


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wasm", type=Path)
    parser.add_argument("symbols", type=Path)
    parser.add_argument("out", type=Path)
    args = parser.parse_args()
    profile = json.loads(Path(__file__).with_name("dispatch_profile.json").read_text())
    data, index = rewrite(args.wasm, args.symbols, 768, branches=True, profile=profile)
    args.out.mkdir(parents=True, exist_ok=True)
    destination = args.out / args.wasm.name
    destination.write_bytes(data)
    subprocess.run(["node", "-e", 'new WebAssembly.Module(require("fs").readFileSync(process.argv[1]))',
                    destination], check=True)
    (args.out / args.symbols.name).write_text(args.symbols.read_text().rstrip() + f"\n{index}:StaticHandlerDispatch\n")


if __name__ == "__main__":
    main()
