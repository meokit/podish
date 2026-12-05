"""Compiler-free GLES core ABI thunks for AAPCS64 and IA-32 cdecl."""
from pathlib import Path
from abi import (gles_entries, GLES_WORDS, GLES_IOCTL32, GLES_IOCTL64,
                 GLES_STRING_ADDRESS, GLES_STRING_INDEX_ADDRESS)
from elf import Code, elf, pack, text_offset, rw_segment_offset

HEADER = Path(__file__).resolve().parents[1] / "guest/include/GLES3/gl3.h"
SONAMES = {"i386": "libGLESv2.so.2", "aarch64": "libGLES_podish_thunks.so"}
# The two extension wrappers previously lived in transport.c.
EXTRA = ((15, "void", "glEGLImageTargetRenderbufferStorageOES", ["GLenum", "void*"]),
         (16, "void", "glEGLImageTargetTexture2DOES", ["GLenum", "void*"]))


def kind(t):
    if t == "GLfloat":
        return "float"
    if t == "GLuint64":
        return "wide"
    if "*" in t or t in ("GLsync", "GLintptr", "GLsizeiptr"):
        return "pointer"
    if t == "GLboolean":
        return "byte"
    if t in ("GLbitfield", "GLenum", "GLint", "GLsizei", "GLuint"):
        return "word"
    raise ValueError(f"Unreviewed GLES argument type: {t}")


def entries():
    core = list(gles_entries(HEADER))
    inventory = core + list(EXTRA)
    for _, result, name, _ in inventory:
        if (result not in ("void", "GLboolean", "GLenum", "GLuint", "GLint", "GLsync") and
                name not in ("glGetString", "glGetStringi", "glMapBufferRange")):
            raise ValueError(f"Unreviewed GLES return adapter: {name} ({result})")
    return inventory, [name for _, _, name, _ in core]


class Arm(Code):
    def load_from(self, rd, base, offset=0):
        self.emit(0xF9400000 | ((offset // 8) << 10) | (base << 5) | rd)

    def add_sp(self, rd, offset):
        self.emit(0x910003E0 | (offset << 10) | rd)

    def frame(self, size, pop=False):
        self.emit((0x910003FF if pop else 0xD10003FF) | (size << 10))

    def cmp_zero(self, reg=0):
        self.emit(0x7100001F | (reg << 5))

    def call(self, name):
        self.fix(name, 0x94000000, 26, 0)


def arm_transport(c):
    name = "pg_call"
    c.label(name)
    c.frame(128)
    c.copy(9, 0, False)
    c.store(9, 0)
    for i in range(GLES_WORDS):
        c.load_from(9, 1, i * 8)
        c.store(9, (i + 1) * 8)
    c.svc(172)  # getpid
    c.store(0, 96)
    c.label("fd:retry")
    c.adr(12, "fd:cache")
    c.emit(0xC8DFFD8A)  # ldar x10,[x12]
    c.store(10, 104)
    c.emit(0xD360FD49)  # lsr x9,x10,#32
    c.load(0, 96)
    c.emit(0x6B00013F)  # cmp w9,w0
    c.cond(1, "fd:open")
    c.cbz(10, "fd:open")
    c.emit(0x51000540)  # sub w0,w10,#1
    c.branch("fd:ioctl")
    c.label("fd:open")
    c.mov(0, -100)
    c.adr(1, "device")
    c.mov(2, 0x80002)
    c.mov(3, 0)
    c.svc(56)  # openat
    c.cmp_zero()
    c.cond(11, "fd:return")
    c.store(0, 112)
    c.load(13, 96)
    c.emit(0xD3607DAD)  # lsl x13,x13,#32
    c.emit(0x1100040E)  # add w14,w0,#1
    c.emit(0xAA0E01AD)  # orr x13,x13,x14
    c.adr(12, "fd:cache")
    c.emit(0xC85FFD8A)  # ldaxr x10,[x12]
    c.load(14, 104)
    c.emit(0xEB0E015F)  # cmp x10,x14
    c.cond(1, "fd:lost_exclusive")
    c.emit(0xC80BFD8D)  # stlxr w11,x13,[x12]
    c.cbz(11, "fd:lost", nonzero=True)
    c.cbz(10, "fd:new")
    c.emit(0x51000540)  # sub w0,w10,#1; inherited descriptor
    c.svc(57)
    c.label("fd:new")
    c.load(0, 112)
    c.branch("fd:ioctl")
    c.label("fd:lost_exclusive")
    c.emit(0xD5033F5F)  # clrex
    c.label("fd:lost")
    c.load(0, 112)
    c.svc(57)
    c.branch("fd:retry")
    c.label("fd:ioctl")
    c.mov(1, GLES_IOCTL64)
    c.add_sp(2, 0)
    c.svc(29)
    c.cmp_zero()
    c.cond(11, "fd:return")
    c.load(0, 8)
    c.label("fd:return")
    c.frame(128, pop=True)
    c.emit(0xD65F03C0)
    return (name, c.labels[name], len(c.data) - c.labels[name])


def arm_thunk(c, op, result, name, params):
    c.label(name)
    c.frame(112)
    c.store(30, 104)
    integers = floats = stack = word = 0
    for t in params:
        k = kind(t)
        if k == "float" and floats < 8:
            c.emit(0x1E260009 | (floats << 5))  # fmov w9,sN
            floats += 1
            src = 9
        elif k != "float" and integers < 8:
            src = integers
            integers += 1
        else:
            c.load(9, 112 + stack)
            stack += 8
            src = 9
        if k == "byte":
            c.emit(0x53001C09 | (src << 5))  # uxtb w9,wN
            c.store(9, word * 8)
        elif k in ("word", "float", "wide"):
            c.copy(10, src, False)
            c.store(10, word * 8)
        else:
            c.store(src, word * 8)
        word += 1
        if k == "wide":
            c.emit(0xD360FC0A | (src << 5))  # lsr x10,xN,#32
            c.store(10, word * 8)
            word += 1
    assert word <= GLES_WORDS
    for i in range(word, GLES_WORDS + 1):
        c.store(31, i * 8)

    pointer_output = name in ("glGetString", "glGetStringi", "glMapBufferRange")
    if pointer_output:
        if name == "glGetString":
            op, slot = GLES_STRING_ADDRESS, 2
        elif name == "glGetStringi":
            op, slot = GLES_STRING_INDEX_ADDRESS, 2
        else:
            slot = 4
        c.add_sp(9, 88)
        c.store(9, slot * 8)
    c.mov(0, op)
    c.add_sp(1, 0)
    c.call("pg_call")
    if pointer_output:
        c.cbz(0, name + ":failed", nonzero=True)
        c.load(0, 88)
        c.branch(name + ":return")
        c.label(name + ":failed")
        c.mov(0, 0)
    elif result in ("GLboolean", "GLsync"):
        c.cmp_zero()
        c.emit(0x1A9FD7E0 if result == "GLboolean" else 0x9A9FC000)
    c.label(name + ":return")
    c.load(30, 104)
    c.frame(112, pop=True)
    c.emit(0xD65F03C0)
    return (name, c.labels[name], len(c.data) - c.labels[name])


def arm_resolver(c, core):
    name = "pg_get_gl_proc"
    c.label(name)
    c.cbz(0, "proc:null", wide=True)
    for symbol in core:
        nxt, loop = "proc:next:" + symbol, "proc:loop:" + symbol
        c.copy(2, 0)
        c.adr(3, "str:" + symbol)
        c.label(loop)
        c.emit(0x38401444)  # ldrb w4,[x2],#1
        c.emit(0x38401465)  # ldrb w5,[x3],#1
        c.emit(0x6B05009F)  # cmp w4,w5
        c.cond(1, nxt)
        c.cbz(4, loop, nonzero=True)
        c.adr(0, symbol)
        c.emit(0xD65F03C0)
        c.label(nxt)
    c.label("proc:null")
    c.mov(0, 0)
    c.emit(0xD65F03C0)
    return (name, c.labels[name], len(c.data) - c.labels[name])


# IA-32 emitter: small register/stack helpers, near branches and PIC call/pop.
EAX, ECX, EDX, EBX, ESP, EBP, ESI, EDI = range(8)


class X86:
    def __init__(self):
        self.data = bytearray()
        self.labels = {}
        self.fixups = []

    def emit(self, *values):
        self.data += bytes(values)

    def imm(self, value):
        self.data += pack("I", value & 0xFFFFFFFF)

    def label(self, name):
        assert name not in self.labels
        self.labels[name] = len(self.data)

    def fix(self, name, origin=None):
        self.fixups.append((len(self.data), name, len(self.data) + 4 if origin is None else origin))
        self.imm(0)

    def branch(self, name, cond=None):
        if cond is None:
            self.emit(0xE9)
        else:
            self.emit(0x0F, 0x80 | cond)
        self.fix(name)

    def call(self, name):
        self.emit(0xE8)
        self.fix(name)

    def addr(self, reg, name):
        self.emit(0xE8, 0, 0, 0, 0)  # call next instruction; PIC base
        origin = len(self.data)
        self.emit(0x58 + reg, 0x81, 0xC0 | reg)  # pop reg; add reg,imm32
        self.fix(name, origin)

    def mov(self, rd, rs):
        self.emit(0x89, 0xC0 | (rs << 3) | rd)

    def movi(self, reg, value):
        self.emit(0xB8 + reg)
        self.imm(value)

    def memory(self, opcode, reg, base, offset):
        self.emit(opcode, 0x80 | (reg << 3) | base)
        if base == ESP:
            self.emit(0x24)
        self.imm(offset)

    def load(self, reg, base, offset):
        self.memory(0x8B, reg, base, offset)

    def store(self, reg, base, offset):
        self.memory(0x89, reg, base, offset)

    def lea(self, reg, base, offset):
        self.memory(0x8D, reg, base, offset)

    def stack(self, amount, pop=False):
        self.emit(0x81, 0xC4 if pop else 0xEC)
        self.imm(amount)

    def push(self, value):
        self.emit(0x68)
        self.imm(value)

    def test(self, reg):
        self.emit(0x85, 0xC0 | (reg << 3) | reg)

    def cmp(self, first, second):
        self.emit(0x39, 0xC0 | (second << 3) | first)

    def syscall(self, number):
        self.movi(EAX, number)
        self.emit(0xCD, 0x80)

    def zero(self, reg):
        self.emit(0x31, 0xC0 | (reg << 3) | reg)

    def finish(self):
        import struct
        for at, name, origin in self.fixups:
            struct.pack_into("<i", self.data, at, self.labels[name] - origin)
        return bytes(self.data)


def x86_transport(c):
    name = "pg_call"
    c.label(name)
    c.emit(0x55, 0x89, 0xE5, 0x53, 0x56, 0x57)  # frame, save EBX ESI EDI
    c.stack(64)
    c.load(EAX, EBP, 8)
    c.store(EAX, ESP, 0)
    c.load(EDI, EBP, 12)
    for i in range(GLES_WORDS):
        c.load(EAX, EDI, i * 4)
        c.store(EAX, ESP, (i + 1) * 4)
    c.syscall(20)  # getpid
    c.store(EAX, ESP, 48)
    c.addr(ESI, "fd:cache")
    c.label("fd:retry")
    # cmpxchg8b with expected/replacement zero is an atomic load of the
    # packed {pid,fd+1} even with concurrent guest threads.
    for reg in (EAX, EDX, EBX, ECX):
        c.zero(reg)
    c.emit(0xF0, 0x0F, 0xC7, 0x0E)  # lock cmpxchg8b [esi]
    c.store(EAX, ESP, 52)
    c.store(EDX, ESP, 56)
    c.load(ECX, ESP, 48)
    c.cmp(EDX, ECX)
    c.branch("fd:open", 5)  # ne
    c.test(EAX)
    c.branch("fd:open", 4)  # z
    c.mov(EBX, EAX)
    c.emit(0x4B)  # dec ebx
    c.branch("fd:ioctl")
    c.label("fd:open")
    c.addr(EBX, "device")
    c.movi(ECX, 0x80002)
    c.zero(EDX)
    c.syscall(5)
    c.test(EAX)
    c.branch("fd:return", 8)  # s
    c.store(EAX, ESP, 60)
    c.mov(EBX, EAX)
    c.emit(0x43)  # inc ebx
    c.load(ECX, ESP, 48)
    c.load(EAX, ESP, 52)
    c.load(EDX, ESP, 56)
    c.emit(0xF0, 0x0F, 0xC7, 0x0E)
    c.branch("fd:lost", 5)
    c.test(EAX)
    c.branch("fd:new", 4)
    c.mov(EBX, EAX)
    c.emit(0x4B)
    c.syscall(6)  # close inherited descriptor
    c.label("fd:new")
    c.load(EBX, ESP, 60)
    c.branch("fd:ioctl")
    c.label("fd:lost")
    c.load(EBX, ESP, 60)
    c.syscall(6)
    c.branch("fd:retry")
    c.label("fd:ioctl")
    c.movi(ECX, GLES_IOCTL32)
    c.mov(EDX, ESP)
    c.syscall(54)
    c.test(EAX)
    c.branch("fd:return", 8)
    c.load(EAX, ESP, 4)
    c.label("fd:return")
    c.stack(64, pop=True)
    c.emit(0x5F, 0x5E, 0x5B, 0x5D, 0xC3)
    return (name, c.labels[name], len(c.data) - c.labels[name])


def x86_thunk(c, op, result, name, params):
    c.label(name)
    c.stack(52)
    word = 0
    for t in params:
        c.load(EAX, ESP, 56 + word * 4)
        if kind(t) == "byte":
            c.emit(0x0F, 0xB6, 0xC0)  # movzx eax,al
        c.store(EAX, ESP, word * 4)
        word += 1
        if kind(t) == "wide":
            c.load(EAX, ESP, 56 + word * 4)
            c.store(EAX, ESP, word * 4)
            word += 1
    assert word <= GLES_WORDS
    c.zero(EAX)
    for i in range(word, GLES_WORDS + 1):
        c.store(EAX, ESP, i * 4)
    pointer_output = name in ("glGetString", "glGetStringi", "glMapBufferRange")
    if pointer_output:
        if name == "glGetString":
            op, slot = GLES_STRING_ADDRESS, 2
        elif name == "glGetStringi":
            op, slot = GLES_STRING_INDEX_ADDRESS, 2
        else:
            slot = 4
        c.lea(EAX, ESP, 44)
        c.store(EAX, ESP, slot * 4)
    c.mov(EAX, ESP)
    c.emit(0x50)
    c.push(op)
    c.call("pg_call")
    c.stack(8, pop=True)
    if pointer_output:
        c.test(EAX)
        c.branch(name + ":failed", 5)
        c.load(EAX, ESP, 44)
        c.branch(name + ":return")
        c.label(name + ":failed")
        c.zero(EAX)
    elif result == "GLboolean":
        c.test(EAX)
        c.emit(0x0F, 0x9F, 0xC0, 0x0F, 0xB6, 0xC0)  # setg al; movzx eax,al
    elif result == "GLsync":
        c.test(EAX)
        c.branch(name + ":return", 15)
        c.zero(EAX)
    c.label(name + ":return")
    c.stack(52, pop=True)
    c.emit(0xC3)
    return (name, c.labels[name], len(c.data) - c.labels[name])


def x86_resolver(c, core):
    name = "pg_get_gl_proc"
    c.label(name)
    c.emit(0x53, 0x56, 0x57)
    c.load(EBX, ESP, 16)
    c.test(EBX)
    c.branch("proc:null", 4)
    for symbol in core:
        nxt, loop = "proc:next:" + symbol, "proc:loop:" + symbol
        c.mov(ESI, EBX)
        c.addr(EDI, "str:" + symbol)
        c.label(loop)
        c.emit(0x8A, 0x06, 0x3A, 0x07)  # mov al,[esi]; cmp al,[edi]
        c.branch(nxt, 5)
        c.emit(0x46, 0x47, 0x84, 0xC0)  # inc esi; inc edi; test al,al
        c.branch(loop, 5)
        c.addr(EAX, symbol)
        c.branch("proc:return")
        c.label(nxt)
    c.label("proc:null")
    c.zero(EAX)
    c.label("proc:return")
    c.emit(0x5F, 0x5E, 0x5B, 0xC3)
    return (name, c.labels[name], len(c.data) - c.labels[name])


def generate_gles(arch):
    inventory, core = entries()
    if arch == "aarch64":
        c, transport, thunk, resolver, bits = Arm(), arm_transport, arm_thunk, arm_resolver, 64
    else:
        assert arch == "i386"
        c, transport, thunk, resolver, bits = X86(), x86_transport, x86_thunk, x86_resolver, 32
    symbols = [transport(c)]
    symbols += [thunk(c, op, result, name, params) for op, result, name, params in inventory]
    symbols.append(resolver(c, core))
    for name in core:
        c.label("str:" + name)
        c.data += name.encode() + b"\0"
    c.label("device")
    c.data += b"/dev/podish-gles\0"
    data_at = rw_segment_offset(SONAMES[arch], len(c.data), symbols, bits)
    c.labels["fd:cache"] = data_at - text_offset(bits)
    return elf(SONAMES[arch], c.finish(), symbols, bits=bits, data=bytes(8), data_at=data_at)
