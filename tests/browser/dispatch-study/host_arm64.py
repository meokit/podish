"""Inspect the guarded loop in the V8 15.8.62 mac-arm64 release shell."""

import argparse
from collections import Counter
from pathlib import Path
import re
import struct
import subprocess
import tempfile

import capstone

# Use the shell's own Wasm cache. Direct calls and external addresses can
# contain relocation placeholders. Local branches and table offsets survive.
SERIALIZE = """
const mod = new WebAssembly.Module(readbuffer(arguments[0]));
if (arguments.length > 2) {
    // Exercise one decoded scalar slot and a budget-returning sentinel.
    // This isolated instance is never used to run a guest.
    const slot = Number(arguments[2]);
    const memory = new WebAssembly.Memory({initial: 8192, maximum: 65536, shared: true});
    const imports = {};
    for (const {module, name, kind} of WebAssembly.Module.imports(mod)) {
        (imports[module] ??= {})[name] = kind === 'memory' ? memory : () => { throw Error(name); };
    }
    const table = new WebAssembly.Instance(mod, imports).exports.__indirect_function_table;
    const hex = '0061736d0100000001090160047f7f7e7f017e03020100070501016600000a0601040020020b';
    const ret = new WebAssembly.Module(Uint8Array.from(hex.match(/../g), x => parseInt(x, 16)));
    table.set(0, new WebAssembly.Instance(ret).exports.f);
    const op = 64 * 1024 * 1024;
    const words = new Uint32Array(memory.buffer);
    words[op / 4] = slot;
    words[op / 4 + 3] = 0;
    const dispatch = table.get(slot);
    for (let i = 0; i < 2000; ++i) {
        if (dispatch(op + 4096, op, 2n, 0) !== 2n) throw Error("Unexpected exit");
    }
}
writeFile(arguments[1], new Uint8Array(d8.wasm.serializeModule(mod)));
"""


def instructions(d8, wasm, index, warm_slot):
    with tempfile.TemporaryDirectory() as tmp:
        script = Path(tmp) / "serialize.js"
        cache = Path(tmp) / "module.bin"
        script.write_text(SERIALIZE)
        flags = ["--no-wasm-lazy-compilation", "--no-liftoff"]
        extra = []
        if warm_slot is not None:
            flags = ["--wasm-sync-tier-up"]
            extra = [str(warm_slot)]
        log = subprocess.check_output([
            d8, *flags,
            f"--print-wasm-code-function-index={index}", script, "--", wasm, cache, *extra,
        ], text=True)
        print(log.strip())
        log = log.split("--- WebAssembly code ---")[-1]
        data = cache.read_bytes()
    # The serialized WasmCode header is internal to this V8 release. Match
    # the reported sizes and ARM64 prologue instead of guessing function order.
    sizes = re.search(r"Body \(size = (\d+) = (\d+) .*\nInstructions \(size = (\d+)", log)
    if not sizes or f"index: {index}\n" not in log or "compiler: TurboFan" not in log:
        raise ValueError("Missing TurboFan code metadata")
    padded, body, size = map(int, sizes.groups())
    prefix = struct.pack("<II", body, size)
    prologue = bytes.fromhex("100680d2 e743bea9 fd7b01a9 fd430091")
    starts = [
        m.start() + 69 for m in re.finditer(re.escape(prefix), data)
        if struct.unpack_from("<I", data, m.start() + 36)[0] == padded
        and data.startswith(prologue, m.start() + 69)
    ]
    if len(starts) != 1:
        raise ValueError("Expected one matching V8 15.8.62 ARM64 code record")
    return data[starts[0]:starts[0] + size]


def disassemble(code, out):
    md = capstone.Cs(capstone.CS_ARCH_ARM64, capstone.CS_MODE_LITTLE_ENDIAN)
    md.skipdata = True
    head = list(md.disasm_lite(code[:256], 0))
    # V8's relative offset table occupies the tail of the instruction range.
    table = len(code) - 768 * 4
    if not any(op == "adr" and args == f"x16, #{table:#x}" for _, _, op, args in head):
        raise ValueError("Unrecognized jump table placement")
    targets = [table + delta for delta in struct.unpack_from("<768i", code, table)]
    if not all(0 <= target < table and target % 4 == 0 for target in targets):
        raise ValueError("Invalid jump table offsets")
    counts = Counter(targets)
    print(f"{len(counts)} distinct targets, most common {counts.most_common(1)}")
    with out.open("w") as f:
        print("// Function-relative offsets. Pool data may decode as instructions.", file=f)
        for addr, _, op, args in md.disasm_lite(code[:table], 0):
            print(f"{addr:05x}  {op:8s} {args}", file=f)
        for i, target in enumerate(targets):
            print(f"{table + i * 4:05x}  .word    {target - table}  // case {i} -> {target:#x}", file=f)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("d8", type=Path)
    parser.add_argument("wasm", type=Path)
    parser.add_argument("symbols", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument("--warm-slot", type=int, help="Use one known scalar table slot to trigger natural tiering")
    args = parser.parse_args()
    index, = re.findall(r"^(\d+):StaticHandlerDispatch$", args.symbols.read_text(), re.M)
    disassemble(instructions(args.d8.resolve(), args.wasm, index, args.warm_slot), args.out)


if __name__ == "__main__":
    main()
