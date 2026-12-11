"""Small deterministic ELF and machine-code writers for guest bridges."""
import struct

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

    def store(self, reg, offset, base=31):
        self.emit(0xF9000000 | ((offset // 8) << 10) | (base << 5) | reg)

    def load(self, reg, offset, base=31, wide=True):
        self.emit((0xF9400000 if wide else 0xB9400000) |
                  ((offset // (8 if wide else 4)) << 10) | (base << 5) | reg)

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



def text_offset(bits):
    return align((64 + 4 * 56) if bits == 64 else (52 + 4 * 32), 16)


def rw_segment_offset(soname, code_size, symbols, bits, reloc_count=0):
    """Compute the first page after the read-only ELF tables."""
    string_size = 2 + len(soname.encode()) + sum(len(n.encode()) + 1 for n, _, _ in symbols)
    count = len(symbols) + 1
    sym_size = 24 if bits == 64 else 16
    sym_at = align(text_offset(bits) + code_size + string_size, 8 if bits == 64 else 4)
    end = sym_at + count * sym_size + 12 + 4 * count
    if reloc_count:
        end = align(end, 8) + reloc_count * 24
    return align(end, PAGE)


def elf(soname, code, symbols, *, bits=64, data=b"", data_at=None, objects=(), relatives=()):
    """ELF DSO with optional AArch64 RELATIVE relocations to RW guest data.

    `objects` are (name, offset in data, size); relocations are (data offset,
    base-relative addend). Function-only ELF images retain their old bytes.
    """
    assert bits in (32, 64)
    wide = bits == 64
    assert not relatives or (wide and data)
    assert not objects or data
    all_symbols = tuple(symbols) + tuple(objects)
    names = ["", ".text", ".dynstr", ".dynsym", ".hash", ".dynamic"]
    if relatives:
        names.append(".rela.dyn")
    if data:
        names.append(".data")
    names.append(".shstrtab")
    shstr = b"\0" + b"".join(n.encode() + b"\0" for n in names[1:])
    dynstr = b"\0" + soname.encode() + b"\0"
    for name, _, _ in all_symbols:
        dynstr += name.encode() + b"\0"
    text_at = text_offset(bits)
    str_at = text_at + len(code)
    sym_size = 24 if wide else 16
    sym_at = align(str_at + len(dynstr), 8 if wide else 4)
    rw_at = rw_segment_offset(soname, len(code), all_symbols, bits, len(relatives)) if data_at is None else data_at
    dynsym = bytes(sym_size)
    for name, offset, size in symbols:
        index = dynstr.index(name.encode() + b"\0")
        address = text_at + offset
        dynsym += (pack("IBBHQQ", index, 0x12, 0, 1, address, size) if wide else
                   pack("IIIBBH", index, address, size, 0x12, 0, 1))
    for name, offset, size in objects:
        index = dynstr.index(name.encode() + b"\0")
        address = rw_at + offset
        section = names.index(".data")
        assert 0 <= offset and offset + size <= len(data)
        dynsym += (pack("IBBHQQ", index, 0x11, 0, section, address, size) if wide else
                   pack("IIIBBH", index, address, size, 0x11, 0, section))
    hash_at = sym_at + len(dynsym)
    count = len(all_symbols) + 1
    hash_table = pack("II", 1, count) + pack("I", 1) + pack("I" * count, 0, *range(2, count), 0)
    rx_end = hash_at + len(hash_table)
    rela_at = align(rx_end, 8) if relatives else rx_end
    rela = b""
    for offset, addend in relatives:
        assert offset % 8 == 0 and 0 <= offset <= len(data) - 8
        rela += pack("QQq", rw_at + offset, 1027, addend)  # R_AARCH64_RELATIVE, symbol zero
    rx_end = rela_at + len(rela)
    assert rw_at >= rx_end and rw_at % PAGE == 0
    dynamic_at = align(rw_at + len(data), 8 if wide else 4)
    tags = [(4, hash_at), (5, str_at), (6, sym_at), (10, len(dynstr)), (11, sym_size), (14, 1)]
    if relatives:
        tags += [(7, rela_at), (8, len(rela)), (9, 24)]
    tags.append((0, 0))
    dynamic = b"".join(pack("qQ" if wide else "iI", tag, value) for tag, value in tags)
    rw_end = dynamic_at + len(dynamic)
    shstr_at = rw_end
    sh_at = align(shstr_at + len(shstr), 8 if wide else 4)
    eh_size, ph_size, sh_size = (64, 56, 64) if wide else (52, 32, 40)
    header = b"\x7fELF" + bytes([2 if wide else 1, 1, 1]) + bytes(9) + pack(
        "HHIQQQIHHHHHH" if wide else "HHIIIIIHHHHHH",
        3, 183 if wide else 3, 1, 0, eh_size, sh_at, 0,
        eh_size, ph_size, 4, sh_size, len(names), len(names) - 1)

    def ph(typ, flags, offset, size, alignment):
        if wide:
            return pack("IIQQQQQQ", typ, flags, offset, offset, offset, size, size, alignment)
        return pack("IIIIIIII", typ, offset, offset, offset, size, size, flags, alignment)

    header += ph(1, 5, 0, rx_end, PAGE)
    header += ph(1, 6, rw_at, rw_end - rw_at, PAGE)
    header += ph(2, 6, dynamic_at, len(dynamic), 8 if wide else 4)
    header += ph(0x6474E551, 6, 0, 0, 16)
    result = bytearray(header)
    for offset, blob in ((text_at, code), (str_at, dynstr), (sym_at, dynsym),
                         (hash_at, hash_table), (rela_at, rela), (rw_at, data), (dynamic_at, dynamic), (shstr_at, shstr)):
        result += bytes(offset - len(result)) + blob
    result += bytes(sh_at - len(result)) + bytes(sh_size)

    def sh(name, typ, flags, offset, size, link=0, info=0, alignment=1, entsize=0):
        return pack("IIQQQQIIQQ" if wide else "IIIIIIIIII",
                    shstr.index(name.encode() + b"\0"), typ, flags,
                    offset if flags & 2 else 0, offset, size, link, info, alignment, entsize)

    result += sh(".text", 1, 6, text_at, len(code), alignment=4 if wide else 1)
    result += sh(".dynstr", 3, 2, str_at, len(dynstr))
    result += sh(".dynsym", 11, 2, sym_at, len(dynsym), 2, 1, 8 if wide else 4, sym_size)
    result += sh(".hash", 5, 2, hash_at, len(hash_table), 3, alignment=4, entsize=4)
    result += sh(".dynamic", 6, 3, dynamic_at, len(dynamic), 2, alignment=8 if wide else 4,
                 entsize=16 if wide else 8)
    if relatives:
        result += sh(".rela.dyn", 4, 2, rela_at, len(rela), 3, alignment=8, entsize=24)
    if data:
        result += sh(".data", 1, 3, rw_at, len(data), alignment=8)
    result += sh(".shstrtab", 3, 0, shstr_at, len(shstr))
    return bytes(result)
