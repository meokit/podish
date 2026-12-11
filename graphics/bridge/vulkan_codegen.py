"""Compiler-independent Vulkan bridge metadata and LP64 layout engine."""
from dataclasses import dataclass
from functools import lru_cache
import json
from pathlib import Path

REGISTRY = json.loads(Path(__file__).with_name("vulkan_registry.json").read_text())
STRUCTURES = REGISTRY["structures"]
TYPES = REGISTRY["types"]


@dataclass(frozen=True)
class AbiProfile:
    name: str
    pointer_size: int = 8
    pointer_align: int = 8
    int64_align: int = 8
    handle_size: int = 8


GUEST = AbiProfile("aarch64-lp64")
HOST = AbiProfile("arm64-darwin-lp64")


def align(value, alignment):
    return (value + alignment - 1) // alignment * alignment


def enum_value(name, table):
    value = table[name]
    if isinstance(value, dict):
        return enum_value(value["alias"], table)
    return value


def dimension(value):
    return int(value) if value.isdecimal() else int(enum_value(value, REGISTRY["constants"]))


@dataclass(frozen=True)
class Field:
    name: str
    offset: int
    size: int
    align: int
    bit_offset: int | None = None


@dataclass(frozen=True)
class Layout:
    size: int
    align: int
    fields: tuple[Field, ...]


@lru_cache(None)
def scalar_layout(name, profile):
    primitives = {"char": 1, "int8_t": 1, "uint8_t": 1, "int16_t": 2, "uint16_t": 2,
                  "int": 4, "int32_t": 4, "uint32_t": 4, "float": 4,
                  "int64_t": 8, "uint64_t": 8, "double": 8}
    if name == "size_t":
        return profile.pointer_size, profile.pointer_align
    if name in primitives:
        size = primitives[name]
        return size, profile.int64_align if size == 8 else size
    if name in STRUCTURES:
        result = layout(name, profile)
        return result.size, result.align
    t = TYPES[name]
    if t["alias"]:
        return scalar_layout(t["alias"], profile)
    if t["category"] == "funcpointer" or (t["category"] == "handle" and t["dispatchable"]):
        return profile.pointer_size, profile.pointer_align
    if t["category"] == "handle":
        return profile.handle_size, profile.int64_align
    if t["category"] == "enum":
        return (8, profile.int64_align) if t["bitwidth"] == 64 else (4, 4)
    if t["category"] in ("basetype", "bitmask"):
        return scalar_layout(t["base"], profile)
    raise ValueError(f"Unsupported by-value type {name}: {t}")


@lru_cache(None)
def layout(name, profile=GUEST):
    struct = STRUCTURES[name]
    if "alias" in struct:
        return layout(struct["alias"], profile)
    fields = []
    size, alignment = 0, 1
    bits_used, bit_unit = 0, None
    for member in struct["members"]:
        if member["pointer"]:
            width, a = profile.pointer_size, profile.pointer_align
        else:
            width, a = scalar_layout(member["type"], profile)
        for extent in member["array"]:
            width *= dimension(extent)
        alignment = max(alignment, a)
        bitwidth = member["bitwidth"]
        bit_offset = None
        if struct["category"] == "union":
            offset = 0
            size = max(size, width)
        elif bitwidth is not None:
            if bit_unit != (width, a) or bits_used + bitwidth > width * 8:
                bits_used, bit_unit = 0, (width, a)
                size = align(size, a) + width
            offset, bit_offset = size - width, bits_used
            bits_used += bitwidth
        else:
            bits_used, bit_unit = 0, None
            offset = align(size, a)
            size = offset + width
        fields.append(Field(member["name"], offset, width, a, bit_offset))
    return Layout(align(size, alignment), alignment, tuple(fields))


def canonical_structure(name):
    while "alias" in STRUCTURES[name]:
        name = STRUCTURES[name]["alias"]
    return name


def stype(name):
    for member in STRUCTURES[canonical_structure(name)]["members"]:
        if member["name"] == "sType" and member["values"]:
            return enum_value(member["values"], REGISTRY["enums"]["VkStructureType"])
    return None


# Canonical operations requiring bridge-specific ABI or lifecycle handling.
# Aliases inherit this classification. ProcAddr is resolved entirely in ELF.
MANUAL_OVERRIDE_COMMANDS = frozenset("""
vkCreateInstance vkDestroyInstance vkCreateDevice vkDestroyDevice
vkAllocateMemory vkFreeMemory vkMapMemory vkMapMemory2 vkUnmapMemory vkUnmapMemory2
vkFlushMappedMemoryRanges vkInvalidateMappedMemoryRanges
vkWaitForFences vkWaitSemaphores vkQueueWaitIdle vkDeviceWaitIdle
vkCreateImage vkCreateDescriptorUpdateTemplate vkUpdateDescriptorSetWithTemplate
vkCmdPushConstants vkCmdUpdateBuffer vkGetQueryPoolResults vkGetPipelineCacheData vkCreatePipelineCache
vkGetSwapchainGrallocUsageANDROID vkGetSwapchainGrallocUsage2ANDROID
vkAcquireImageANDROID vkQueueSignalReleaseImageANDROID
""".split())


def canonical_type(name):
    while name in TYPES and TYPES[name]["alias"]:
        name = TYPES[name]["alias"]
    return name


def element_kind(type_name):
    typ = canonical_type(type_name)
    category = TYPES.get(typ, {}).get("category")
    if category == "handle":
        return "Handle"
    if category == "funcpointer":
        return "Callback"
    if typ in STRUCTURES and not pod(typ):
        return "Aggregate"
    return "Pod"


def field_kind(member):
    if member["name"] == "pNext":
        return "Chain"
    if member["pointer"]:
        return "Pointer"
    return element_kind(member["type"])


@lru_cache(None)
def pod(name):
    return all(field_kind(m) == "Pod" for m in STRUCTURES[canonical_structure(name)]["members"])


def cs(value):
    return "null" if value is None else json.dumps(value, ensure_ascii=True)


def cs_array(values):
    return "new string[] {" + ", ".join(cs(v) for v in values) + "}"


def cs_bool(value):
    return str(bool(value)).lower()


def native_type(member):
    typ = canonical_type(member["type"])
    if member["pointer"] or member["array"]:
        return "nint"
    category = TYPES.get(typ, {}).get("category")
    if category in ("handle", "funcpointer"):
        return "nint"
    if typ == "float":
        return "float"
    if typ == "double":
        return "double"
    if typ == "void":
        return "void"
    if typ in ("int", "int32_t") or typ == "VkResult":
        return "int"
    return "ulong" if scalar_layout(typ, HOST)[0] == 8 else "uint"


def native_arg(typ, index):
    arg = f"a[{index}]"
    if typ == "float":
        return f"BitConverter.UInt32BitsToSingle((uint){arg})"
    if typ == "double":
        return f"BitConverter.UInt64BitsToDouble({arg})"
    return f"unchecked(({typ}){arg})"


def origins(name, kind):
    return ([v for v, core in REGISTRY["core"].items() if name in core[kind]],
            [e for e, ext in REGISTRY["extensions"].items() if name in ext[kind]])


def availability(name, kind):
    core, _ = origins(name, kind)
    terms = ["VK_VERSION_" + v.replace(".", "_") for v in core]
    for extension, ext in REGISTRY["extensions"].items():
        for req in ext["requirements"]:
            if name in req[kind]:
                terms.append(extension + ("+(" + req["depends"] + ")" if req["depends"] else ""))
    return sorted(set(terms))


def generate_host():
    # Allow import both through generate.py and as a standalone script.
    from abi import VULKAN_FULL_HAL, vulkan_frame_words, vulkan_dispatch_kind
    lines = ["""// Generated by graphics/bridge/vulkan_codegen.py. Do not edit.
#nullable enable
using System;
using System.Collections.Generic;
namespace Podish.Core.Graphics;

internal static unsafe class PassthroughVulkanGenerated
{
    internal enum FieldKind { Pod, Handle, Pointer, Aggregate, Chain, Callback }
    internal enum Operation : uint
    {"""]
    for name, op, *_ in VULKAN_FULL_HAL:
        lines.append(f"        {name[2:]} = {op},")
    lines.append("""    }
    internal sealed record Field(string Name, string Type, int Offset, int Size, int PointerDepth,
        bool Const, string? Length, string? AltLength, string[] Dimensions, FieldKind Kind,
        int ElementSize, int ElementAlign, FieldKind ElementKind,
        string? Optional, string? Selector, string? Selection, int? BitWidth, int? BitOffset);
    internal sealed record Aggregate(string Name, int Size, int Align, bool Pod, bool Union,
        bool ReturnedOnly, int? SType, string[] Extends, string[] Core, string[] Extensions, string[] Availability, Field[] Fields);
    internal sealed record TypeShape(string Canonical, int Size, int Align, FieldKind Kind, bool Dispatchable);
    internal sealed record Parameter(string Name, string Type, int PointerDepth, bool Const,
        string? Length, string? AltLength, string[] Dimensions, string? Optional, FieldKind Kind);
    internal sealed record Command(Operation Op, string Name, string Canonical, string ReturnType,
        int FrameWords, string Dispatch, string Scope, string Lifetime, string[] Core, string[] Extensions, string[] Availability,
        bool Manual, Parameter[] Parameters);
    internal sealed record Extension(string Name, int SpecVersion, string Scope, string Depends,
        string? PromotedTo, bool Private);

    internal static readonly Dictionary<Operation, Command> Commands = new()
    {""")
    for name, op, argc, lifetime, scope in VULKAN_FULL_HAL:
        canonical = REGISTRY["aliases"].get(name, name)
        core, exts = origins(name, "commands")
        params = REGISTRY["parameters"][name]
        lines.append(f"        [Operation.{name[2:]}] = new(Operation.{name[2:]}, {cs(name)}, {cs(canonical)}, {cs(REGISTRY['commands'][name][0])}, {vulkan_frame_words(argc)}, {cs(vulkan_dispatch_kind((name,op,argc,lifetime,scope)))}, {cs(scope)}, {cs(lifetime)}, {cs_array(core)}, {cs_array(exts)}, {cs_array(availability(name, 'commands'))}, {cs_bool(canonical in MANUAL_OVERRIDE_COMMANDS)}, new Parameter[] {{")
        for m in params:
            lines.append(f"            new({cs(m['name'])}, {cs(m['type'])}, {m['pointer']}, {cs_bool(m['const'])}, {cs(m['len'])}, {cs(m['altlen'])}, {cs_array(m['array'])}, {cs(m['optional'])}, FieldKind.{field_kind(m)}),")
        lines.append("        }),")
    lines.append("    };\n    internal static readonly Dictionary<string, TypeShape> TypeShapes = new(StringComparer.Ordinal)\n    {")
    used_types = {m["type"] for n, *_ in VULKAN_FULL_HAL for m in REGISTRY["parameters"][n]}
    used_types |= {m["type"] for struct in STRUCTURES.values() for m in struct.get("members", [])}
    for typ in sorted(used_types):
        canonical = canonical_type(typ)
        size, alignment = (1, 1) if typ == "void" else scalar_layout(typ, HOST)
        dispatchable = TYPES.get(canonical, {}).get("dispatchable", False)
        lines.append(f"        [{cs(typ)}] = new({cs(canonical)}, {size}, {alignment}, FieldKind.{element_kind(typ)}, {cs_bool(dispatchable)}),")
    lines.append("    };\n    internal static readonly Dictionary<string, Extension> Extensions = new(StringComparer.Ordinal)\n    {")
    for name, ext in REGISTRY["extensions"].items():
        lines.append(f"        [{cs(name)}] = new({cs(name)}, {ext['specVersion']}, {cs(ext['type'])}, {cs(ext['depends'])}, {cs(ext['promotedto'])}, {cs_bool(ext['private'])}),")
    lines.append("    };")
    lines.append(f"    internal static readonly HashSet<string> Blacklist = new({cs_array(REGISTRY['blacklist'])}, StringComparer.Ordinal);")
    lines.append("    internal static readonly Dictionary<string, Aggregate> Structures = new(StringComparer.Ordinal)\n    {")
    for name in STRUCTURES:
        if canonical_structure(name) != name:
            continue
        g = layout(name, GUEST)
        assert g == layout(name, HOST), name
        meta = STRUCTURES[name]
        core, exts = origins(name, "types")
        aliases = [a for a in STRUCTURES if a != name and canonical_structure(a) == name]
        for alias in aliases:
            c, e = origins(alias, "types")
            core += c
            exts += e
        st = stype(name)
        requires = sorted({req for n in [name, *aliases] for req in availability(n, "types")})
        lines.append(f"        [{cs(name)}] = new({cs(name)}, {g.size}, {g.align}, {cs_bool(pod(name))}, {cs_bool(meta['category']=='union')}, {cs_bool(meta['returnedonly'])}, {st if st is not None else 'null'}, {cs_array(meta['extends'])}, {cs_array(sorted(set(core)))}, {cs_array(sorted(set(exts)))}, {cs_array(requires)}, new Field[] {{")
        for m, f in zip(meta["members"], g.fields):
            esize, ealign = (1, 1) if m["type"] == "void" else scalar_layout(m["type"], HOST)
            lines.append(f"            new({cs(m['name'])}, {cs(m['type'])}, {f.offset}, {f.size}, {m['pointer']}, {cs_bool(m['const'])}, {cs(m['len'])}, {cs(m['altlen'])}, {cs_array(m['array'])}, FieldKind.{field_kind(m)}, {esize}, {ealign}, FieldKind.{element_kind(m['type'])}, {cs(m['optional'])}, {cs(m['selector'])}, {cs(m['selection'])}, {m['bitwidth'] if m['bitwidth'] is not None else 'null'}, {f.bit_offset if f.bit_offset is not None else 'null'}),")
        lines.append("        }),")
    lines.append("    };\n    internal static readonly Dictionary<string, string> StructureAliases = new(StringComparer.Ordinal)\n    {")
    for name in STRUCTURES:
        if canonical_structure(name) != name:
            lines.append(f"        [{cs(name)}] = {cs(canonical_structure(name))},")
    lines.append("""    };
    internal static Aggregate Layout(string name) =>
        Structures[StructureAliases.TryGetValue(name, out var canonical) ? canonical : name];

    internal static readonly Dictionary<int, Aggregate> STypes = BuildSTypes();
    private static Dictionary<int, Aggregate> BuildSTypes()
    {
        var values = new Dictionary<int, Aggregate>();
        foreach (var s in Structures.Values)
            if (s.SType is int t) values.Add(t, s);
        return values;
    }

    internal static bool Available(string[] alternatives, Func<string, bool> enabled)
    {
        foreach (var expression in alternatives)
            if (DependenciesSatisfied(expression, enabled)) return true;
        return false;
    }

    // Registry dependency grammar: '+' (AND) binds more tightly than ',' (OR).
    internal static bool DependenciesSatisfied(string expression, Func<string, bool> enabled)
    {
        if (expression.Length == 0) return true;
        int i = 0;
        bool Atom()
        {
            if (i < expression.Length && expression[i] == '(')
            {
                i++;
                bool value = Or();
                if (i >= expression.Length || expression[i++] != ')') throw new FormatException(expression);
                return value;
            }
            int start = i;
            while (i < expression.Length && (char.IsAsciiLetterOrDigit(expression[i]) || expression[i] == '_' || expression[i] == ':')) i++;
            if (i == start) throw new FormatException(expression);
            return enabled(expression[start..i]);
        }
        bool And()
        {
            bool value = Atom();
            while (i < expression.Length && expression[i] == '+') { i++; value &= Atom(); }
            return value;
        }
        bool Or()
        {
            bool value = And();
            while (i < expression.Length && expression[i] == ',') { i++; value |= And(); }
            return value;
        }
        bool result = Or();
        if (i != expression.Length) throw new FormatException(expression);
        return result;
    }

    // The runtime supplies memory ownership, typed handle mapping, and the
    // few context-dependent lengths/selectors not expressible as a local
    // field count. All pointer storage is allocated and paired by the runtime.
    internal readonly record struct PointerPair(ulong Guest, nint Host, int Capacity);
    internal interface IFieldTranslator
    {
        void Read(ulong guest, Span<byte> destination);
        void Write(ulong guest, ReadOnlySpan<byte> source);
        nint Allocate(int bytes, int alignment);
        ulong MapHandle(string type, ulong value, bool output);
        bool FieldActive(Aggregate layout, Field field, ulong guest, nint host, bool output);
        // False when preparing a write-only output field; counts and sType
        // still need to be seeded. Nested extensible outputs seed their own
        // headers/arrays through this same policy.
        bool ReadInput(Aggregate layout, Field field, ulong guest, nint host) => true;
        int ResolveCount(Aggregate layout, Field field, int level, ulong guest, nint host, bool output);
        void RememberPointer(ulong guestSlot, PointerPair pair);
        PointerPair PreparedPointer(ulong guestSlot);
        void TranslateChain(Aggregate layout, ulong guest, nint host, bool output);
        void BeforeOutput(Aggregate layout, nint host) { }
        void RememberOutputField(Aggregate layout, Field field, ulong guest, nint host) { }
        void AfterInput(Aggregate layout, nint host) { }
    }

    internal static void MarshalIn(IFieldTranslator translator, Aggregate layout, ulong guest, nint host) =>
        Marshal(translator, layout, guest, host, false);
    internal static void MarshalOut(IFieldTranslator translator, Aggregate layout, ulong guest, nint host) =>
        Marshal(translator, layout, guest, host, true);

    private static void Marshal(IFieldTranslator translator, Aggregate layout, ulong guest, nint host, bool output, bool translateChain = true)
    {
        if (output) translator.BeforeOutput(layout, host);
        var buffer = new Span<byte>((void*)host, layout.Size);
        if (layout.Pod)
        {
            if (output) translator.Write(guest, buffer);
            else { translator.Read(guest, buffer); translator.AfterInput(layout, host); }
            return;
        }
        if (layout.Union) throw new NotSupportedException("Union requires selection: " + layout.Name);
        if (!output) buffer.Clear();
        foreach (var field in layout.Fields)
        {
            ulong address = checked(guest + (ulong)field.Offset);
            if (field.Kind == FieldKind.Chain)
            {
                if (translateChain) translator.TranslateChain(layout, guest, host, output);
                continue;
            }
            if (field.Kind == FieldKind.Pod)
            {
                var slice = buffer.Slice(field.Offset, field.Size);
                if (output) translator.Write(address, slice);
                else if (field.Name == "sType" || translator.ReadInput(layout, field, guest, host))
                    translator.Read(address, slice);
                continue;
            }
            if (!translator.FieldActive(layout, field, guest, host, output)) continue;
            if (field.Kind == FieldKind.Pointer)
            {
                if (!output || !field.Const)
                    MarshalPointer(translator, layout, field, guest, host, address, host + field.Offset, 0, output);
                if (!output && !field.Const)
                    translator.RememberOutputField(layout, field, guest, host);
            }
            else if (output || translator.ReadInput(layout, field, guest, host) || field.ElementKind == FieldKind.Aggregate)
                MarshalElements(translator, field, address, host + field.Offset,
                    field.Size / field.ElementSize, output);
        }
        if (!output) translator.AfterInput(layout, host);
    }

    private static ulong ReadWord(IFieldTranslator translator, ulong guest)
    {
        Span<byte> bytes = stackalloc byte[8];
        translator.Read(guest, bytes);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    private static void WriteWord(IFieldTranslator translator, ulong guest, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        translator.Write(guest, bytes);
    }

    private static int Count(IFieldTranslator translator, Aggregate layout, Field field, int level,
        ulong guest, nint host, ulong target, bool output)
    {
        var lengths = (field.AltLength ?? field.Length)?.Split(',');
        string? length = lengths != null && level < lengths.Length ? lengths[level] : null;
        if (length == "null-terminated" && !output)
        {
            if (field.Type != "char") throw new NotSupportedException("Non-character string");
            Span<byte> b = stackalloc byte[1];
            // Bound scanning independently from the allocation budget.
            for (int i = 0; i < 1024 * 1024; i++)
            {
                translator.Read(checked(target + (ulong)i), b);
                if (b[0] == 0) return i + 1;
            }
            throw new ArgumentException("Unterminated Vulkan string");
        }
        if (length == null && field.Type != "void") return 1;
        if (length != null && int.TryParse(length, out int constant)) return constant;
        string? countName = length;
        int add = 0, divisor = 1;
        if (length == "codeSize / 4") { countName = "codeSize"; divisor = 4; }
        else if (length == "(rasterizationSamples + 31) / 32")
        { countName = "rasterizationSamples"; add = 31; divisor = 32; }
        foreach (var count in layout.Fields)
        {
            if (count.Name != countName || count.PointerDepth != 0) continue;
            if (count.Size != 4 && count.Size != 8) break;
            Span<byte> bytes = stackalloc byte[8];
            if (output) new ReadOnlySpan<byte>((void*)(host + count.Offset), count.Size).CopyTo(bytes);
            else translator.Read(checked(guest + (ulong)count.Offset), bytes[..count.Size]);
            ulong raw = count.Size == 4
                ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes)
                : System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            return checked((int)(checked(raw + (ulong)add) / (ulong)divisor));
        }
        return translator.ResolveCount(layout, field, level, guest, host, output);
    }

    private static void MarshalPointer(IFieldTranslator translator, Aggregate layout, Field field,
        ulong rootGuest, nint rootHost, ulong guestSlot, nint hostSlot, int level, bool output)
    {
        bool indirect = level + 1 < field.PointerDepth;
        int stride = indirect ? 8 : field.ElementSize;
        PointerPair pair;
        int count;
        if (output)
        {
            // Use the original guest address and allocation, never a driver-
            // overwritten pointer value. Clamp to the snapshotted capacity.
            pair = translator.PreparedPointer(guestSlot);
            if (pair.Guest == 0) return;
            count = Math.Min(pair.Capacity, Count(translator, layout, field, level,
                rootGuest, rootHost, pair.Guest, true));
        }
        else
        {
            ulong address = ReadWord(translator, guestSlot);
            if (address == 0)
            {
                *(nint*)hostSlot = 0;
                translator.RememberPointer(guestSlot, default);
                return;
            }
            count = Count(translator, layout, field, level, rootGuest, rootHost, address, false);
            if (count < 0) throw new ArgumentException("Negative Vulkan count");
            int bytes = checked(count * stride);
            nint memory = translator.Allocate(Math.Max(bytes, 1), indirect ? 8 : field.ElementAlign);
            if (memory == 0) throw new OutOfMemoryException();
            new Span<byte>((void*)memory, bytes).Clear();
            pair = new(address, memory, count);
            translator.RememberPointer(guestSlot, pair);
            *(nint*)hostSlot = memory;
        }
        if (count < 0) throw new ArgumentException("Negative Vulkan count");
        if (indirect)
            for (int i = 0; i < count; i++)
                MarshalPointer(translator, layout, field, rootGuest, rootHost,
                    checked(pair.Guest + (ulong)i * 8), pair.Host + i * 8, level + 1, output);
        else if (output || translator.ReadInput(layout, field, rootGuest, rootHost) || field.ElementKind == FieldKind.Aggregate)
            MarshalElements(translator, field, pair.Guest, pair.Host, count, output);
    }

    internal static void CopyOutputField(IFieldTranslator translator, Aggregate layout, Field field, ulong guest, nint host) =>
        MarshalPointer(translator, layout, field, guest, host, checked(guest + (ulong)field.Offset),
            host + field.Offset, 0, true);

    private static void MarshalElements(IFieldTranslator translator, Field field,
        ulong guest, nint host, int count, bool output)
    {
        if (field.ElementKind == FieldKind.Pod)
        {
            var bytes = new Span<byte>((void*)host, checked(count * field.ElementSize));
            bool aggregate = Structures.ContainsKey(field.Type) || StructureAliases.ContainsKey(field.Type);
            if (output)
            {
                if (aggregate) for (int i = 0; i < count; i++) translator.BeforeOutput(Layout(field.Type), host + i * field.ElementSize);
                translator.Write(guest, bytes);
            }
            else
            {
                translator.Read(guest, bytes);
                if (aggregate) for (int i = 0; i < count; i++) translator.AfterInput(Layout(field.Type), host + i * field.ElementSize);
            }
            return;
        }
        for (int i = 0; i < count; i++)
        {
            ulong g = checked(guest + (ulong)i * (ulong)field.ElementSize);
            nint h = host + checked(i * field.ElementSize);
            switch (field.ElementKind)
            {
                case FieldKind.Handle:
                    if (output) WriteWord(translator, g, translator.MapHandle(field.Type, *(ulong*)h, true));
                    else *(ulong*)h = translator.MapHandle(field.Type, ReadWord(translator, g), false);
                    break;
                case FieldKind.Aggregate:
                    Marshal(translator, Layout(field.Type), g, h, output);
                    break;
                case FieldKind.Callback:
                    // Native allocation callbacks cannot execute guest code.
                    if (output || ReadWord(translator, g) != 0)
                        throw new NotSupportedException("Guest callbacks cannot be forwarded");
                    *(ulong*)h = 0;
                    break;
                default: throw new NotSupportedException(field.Type);
            }
        }
    }

    internal readonly record struct ChainNode(ulong Guest, Aggregate Layout);
    // Reading headers is bounded and preserves guest links even on output.
    // Callers allocate/link only returned nodes in host memory, and copy
    // output using the original Guest address rather than following host links.
    internal static List<ChainNode> WalkChain(ulong head, bool output,
        Func<ulong, (int SType, ulong Next)> readHeader, Func<Aggregate, bool> enabled)
    {
        var nodes = new List<ChainNode>();
        var seen = new HashSet<ulong>();
        for (int depth = 0; head != 0; depth++)
        {
            if (depth == 64 || !seen.Add(head)) throw new InvalidOperationException("Invalid pNext chain");
            var (type, next) = readHeader(head);
            if (STypes.TryGetValue(type, out var layout) && enabled(layout)) nodes.Add(new(head, layout));
            else if (!output) throw new NotSupportedException($"Unsupported input sType {type}");
            head = next;
        }
        return nodes;
    }

    internal readonly record struct MarshalledChainNode(ulong Guest, nint Host, Aggregate Layout);

    internal static List<MarshalledChainNode> MarshalChainIn(IFieldTranslator translator,
        ulong head, bool queryOutput, Func<ulong, (int SType, ulong Next)> readHeader,
        Func<Aggregate, bool> enabled)
    {
        var nodes = new List<MarshalledChainNode>();
        nint previous = 0;
        foreach (var node in WalkChain(head, queryOutput, readHeader, enabled))
        {
            nint host = translator.Allocate(node.Layout.Size, node.Layout.Align);
            if (host == 0) throw new OutOfMemoryException();
            Marshal(translator, node.Layout, node.Guest, host, false, translateChain: false);
            *(nint*)(host + 8) = 0;
            if (previous != 0) *(nint*)(previous + 8) = host;
            nodes.Add(new(node.Guest, host, node.Layout));
            previous = host;
        }
        return nodes;
    }

    internal static void MarshalChainOut(IFieldTranslator translator, List<MarshalledChainNode> nodes)
    {
        foreach (var node in nodes)
            Marshal(translator, node.Layout, node.Guest, node.Host, true, translateChain: false);
    }

    // Two-call enumeration: caller snapshots the original capacity, and only
    // copies the number of records fitting that capacity after the native call.
    internal static uint EnumerationCopyCount(uint capacity, uint returned, bool hasOutput) =>
        hasOutput ? Math.Min(capacity, returned) : 0;

    // Shared token/HAL frame layout: operation/result at word 0,
    // descriptor at word 7, six initial arguments then an even-sized tail.
    internal static uint RequestFor(int words, bool hal)
    {
        if (words < 8 || words > 62 || (words & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(words));
        return (hal ? 0xc0005057u : 0xc0005056u) | ((uint)words * 8u << 16);
    }

    internal static void DecodeArguments(Command command, ReadOnlySpan<ulong> frame, Span<ulong> arguments)
    {
        if (frame.Length != command.FrameWords || frame[0] != (ulong)command.Op ||
            arguments.Length != command.Parameters.Length)
            throw new ArgumentException("Invalid Vulkan frame");
        for (int i = 0; i < arguments.Length; i++)
            arguments[i] = frame[i + (i < 6 ? 1 : 2)];
    }

    // Context translates arguments to host values and commits output/lifetime
    // changes. Native dispatch is generated with the exact C scalar ABI.
    internal interface ICallContext
    {
        nint Resolve(Command command, ReadOnlySpan<ulong> arguments);
        ulong Prepare(Command command, int parameter, ReadOnlySpan<ulong> arguments);
        void Complete(Command command, ulong result);
        ulong Manual(Command command, ReadOnlySpan<ulong> arguments);
    }

    internal static ulong Dispatch(ICallContext context, Operation operation, ReadOnlySpan<ulong> arguments)
    {
        var command = Commands[operation];
        if (arguments.Length != command.Parameters.Length) throw new ArgumentException("Invalid Vulkan frame");
        if (command.Manual) return context.Manual(command, arguments);
        return DispatchAutomatic(context, command, arguments);
    }

    internal static ulong DispatchAutomatic(ICallContext context, Command command, ReadOnlySpan<ulong> arguments)
    {
        nint function = context.Resolve(command, arguments);
        if (function == 0) throw new NotSupportedException(command.Name);
        Span<ulong> a = stackalloc ulong[arguments.Length];
        for (int i = 0; i < a.Length; ++i) a[i] = context.Prepare(command, i, arguments);
        ulong result = InvokeNative(command.Op, function, a);
        context.Complete(command, result);
        return result;
    }

    internal static ulong InvokeNative(Operation operation, nint function, ReadOnlySpan<ulong> a)
    {
        switch (operation)
        {""")
    for name, *_ in VULKAN_FULL_HAL:
        canonical = REGISTRY["aliases"].get(name, name)
        if name.endswith("ANDROID"):
            continue
        params = [native_type(m) for m in REGISTRY["parameters"][name]]
        ret = native_type({"type": REGISTRY["commands"][name][0], "pointer": 0, "array": []})
        signature = ", ".join(params + [ret])
        invocation = f"((delegate* unmanaged<{signature}>)function)({', '.join(native_arg(t,i) for i,t in enumerate(params))})"
        body = f"{invocation}; return 0;" if ret == "void" else f"return unchecked((ulong){invocation});"
        lines.append(f"            case Operation.{name[2:]}: {body}")
    lines.append("""            default: throw new NotSupportedException(operation.ToString());
        }
    }
}""")
    return "\n".join(lines) + "\n"

if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", type=Path)
    args = parser.parse_args()
    if args.host:
        args.host.write_text(generate_host())
    else:
        for name in STRUCTURES:
            layout(name, GUEST)
            layout(name, HOST)
        print(f"Computed both ABI layouts for {len(STRUCTURES)} types")
