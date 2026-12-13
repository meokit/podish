"""Generate matched dispatch modules from real, single-slot Browser integer handlers."""

import argparse
import collections
import json
from pathlib import Path

from compiler import Compiler, leb, section, vec


def reference(cases):
    # Same handler bodies in separate functions. Slot 0 is a sentinel that
    # reports the end pointer and NZCV so the runner can verify both.
    n = 1 + len(cases)
    module = b"\0asm\1\0\0\0" + section(1, bytes.fromhex("01 60 04 7f 7f 7e 7f 01 7e"))
    env = vec(b"env")
    imports = env + vec(b"memory") + bytes.fromhex("02 03 01") + leb(65536)
    imports += env + vec(b"table") + bytes.fromhex("01 70 00 00")
    module += section(2, b"\x02" + imports)
    module += section(3, leb(n) + bytes(n))
    module += section(9, bytes.fromhex("01 00 41 00 0b") + leb(n) + b"".join(map(leb, range(n))))
    bodies = vec(bytes.fromhex("00 20 01 ad 42 20 86 20 03 ad 84 0b"))
    for scratch, body in cases:
        decl = leb(len(scratch)) + b"".join(bytes([1, t]) for t in scratch)
        # The fixture declares only type zero, even for a dual-guest source.
        instructions = b"".join(
            bytes.fromhex("13 00 00") if isinstance(op, int) or op[0] == 0x13 else op for op in body
        )
        bodies += vec(decl + instructions + b"\x0b")
    return module + section(10, leb(n) + bodies)


def generate(c, counts, widths, out, repeat=False):
    out.mkdir(exist_ok=True, parents=True)
    available = []
    for slot, case in c.cases.items():
        # Restrict to kernels ending in a 12-byte fallthrough. No fused
        # two-slot handlers, helpers, slow-path replay or control transfer.
        body = case[1]
        if body[-2:] == [bytes.fromhex("28 02 0c"), 0] and all(isinstance(b, bytes) for b in body[:-1]):
            available.append(slot)
    available.sort(key=lambda t: (-counts[t], t))
    unique = len(available)
    if repeat and unique:
        available = (available * (1 + max(widths) // unique))[: max(widths)]
    if min(widths) < 1 or max(widths) > len(available):
        raise ValueError(f"Expected widths 1..{len(available)}")
    for width in widths:
        slots = available[:width]
        (out / f"indirect-{width}.wasm").write_bytes(reference([c.cases[s] for s in slots]))
        for dense, name in [(True, "dense"), (False, "tag")]:
            if not dense and width > 127:
                continue
            module = c.compile(slots, dense=dense)
            (out / f"{name}-{width}.wasm").write_bytes(module)
    with (out / "cases.json").open("w") as file:
        json.dump(
            dict(
                widths=widths,
                unique=unique,
                handlers=[(t, c.names[t], counts[t] if j < unique else 0) for j, t in enumerate(available)],
            ),
            file,
            indent=2,
        )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wasm", type=Path)
    parser.add_argument("symbols", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument(
        "--widths", default="2,4,6,8,10,12,16,20,24,28,32,40,48,56,64,80,96,112,127,160,192,224"
    )
    parser.add_argument(
        "--hist", type=Path, help="Optional same-build JSON map of handler table indices to counts"
    )
    parser.add_argument(
        "--repeat",
        action="store_true",
        help="Repeat the same set of bodies at larger widths, keeping their duplicates cold for weighted traces",
    )
    a = parser.parse_args()
    counts = collections.Counter()
    if a.hist:
        counts.update({int(k): v for k, v in json.loads(a.hist.read_text()).items()})
    generate(Compiler(a.wasm, a.symbols), counts, list(map(int, a.widths.split(","))), a.out, a.repeat)
