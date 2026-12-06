#!/usr/bin/env python3
"""Deterministic Vulkan/GLES guest ELF generator (Python stdlib only)."""
import argparse
import pathlib

from abi import (VULKAN, VULKAN_HAL, VULKAN_FULL, VULKAN_FULL_HAL, VULKAN_DEVICE, VULKAN_FRAME_WORDS,
                 VULKAN_REQUEST as REQUEST, VULKAN_SONAME as SONAME,
                 VULKAN_EXTENDED_FRAME_WORDS, VULKAN_EXTENDED_REQUEST, VULKAN_LONG_FRAME_WORDS, VULKAN_LONG_REQUEST,
                 VULKAN_HAL_SONAME, VULKAN_HAL_REQUEST, VULKAN_HAL_EXTENDED_REQUEST, VULKAN_HAL_LONG_REQUEST,
                 VULKAN_HAL_OPEN, VULKAN_HAL_CLOSE, VULKAN_RESOLVER_CHECK, VULKAN_HAL_DEVICE_SIZE,
                 VULKAN_HAL_FD_OFFSET, VULKAN_WRAPPER_FD_OFFSET, vulkan_dispatch_kind,
                 vulkan_argument_locations, vulkan_frame_words, vulkan_canonical_name,
                 VULKAN_PROMOTED_POLICY, VULKAN_PROMOTED_EXTENSIONS, VULKAN_PROMOTED_STRUCTURES)

DEVICE = "/dev/" + VULKAN_DEVICE


from elf import Code, elf, PAGE, pack, rw_segment_offset, text_offset

def emit_vulkan_arguments(c, name):
    locations = vulkan_argument_locations(name)
    frame_size = vulkan_frame_words(len(locations)) * 8
    stack_size = frame_size + 16
    c.emit(0xD10003FF | (stack_size << 10))  # sub sp,sp,#stack_size
    # word 0 opcode/result, words 1..6 args, word 7 descriptor;
    # extended/long frames append args at word 8 onward.
    slots = frame_size // 8 - 2
    for arg in range(slots):
        if arg >= len(locations):
            reg = 31
        else:
            kind, index = locations[arg]
            if kind == "x":
                reg = index
            elif kind == "stack":
                reg = 10
                c.load(reg, stack_size + index)
            else:
                reg = 10
                # fmov w10,sN or x10,dN, preserve bit pattern not numeric conversion.
                c.emit((0x1E260000 if kind == "s" else 0x9E660000) | (index << 5) | reg)
        c.store(reg, 8 * (arg + (1 if arg < 6 else 2)))
    return frame_size, stack_size


def thunks(hal=False, full=False):
    c = Code()
    symbols = []
    entries = (VULKAN_FULL_HAL if hal else VULKAN_FULL) if full else (VULKAN_HAL if hal else VULKAN)
    for name, op, argc, lifetime, _ in entries:
        c.label(name)
        if name in ("vkDestroyInstance", "vkDestroyDevice"):
            c.cbz(0, name + ":null", wide=True)
        frame_size, stack_size = emit_vulkan_arguments(c, name)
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
        elif hal:
            c.load(0, VULKAN_WRAPPER_FD_OFFSET, base=0, wide=False)
        else:
            c.copy(0, 0, False)  # lower 32 bits of opaque handle = guest fd
        c.store(0, 56)
        c.mov(1, (0xc0005057 if hal else 0xc0005056) | (frame_size << 16))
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
            c.store(0, frame_size)
            c.load(0, 56)
            c.svc(57)  # close
            c.load(0, frame_size)
        c.branch(name + ":return")
        c.label(name + ":error")
        c.mov(0, -3)
        c.label(name + ":return")
        c.emit(0x910003FF | (stack_size << 10))  # add sp,sp,#stack_size
        c.emit(0xD65F03C0)  # ret
        if name in ("vkDestroyInstance", "vkDestroyDevice"):
            c.label(name + ":null")
            c.emit(0xD65F03C0)
        symbols.append((name, c.labels[name], len(c.data) - c.labels[name]))

    # Resolve only addresses inside this guest ELF. No host function pointers
    # are ever transmitted. Both personalities use compact binary search.
    for name in ("vkGetInstanceProcAddr", "vkGetDeviceProcAddr"):
        resolver(c, symbols, name, entries, hal, full)
    for symbol, _, _ in sorted(symbols):
        c.literal("str:" + symbol, symbol.encode() + b"\0")
    resolver_table(c, entries, full)
    c.literal("device", DEVICE.encode() + b"\0")
    if hal:
        return hal_image(c)
    return c.finish(), symbols


def hal_open_close(c):
    # hw_module_t::methods.open(module, "vk0", out). Verify local module
    # identity and the device ID in guest code before opening a descriptor.
    c.label("hal_open")
    for reg in (0, 1, 2):
        c.cbz(reg, "hal_open:invalid", wide=True)
    c.adr(9, "HMI")
    c.emit(0xEB09001F)  # cmp x0,x9
    c.cond(1, "hal_open:invalid")
    for offset, expected in enumerate(b"vk0\0"):
        c.emit(0x39400029 | (offset << 10))  # ldrb w9,[x1,#offset]
        c.emit(0x7100013F | (expected << 10))  # cmp w9,#expected
        c.cond(1, "hal_open:invalid")
    c.emit(0xD10143FF)  # sub sp,sp,#80
    for i in range(6):
        c.store(i if i < 3 else 31, 8*(i+1))
    c.mov(9, VULKAN_HAL_OPEN); c.store(9, 0)
    c.mov(0, -100); c.adr(1, "device"); c.mov(2, 0x80002); c.mov(3, 0); c.svc(56)
    c.emit(0x7100001F); c.cond(11, "hal_open:return")  # openat error
    c.store(0, 56); c.mov(1, VULKAN_HAL_REQUEST); c.emit(0x910003E2); c.svc(29)
    c.cbz(0, "hal_open:close", nonzero=True)
    c.load(0, 0); c.cbz(0, "hal_open:close", nonzero=True)
    # Host allocated a guest-owned public hwvulkan_device_t. Fill only
    # guest ELF addresses, from our own labels, without a host pointer.
    c.load(10, 24); c.load(11, 0, base=10)
    for off, label in ((8, "HMI"), (112, "hal_close"), (120, "vkEnumerateInstanceExtensionProperties"),
                       (128, "vkCreateInstance"), (136, "vkGetInstanceProcAddr")):
        c.adr(12, label); c.store(12, off, base=11)
    c.branch("hal_open:return")
    c.label("hal_open:close")
    c.store(0, 64); c.load(0, 56); c.svc(57); c.load(0, 64)
    c.label("hal_open:return")
    c.emit(0x910143FF); c.emit(0xD65F03C0)
    c.label("hal_open:invalid"); c.mov(0, -22); c.emit(0xD65F03C0)

    c.label("hal_close")
    c.cbz(0, "hal_close:invalid", wide=True)
    c.emit(0xD10143FF)
    c.store(0, 8)
    for i in range(2, 7): c.store(31, i*8)
    c.mov(9, VULKAN_HAL_CLOSE); c.store(9, 0)
    c.load(0, VULKAN_HAL_FD_OFFSET, base=0, wide=False)
    c.store(0, 56); c.mov(1, VULKAN_HAL_REQUEST); c.emit(0x910003E2); c.svc(29)
    c.cbz(0, "hal_close:return", nonzero=True)
    c.load(0, 0); c.cbz(0, "hal_close:return", nonzero=True)
    c.load(0, 56); c.svc(57)
    c.label("hal_close:return"); c.emit(0x910143FF); c.emit(0xD65F03C0)
    c.label("hal_close:invalid"); c.mov(0, -22); c.emit(0xD65F03C0)


def hal_image(c):
    hal_open_close(c)
    c.literal("hal:id", b"vulkan\0")
    c.literal("hal:name", b"Podish experimental Vulkan HAL\0")
    c.literal("hal:author", b"Podish\0")
    # Android LP64: hw_module_t/hwvulkan_module_t 248 bytes; method table
    # follows in RW data. HMI is the only exported symbol, as in Mesa HAL.
    data = pack("IHH", 0x48574d54, 1, 0x100) + bytes(248)
    objects = (("HMI", 0, 248),)
    rw_at = rw_segment_offset(VULKAN_HAL_SONAME, len(c.data), objects, 64, 5)
    c.labels["HMI"] = rw_at - text_offset(64)
    def va(label): return text_offset(64) + c.labels[label]
    relatives = ((8, va("hal:id")), (16, va("hal:name")), (24, va("hal:author")),
                 (32, rw_at + 248), (248, va("hal_open")))
    return elf(VULKAN_HAL_SONAME, c.finish(), (), data=data, data_at=rw_at,
               objects=objects, relatives=relatives)


def resolver_check(c, op, hal, device, failure):
    # Only after a local approved symbol matches; send numeric operation and
    # routing handle to authoritative host, never a guest symbol pointer.
    c.emit(0xD10103FF)  # sub sp,sp,#64
    c.store(0, 8)
    c.mov(9, VULKAN_RESOLVER_CHECK)
    c.store(9, 0)
    c.copy(9, op)
    c.store(9, 16)
    c.mov(9, int(device))
    c.store(9, 24)
    for off in (32, 40, 48):
        c.store(31, off)
    if hal:
        c.load(0, VULKAN_WRAPPER_FD_OFFSET, base=0, wide=False)
    else:
        c.copy(0, 0, False)
    c.store(0, 56)
    c.mov(1, VULKAN_HAL_REQUEST if hal else REQUEST)
    c.emit(0x910003E2)  # mov x2,sp
    c.svc(29)
    c.load(9, 0)
    c.emit(0x910103FF)  # add sp,sp,#64
    c.cbz(0, failure, nonzero=True)
    c.cbz(9, failure, wide=True, nonzero=True)


def resolver_rows(entries, full):
    rows = []
    for symbol, op, _, _, scope in (*entries, ("vkGetInstanceProcAddr", 0, 2, "", "global"),
                                     ("vkGetDeviceProcAddr", 0, 2, "", "device")):
        check = bool(op and scope != "global" and (full or symbol in VULKAN_PROMOTED_EXTENSIONS))
        flags = (1 if scope == "global" else 2 if scope == "device" else 0) | (4 if check else 0)
        rows.append((symbol, op, flags))
    return sorted(rows)


def resolver_table(c, entries, full):
    # Entry: two signed offsets relative to table, opcode, scope/check flags.
    c.label("resolver_table")
    base = c.labels["resolver_table"]
    for symbol, op, flags in resolver_rows(entries, full):
        c.data += pack("iiII", c.labels["str:" + symbol] - base,
                       c.labels[symbol] - base, op, flags)


def resolver(c, symbols, name, entries, hal, full):
    c.label(name)
    def label(s): return name + ":" + s
    null = label("null")
    c.cbz(1, null, wide=True)
    device = name == "vkGetDeviceProcAddr"
    if device:
        c.cbz(0, null, wide=True)
    c.adr(10, "resolver_table")
    c.mov(2, 0)  # low inclusive
    c.mov(3, len(resolver_rows(entries, full)))  # high exclusive
    c.label(label("search"))
    c.emit(0x6B03005F)  # cmp w2,w3
    c.cond(2, null)  # hs
    c.emit(0x0B030044)  # add w4,w2,w3
    c.emit(0x53017C84)  # lsr w4,w4,#1
    c.emit(0x8B041145)  # add x5,x10,x4,lsl #4
    c.emit(0xB98000A6)  # ldrsw x6,[x5]
    c.emit(0x8B060146)  # add x6,x10,x6
    c.copy(7, 1)
    c.label(label("compare"))
    c.emit(0x384014E8)  # ldrb w8,[x7],#1
    c.emit(0x384014C9)  # ldrb w9,[x6],#1
    c.emit(0x6B09011F)  # cmp w8,w9
    c.cond(3, label("lower"))  # lo
    c.cond(8, label("higher"))  # hi
    c.cbz(8, label("compare"), nonzero=True)
    c.load(11, 12, base=5, wide=False)
    if device:
        c.emit(0x721F017F)  # tst w11,#2
        c.cond(0, null)
    else:
        c.emit(0x7200017F)  # tst w11,#1
        c.cond(1, label("address"))
        c.cbz(0, null, wide=True)
    c.label(label("address"))
    c.emit(0xB98004AC)  # ldrsw x12,[x5,#4]
    c.emit(0x8B0C014C)  # add x12,x10,x12
    c.emit(0x721E017F)  # tst w11,#4
    c.cond(0, label("return"))
    c.load(13, 8, base=5, wide=False)
    # Save the local code address across the ioctl; never send it to host.
    c.emit(0xD10043FF)  # sub sp,sp,#16
    c.store(12, 0)
    resolver_check(c, 13, hal, device, label("check_failed"))
    c.load(12, 0)
    c.emit(0x910043FF)  # add sp,sp,#16
    c.label(label("return"))
    c.copy(0, 12)
    c.emit(0xD65F03C0)
    c.label(label("check_failed"))
    c.emit(0x910043FF)
    c.branch(null)
    c.label(label("lower"))
    c.copy(3, 4, False)
    c.branch(label("search"))
    c.label(label("higher"))
    c.emit(0x11000482)  # add w2,w4,#1
    c.branch(label("search"))
    c.label(null)
    c.mov(0, 0)
    c.emit(0xD65F03C0)
    symbols.append((name, c.labels[name], len(c.data) - c.labels[name]))


def write_if_changed(path, content):
    path.parent.mkdir(parents=True, exist_ok=True)
    if not path.exists() or path.read_bytes() != content:
        path.write_bytes(content)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=pathlib.Path)
    parser.add_argument("--host", type=pathlib.Path, help="emit matching C# wire constants")
    parser.add_argument("--full", action="store_true", help="emit the milestone-1 full Vulkan wire personality")
    parser.add_argument("--passthrough-host", type=pathlib.Path, help="emit full lightweight host generated code")
    parser.add_argument("--hal", action="store_true", help="emit experimental AArch64 Vulkan HAL personality")
    parser.add_argument("--gles", choices=("i386", "aarch64"), help="generate the selected GLES core library")
    args = parser.parse_args()
    if args.hal:
        if args.gles or args.host:
            parser.error("--hal emits a separate guest resource only")
        write_if_changed(args.output, thunks(hal=True, full=args.full))
        return
    if args.gles:
        from gles import generate_gles, SONAMES
        from abi import GLES_STRING_ADDRESS, GLES_STRING_INDEX_ADDRESS, GLES_IOCTL32, GLES_IOCTL64, GLES_WORDS
        write_if_changed(args.output, generate_gles(args.gles))
        if args.host:
            source = ("// Generated by graphics/bridge/generate.py.\n"
                      "namespace Podish.Core.Graphics;\n"
                      "public static class GeneratedGlesAbi\n{\n"
                      f"    public const int StringAddress = {GLES_STRING_ADDRESS};\n"
                      f"    public const int StringIndexAddress = {GLES_STRING_INDEX_ADDRESS};\n"
                      f"    public const uint Ioctl32 = 0x{GLES_IOCTL32:08x};\n"
                      f"    public const uint Ioctl64 = 0x{GLES_IOCTL64:08x};\n"
                      f"    public const int ArgumentWords = {GLES_WORDS};\n"
                      f'    public const string I386Soname = "{SONAMES["i386"]}";\n'
                      f'    public const string Aarch64Soname = "{SONAMES["aarch64"]}";\n'
                      "}\n")
            write_if_changed(args.host, source.encode("utf-8"))
        return
    write_if_changed(args.output, elf(SONAME, *thunks(full=args.full)))
    if args.passthrough_host:
        from vulkan_codegen import generate_host
        write_if_changed(args.passthrough_host, generate_host().encode("utf-8"))
    if args.host:
        source = ("// Generated by graphics/bridge/generate.py.\n"
                  "namespace Podish.Core.Graphics;\n"
                  "internal static class DirectVulkanAbi\n{\n"
                  f"    internal const string Device = \"{VULKAN_DEVICE}\";\n"
                  f"    internal const string Soname = \"{SONAME}\";\n"
                  f"    internal const uint Request = 0x{REQUEST:08x};\n"
                  f"    internal const int FrameWords = {VULKAN_FRAME_WORDS};\n"
                  f"    internal const uint ExtendedRequest = 0x{VULKAN_EXTENDED_REQUEST:08x};\n"
                  f"    internal const int ExtendedFrameWords = {VULKAN_EXTENDED_FRAME_WORDS};\n"
                  f"    internal const uint LongRequest = 0x{VULKAN_LONG_REQUEST:08x};\n"
                  f"    internal const int LongFrameWords = {VULKAN_LONG_FRAME_WORDS};\n"
                  f'    internal const string HalSoname = "{VULKAN_HAL_SONAME}";\n'
                  f"    internal const uint HalRequest = 0x{VULKAN_HAL_REQUEST:08x};\n"
                  f"    internal const uint HalExtendedRequest = 0x{VULKAN_HAL_EXTENDED_REQUEST:08x};\n"
                  f"    internal const uint HalLongRequest = 0x{VULKAN_HAL_LONG_REQUEST:08x};\n"
                  f"    internal const ulong HalOpen = {VULKAN_HAL_OPEN};\n"
                  f"    internal const ulong HalClose = {VULKAN_HAL_CLOSE};\n"
                  f"    internal const ulong ResolverCheck = {VULKAN_RESOLVER_CHECK};\n"
                  "    internal static uint RequiredExtension(ulong operation) => operation switch\n    {\n" +
                  "".join(f"        {op} => {bit}u,\n" for _, op, bit, _ in VULKAN_PROMOTED_POLICY) +
                  "        _ => 0\n    };\n"
                  "    internal static int StructureSize(DirectVulkanStruct type) => type switch\n    {\n" +
                  "".join(f"        DirectVulkanStruct.{name[2:]} => {size},\n" for name, _, size in VULKAN_PROMOTED_STRUCTURES) +
                  "        _ => 0\n    };\n"
                  f"    internal const int HalDeviceSize = {VULKAN_HAL_DEVICE_SIZE};\n"
                  f"    internal const int HalFdOffset = {VULKAN_HAL_FD_OFFSET};\n"
                  f"    internal const int WrapperFdOffset = {VULKAN_WRAPPER_FD_OFFSET};\n"
                  "    internal static int ExpectedFrameWords(ulong operation) => operation switch\n    {\n" +
                  "".join(f"        {op} => {vulkan_frame_words(argc)},\n" for _, op, argc, *_ in VULKAN_HAL if argc > 6) +
                  "        _ => FrameWords\n    };\n"
                  "    internal static int RequestWords(uint request) => request switch\n    {\n"
                  "        Request or HalRequest => FrameWords,\n"
                  "        ExtendedRequest or HalExtendedRequest => ExtendedFrameWords,\n"
                  "        LongRequest or HalLongRequest => LongFrameWords,\n"
                  "        _ => 0\n    };\n"
                  "    internal static DirectVulkanDispatchKind HalDispatchKind(ulong operation) => operation switch\n    {\n" +
                  "".join(f"        {op} => DirectVulkanDispatchKind.{vulkan_dispatch_kind(entry)},\n"
                          for entry in VULKAN_HAL for op in (entry[1],) if vulkan_dispatch_kind(entry) != "None") +
                  "        _ => DirectVulkanDispatchKind.None\n    };\n"
                  "}\n"
                  "internal enum DirectVulkanDispatchKind : byte { None, Instance, PhysicalDevice, Device, Queue, CommandBuffer }\n"
                  "internal enum DirectVulkanStruct : uint\n{\n" +
                  "".join(f"    {name[2:]} = {stype},\n" for name, stype, _ in VULKAN_PROMOTED_STRUCTURES) +
                  "}\n"
                  "internal enum DirectVulkanOperation : ulong\n{\n" +
                  "".join(f"    {vulkan_canonical_name(name)[2:]} = {op},\n" for name, op, *_ in VULKAN_HAL) +
                  "}\n")
        write_if_changed(args.host, source.encode("utf-8"))


if __name__ == "__main__":
    main()
