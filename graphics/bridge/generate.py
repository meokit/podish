#!/usr/bin/env python3
"""Deterministic, relocation-free AArch64 ELF bridge writer (Python stdlib only)."""
import argparse
import pathlib
import struct

from abi import (VULKAN, VULKAN_DEVICE, VULKAN_FRAME_WORDS,
                 VULKAN_REQUEST as REQUEST, VULKAN_SONAME as SONAME)

DEVICE = "/dev/" + VULKAN_DEVICE
PAGE = 16384


def pack(fmt, *args):
    return struct.pack("<" + fmt, *args)


def align(n, a):
    return (n + a - 1) & -a


class Code:
    def __init__(self):
        self.data = bytearray()
        self.labels = {}
        self.fixups = []

    def label(self, name):
        assert name not in self.labels
        self.labels[name] = len(self.data)

    def emit(self, word):
        self.data += pack("I", word)

    def literal(self, name, value):
        self.label(name)
        self.data += value
        self.data += bytes(align(len(self.data), 4) - len(self.data))

    def fix(self, name, base, bits, shift, scale=4):
        self.fixups.append((len(self.data), name, base, bits, shift, scale))
        self.emit(base)

    def adr(self, rd, name):
        self.fix(name, 0x10000000 | rd, 21, -1, 1)

    def branch(self, name):
        self.fix(name, 0x14000000, 26, 0)

    def cond(self, cond, name):
        self.fix(name, 0x54000000 | cond, 19, 5)

    def cbz(self, reg, name, wide=False, nonzero=False):
        self.fix(name, 0x34000000 | (wide << 31) | (nonzero << 24) | reg, 19, 5)

    def mov(self, rd, value):
        value &= 0xFFFFFFFF
        self.emit(0x52800000 | ((value & 65535) << 5) | rd)
        if value >> 16:
            self.emit(0x72A00000 | ((value >> 16) << 5) | rd)

    def copy(self, rd, rn, wide=True):
        self.emit((0xAA0003E0 if wide else 0x2A0003E0) | (rn << 16) | rd)

    def store(self, reg, offset):
        self.emit(0xF90003E0 | ((offset // 8) << 10) | reg)

    def load(self, reg, offset):
        self.emit(0xF94003E0 | ((offset // 8) << 10) | reg)

    def svc(self, number):
        self.mov(8, number)
        self.emit(0xD4000001)

    def finish(self):
        for at, name, base, bits, shift, scale in self.fixups:
            delta = self.labels[name] - at
            assert delta % scale == 0
            delta //= scale
            assert -(1 << (bits - 1)) <= delta < (1 << (bits - 1))
            delta &= (1 << bits) - 1
            word = base | (((delta & 3) << 29) | ((delta >> 2) << 5)
                           if shift == -1 else delta << shift)
            struct.pack_into("<I", self.data, at, word)
        return bytes(self.data)


def thunks():
    c = Code()
    symbols = []
    for name, op, argc, lifetime, _ in VULKAN:
        c.label(name)
        if name in ("vkDestroyInstance", "vkDestroyDevice"):
            c.cbz(0, name + ":null", wide=True)
        # 64-byte wire frame + 16 bytes for private result/descriptor. No calls
        # except syscalls; all live values are on the guest stack.
        c.emit(0xD10143FF)  # sub sp,sp,#80
        for arg in range(6):
            c.store(arg if arg < argc else 31, 8 * (arg + 1))
        c.mov(9, op)
        c.store(9, 0)
        if lifetime in ("create", "temporary"):
            c.mov(0, -100)  # AT_FDCWD
            c.adr(1, "device")
            c.mov(2, 0x80002)  # O_CLOEXEC | O_RDWR
            c.mov(3, 0)
            c.svc(56)  # openat
            c.emit(0x7100001F)  # cmp w0,#0
            c.cond(11, name + ":error")  # lt
        else:
            c.copy(0, 0, False)  # lower 32 bits of opaque handle = guest fd
        c.store(0, 56)
        c.mov(1, REQUEST)
        c.emit(0x910003E2)  # mov x2,sp
        c.svc(29)  # ioctl
        c.cbz(0, name + ":ioerr", nonzero=True)
        c.load(0, 0)
        if lifetime == "create":
            c.cbz(0, name + ":return")
        if lifetime in ("create", "destroy", "temporary"):
            if lifetime == "destroy":
                c.cbz(0, name + ":return", nonzero=True)
            c.branch(name + ":close")
        else:
            c.branch(name + ":return")
        c.label(name + ":ioerr")
        c.mov(0, -3)
        if lifetime in ("create", "temporary"):
            c.branch(name + ":close")
        else:
            c.branch(name + ":return")
        if lifetime in ("create", "destroy", "temporary"):
            c.label(name + ":close")
            c.store(0, 64)
            c.load(0, 56)
            c.svc(57)  # close
            c.load(0, 64)
        c.branch(name + ":return")
        c.label(name + ":error")
        c.mov(0, -3)
        c.label(name + ":return")
        c.emit(0x910143FF)  # add sp,sp,#80
        c.emit(0xD65F03C0)  # ret
        if name in ("vkDestroyInstance", "vkDestroyDevice"):
            c.label(name + ":null")
            c.emit(0xD65F03C0)
        symbols.append((name, c.labels[name], len(c.data) - c.labels[name]))

    # Resolve only addresses inside this guest ELF. No host function pointers
    # are ever transmitted. A small unrolled string comparison per export.
    for name in ("vkGetInstanceProcAddr", "vkGetDeviceProcAddr"):
        resolver(c, symbols, name)
    for symbol, _, _ in symbols:
        c.literal("str:" + symbol, symbol.encode() + b"\0")
    c.literal("device", DEVICE.encode() + b"\0")
    return c.finish(), symbols


def resolver(c, symbols, name):
    c.label(name)
    null = name + ":null"
    c.cbz(1, null, wide=True)
    device = name == "vkGetDeviceProcAddr"
    if device:
        c.cbz(0, null, wide=True)
    for symbol, _, _, _, scope in (*VULKAN, ("vkGetInstanceProcAddr", 0, 2, "", "global"),
                                     ("vkGetDeviceProcAddr", 0, 2, "", "device")):
        if device and scope != "device":
            continue
        next_ = name + ":next:" + symbol
        loop = name + ":loop:" + symbol
        if scope != "global":
            c.cbz(0, next_, wide=True)
        c.copy(2, 1)
        c.adr(3, "str:" + symbol)
        c.label(loop)
        c.emit(0x38401444)  # ldrb w4,[x2],#1
        c.emit(0x38401465)  # ldrb w5,[x3],#1
        c.emit(0x6B05009F)  # cmp w4,w5
        c.cond(1, next_)  # ne
        c.cbz(4, loop, nonzero=True)
        c.adr(0, symbol)
        c.emit(0xD65F03C0)
        c.label(next_)
    c.label(null)
    c.mov(0, 0)
    c.emit(0xD65F03C0)
    symbols.append((name, c.labels[name], len(c.data) - c.labels[name]))


def elf(soname, code, symbols):
    """ELF64 ET_DYN with SysV hash, RX text and separate RW dynamic segment."""
    names = ["", ".text", ".dynstr", ".dynsym", ".hash", ".dynamic", ".shstrtab"]
    shstr = b"\0" + b"".join(n.encode() + b"\0" for n in names[1:])
    dynstr = b"\0" + soname.encode() + b"\0"
    for name, _, _ in symbols:
        dynstr += name.encode() + b"\0"
    text_at = align(64 + 4 * 56, 16)
    str_at = text_at + len(code)
    sym_at = align(str_at + len(dynstr), 8)
    dynsym = bytes(24)
    for name, offset, size in symbols:
        dynsym += pack("IBBHQQ", dynstr.index(name.encode() + b"\0"), 0x12, 0,
                       1, text_at + offset, size)
    hash_at = sym_at + len(dynsym)
    count = len(symbols) + 1
    # One bucket and a linked list of every symbol is valid SysV hashing.
    hash_table = pack("II", 1, count) + pack("I", 1) + pack("I" * count, 0, *range(2, count), 0)
    rx_end = hash_at + len(hash_table)
    dynamic_at = align(rx_end, PAGE)
    dynamic = b"".join(pack("qQ", tag, value) for tag, value in (
        (4, hash_at), (5, str_at), (6, sym_at), (10, len(dynstr)),
        (11, 24), (14, 1), (0, 0)))
    rw_end = dynamic_at + len(dynamic)
    shstr_at = rw_end
    sh_at = align(shstr_at + len(shstr), 8)
    header = b"\x7fELF\x02\x01\x01" + bytes(9) + pack(
        "HHIQQQIHHHHHH", 3, 183, 1, 0, 64, sh_at, 0, 64, 56, 4, 64, len(names), 6)
    def ph(typ, flags, offset, size, alignment):
        return pack("IIQQQQQQ", typ, flags, offset, offset, offset, size, size, alignment)
    header += ph(1, 5, 0, rx_end, PAGE)
    header += ph(1, 6, dynamic_at, len(dynamic), PAGE)
    header += ph(2, 6, dynamic_at, len(dynamic), 8)
    header += ph(0x6474E551, 6, 0, 0, 16)
    result = bytearray(header)
    for offset, blob in ((text_at, code), (str_at, dynstr), (sym_at, dynsym),
                         (hash_at, hash_table), (dynamic_at, dynamic), (shstr_at, shstr)):
        result += bytes(offset - len(result)) + blob
    result += bytes(sh_at - len(result)) + bytes(64)
    def sh(name, typ, flags, offset, size, link=0, info=0, alignment=1, entsize=0):
        return pack("IIQQQQIIQQ", shstr.index(name.encode() + b"\0"), typ, flags,
                    offset if flags & 2 else 0, offset, size, link, info, alignment, entsize)
    result += sh(".text", 1, 6, text_at, len(code), alignment=4)
    result += sh(".dynstr", 3, 2, str_at, len(dynstr))
    result += sh(".dynsym", 11, 2, sym_at, len(dynsym), 2, 1, 8, 24)
    result += sh(".hash", 5, 2, hash_at, len(hash_table), 3, alignment=4, entsize=4)
    result += sh(".dynamic", 6, 3, dynamic_at, len(dynamic), 2, alignment=8, entsize=16)
    result += sh(".shstrtab", 3, 0, shstr_at, len(shstr))
    return bytes(result)


def write_if_changed(path, content):
    path.parent.mkdir(parents=True, exist_ok=True)
    if not path.exists() or path.read_bytes() != content:
        path.write_bytes(content)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=pathlib.Path)
    parser.add_argument("--host", type=pathlib.Path, help="emit matching C# wire constants")
    args = parser.parse_args()
    write_if_changed(args.output, elf(SONAME, *thunks()))
    if args.host:
        source = ("// Generated by graphics/bridge/generate.py.\n"
                  "namespace Podish.Core.Graphics;\n"
                  "internal static class DirectVulkanAbi\n{\n"
                  f"    internal const string Device = \"{VULKAN_DEVICE}\";\n"
                  f"    internal const string Soname = \"{SONAME}\";\n"
                  f"    internal const uint Request = 0x{REQUEST:08x};\n"
                  f"    internal const int FrameWords = {VULKAN_FRAME_WORDS};\n"
                  "}\n"
                  "internal enum DirectVulkanOperation : ulong\n{\n" +
                  "".join(f"    {name[2:]} = {op},\n" for name, op, *_ in VULKAN) +
                  "}\n")
        write_if_changed(args.host, source.encode("utf-8"))


if __name__ == "__main__":
    main()
