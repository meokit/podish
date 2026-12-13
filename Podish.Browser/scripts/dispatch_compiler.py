"""Build a shared AArch64 dispatch loop from the linked Browser Wasm handlers."""

import re
import subprocess
from pathlib import Path


def leb(x):
    assert x >= 0
    return bytes([x]) if x < 128 else bytes([128 | (x & 127)]) + leb(x >> 7)


def signed_positive(value):
    raw = leb(value)
    if raw[-1] & 64:
        return raw[:-1] + bytes([raw[-1] | 128, 0])
    return raw


def vec(data):
    return leb(len(data)) + data


def section(i, data):
    return bytes([i]) + vec(data)


def ops(wasm, wanted):
    # Use instruction boundaries from WABT, including the final end byte.
    raw = wasm.read_bytes()
    max_id = max(wanted)
    current = None
    rows = []
    with subprocess.Popen(["wasm-objdump", "-d", wasm], stdout=subprocess.PIPE) as proc:
        for line in proc.stdout:
            if not line.startswith(b" "):
                m = re.match(rb"[0-9a-f]+ func\[(\d+)\]", line)
                if not m:
                    continue
                if current is not None:
                    yield (
                        current,
                        [
                            (text, raw[a:b])
                            for (a, text), (b, _) in zip(rows, rows[1:] + [(rows[-1][0] + 1, "")])
                        ],
                    )
                current = int(m[1])
                if current > max_id:
                    proc.terminate()
                    break
                if current not in wanted:
                    current = None
                rows = []
            elif current is not None and b"|" in line and line.split(b"|", 1)[1].strip():
                rows.append((int(line.split(b":")[0], 16), line.split(b"|", 1)[1].strip().decode()))


def stencil(code, replay=(), *, conditional=False, handler_type=0):
    """Only replace the fallthrough continuation, retaining taken branch exits."""
    if not code or code[-1][0] != "end":
        return None
    if conditional:
        # The last continuation must advance by the wide branch slot, with
        # the current budget and flags. A taken edge uses a different block
        # entry (possibly JIT) and must retain its original indirect tail call.
        suffix = [
            "local.get 0",
            "local.get 1",
            "i32.const 24",
            "i32.add",
            "local.get 2",
            "local.get 3",
            "local.get 1",
            "i32.load 2 24",
            f"return_call_indirect {handler_type} 0",
            "end",
        ]
        if [text for text, _ in code[-len(suffix) :]] != suffix:
            return None
    locals_ = []
    body = []
    depth = 0
    fallthroughs = 0
    for index, (text, raw) in enumerate(code[:-1]):
        op = text.split()[0]
        if op.startswith("local["):
            if raw[-1] not in (126, 127) or len(raw) != 2:
                return None
            locals_.extend([raw[-1]] * raw[0])
        elif op == "return_call_indirect":
            if text != f"return_call_indirect {handler_type} 0":
                return None
            if conditional and index != len(code) - 2:
                body.append(raw)
                continue
            # For non-branching kernels the last argument is the next handler
            # index. Consume the ABI tuple and loop on the updated slot.
            body.append(depth)
            fallthroughs += 1
        elif op == "return_call" and int(text.split()[1]) in replay:
            # A slow memory operation exits into the same native module.
            body.append(raw)
        elif op in ("block", "if", "loop"):
            depth += 1
            body.append(raw)
        elif op == "end":
            depth -= 1
            body.append(raw)
        elif op in ("br", "br_if"):
            if int(text.split()[1]) >= depth:
                return None
            body.append(raw)
        elif op in ("else", "drop", "select", "unreachable", "nop") or op.startswith(
            ("local.", "i32.", "i64.")
        ):
            body.append(raw)
        else:
            return None
    if depth != 0 or fallthroughs != 1:
        return None
    return locals_, body


class Compiler:
    def __init__(self, wasm, symbol_file, *, native=False, branches=False):
        names = {
            int(key): re.sub(r"fiberish::(?:aarch64::(?:detail::)?)?", "", value)
            for key, value in (line.split(":", 1) for line in Path(symbol_file).read_text().splitlines())
        }
        types = subprocess.check_output(["wasm-objdump", "-x", "-j", "Type", wasm], text=True)
        signature = re.search(r"type\[(\d+)\] \(i32, i32, i64, i32\) -> i64\s*$", types, re.M)
        if not signature:
            raise ValueError("Missing Browser AArch64 handler signature")
        self.handler_type = int(signature[1])
        table = subprocess.check_output(["wasm-objdump", "-x", "-j", "Elem", wasm], text=True)
        mapping = {
            int(slot): int(index) for slot, index in re.findall(r"elem\[(\d+)\] = ref.func:(\d+)", table)
        }
        if not mapping:
            raise ValueError("Unexpected native handler table")
        wanted = {
            i
            for i in mapping.values()
            if "DispatchWrapper<" in names[i]
            and ("IntegerLogic<" in names[i] or (native and "LoadStoreLogic<" in names[i]))
        }
        if not wanted:
            raise ValueError("No matching integer handlers. Check the Wasm symbol file.")
        self.mapping = mapping
        replay = {i for i, name in names.items() if native and name.startswith("MemoryOpGeneric(")}
        if branches and not native:
            raise ValueError("Branch continuations require the native module")
        slow = {i for i, name in names.items() if name.startswith("ResolveBranchTargetSlow(")}
        bodies = {}
        for i, body in ops(wasm, wanted):
            if branches and re.search(r"IntegerLogic<\(Kind\)(18|19|20),", names[i]):
                bodies[i] = stencil(body, slow, conditional=True, handler_type=self.handler_type)
            else:
                bodies[i] = stencil(body, replay, handler_type=self.handler_type)
        self.terminals = {
            slot: i
            for slot, i in mapping.items()
            if branches and i in wanted and re.search(r"IntegerLogic<\(Kind\)(16|17),", names[i])
        }
        self.exit_names = {
            slot: "BranchImmediate" if "IntegerLogic<(Kind)16," in names[i] else "BranchRegister"
            for slot, i in self.terminals.items()
        }
        self.cases = {slot: bodies[i] for slot, i in mapping.items() if bodies.get(i)}
        self.names = {
            k: names[i].split("Wrapper<&StepResult ")[-1].split(">(State&")[0]
            for k, i in mapping.items()
            if k in self.cases
        }

    def compile(self, members, *, dense, window=None, predictions=None):
        # (state, op, remaining, nzcv) -> i64. All cases run in one loop.
        module = b"\0asm\1\0\0\0" + section(1, bytes.fromhex("01 60 04 7f 7f 7e 7f 01 7e"))
        env = vec(b"env")
        imports = env + vec(b"memory") + bytes.fromhex("02 03 01") + leb(65536)
        imports += env + vec(b"table") + bytes.fromhex("01 70 00 00")
        imports += env + vec(b"base") + bytes.fromhex("03 7f 00")
        module += section(2, leb(3) + imports)
        module += section(3, b"\1\0") + section(7, b"\1\1f\0\0")
        return module + section(
            10, b"\1" + vec(self.loop(members, dense=dense, window=window, predictions=predictions))
        )

    def loop(self, members, *, dense, window=None, predictions=None, handler_type=0):
        predictions = predictions or {}
        if predictions and not window:
            raise ValueError("Predictions require a slot window")
        local_types = [127] if window else []
        args = bytes.fromhex("20 00 20 01 20 02 20 03")
        n = len(members)
        load_id = bytes.fromhex("20 01 28 02 00")
        # Window dispatch uses the original table IDs. Seed local 4 once,
        # then carry the indirect-call operand across each loop backedge.
        save_id = bytes.fromhex("21 04") if window else b"\x1a"  # local.set 4 or drop
        current_id = bytes.fromhex("20 04") if window else load_id
        code = bytearray(load_id + save_id if window else b"")
        code += b"\x03\x40" + b"\x02\x40" * (n + 1)
        # tags[slot->handler] & 127. Tag zero exits at the sentinel.
        if window:
            base, width = window
            # The decoded function pointer is already an integer ID. Map
            # unsupported slots and out-of-range IDs to the original tail call.
            targets = {slot: i + 1 for i, slot in enumerate(members)}
            code += current_id + b"\x41" + signed_positive(base)
            code += bytes.fromhex("6b 0e") + leb(width)
            code += b"".join(leb(targets.get(base + i, 0)) for i in range(width))
        elif dense:
            code += bytes.fromhex("20 01 28 02 00 0e")
        else:
            if n > 127:
                raise ValueError("tag bit 7 is reserved for terminal handlers")
            code += bytes.fromhex("23 00 20 01 28 02 00 6a 2d 00 00 41 ff 00 71 0e")
        if not window:
            code += leb(n + 1) + b"".join(map(leb, range(n + 1)))
        code += b"\0\x0b"
        code += args + current_id + b"\x13" + leb(handler_type) + b"\0"
        for i, slot in enumerate(members):
            code.append(0x0B)
            if slot in self.terminals:
                # Directly tail-call the native B/BR handler. Its table entry
                # stays unchanged, so a cold predecessor bypasses this loop.
                code += args + b"\x12" + leb(self.terminals[slot])
                continue
            scratch, body = self.cases[slot]
            # Isolate each handler's scratch locals and reset them on re-entry.
            shift = len(local_types)
            local_types.extend(scratch)
            for j, t in enumerate(scratch):
                code += bytes([0x41 if t == 127 else 0x42, 0, 0x21]) + leb(4 + shift + j)
            for item in body:
                if isinstance(item, int):
                    target = predictions.get(slot)
                    code += save_id
                    code += bytes.fromhex("21 03 21 02 21 01 21 00")
                    if target is not None:
                        depth = targets[target] - i - 2
                        if depth < 0:
                            raise ValueError("Predicted edge must go forward")
                        code += current_id + b"\x41" + signed_positive(target)
                        code += bytes.fromhex("46 0d") + leb(item + depth)
                    code += b"\x0c" + leb(item + n - i - 1)
                elif item[0] == 0x13:
                    # Taken conditional branches keep the original table. The
                    # isolated differential fixture declares its ABI at type 0.
                    code += b"\x13" + leb(handler_type) + b"\0"
                elif item[0] in (0x20, 0x21, 0x22) and item[1] >= 4:
                    assert len(item) == 2
                    code += item[:1] + leb(item[1] + shift)
                else:
                    code += item
        code += bytes.fromhex("0b 00 0b")
        decl = leb(len(local_types)) + b"".join(bytes([1, t]) for t in local_types)
        return decl + code
