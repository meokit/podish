"""Cross-language check of the Rust CPU slice mirror against cpu_slice.h."""

import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
HEADER = ROOT / "libfibercpu/src/cpu_slice.h"
RUST = ROOT / "Fiberish.Kernel/src/resident/cpu.rs"
RUST_DIR = ROOT / "Fiberish.Kernel/src/resident/cpu"

C_TYPES = {"uint32_t": 4, "int32_t": 4, "uint64_t": 8}
RUST_TYPES = {"u32": "uint32_t", "i32": "int32_t", "u64": "uint64_t"}


def rust_sources():
    paths = [RUST]
    if RUST_DIR.is_dir():
        paths.extend(sorted(RUST_DIR.glob("*.rs")))
    return "\n".join(path.read_text() for path in paths if path.is_file())


def strip_comments(text):
    text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
    return re.sub(r"//[^\n]*", "", text)


def parse_c_layout(text, name):
    cleaned = strip_comments(text)
    match = re.search(
        rf"typedef struct FiberCpuSlice{name}V1\s*\{{(.*?)\}}\s*FiberCpuSlice{name}V1\s*;",
        cleaned, re.S)
    if not match:
        raise AssertionError(f"missing C struct FiberCpuSlice{name}V1")
    fields = []
    for field_match in re.finditer(
            r"([A-Za-z_][A-Za-z0-9_]*)\s+([A-Za-z_][A-Za-z0-9_]*)\s*;", match.group(1)):
        ctype, field = field_match.groups()
        if ctype not in C_TYPES:
            raise AssertionError(f"unsupported C type {ctype} for {field}")
        fields.append((field, ctype))
    if not fields:
        raise AssertionError(f"empty C struct FiberCpuSlice{name}V1")
    offset = 0
    alignment = 1
    offsets = {}
    for field, ctype in fields:
        size = C_TYPES[ctype]
        offset = (offset + size - 1) // size * size
        offsets[field] = (ctype, offset, size)
        offset += size
        alignment = max(alignment, size)
    total = (offset + alignment - 1) // alignment * alignment
    return fields, offsets, total


def parse_rust_struct(text, name):
    match = re.search(rf"#\[repr\(C\)\][^{{]*pub struct {name}\s*\{{(.*?)\n\}}", text, re.S)
    if not match:
        raise AssertionError(f"missing Rust struct {name}")
    fields = []
    for field_match in re.finditer(r"pub\s+([A-Za-z_][A-Za-z0-9_]*)\s*:\s*([A-Za-z0-9_]+)\s*,", match.group(1)):
        field, rust_type = field_match.groups()
        if rust_type not in RUST_TYPES:
            raise AssertionError(f"unsupported Rust type {rust_type} for {field}")
        fields.append((field, RUST_TYPES[rust_type]))
    if not fields:
        raise AssertionError(f"empty Rust struct {name}")
    return fields


def parse_flag_value(expression):
    match = re.fullmatch(r"\s*(\d+)u?\s*(?:<<\s*(\d+))?\s*", expression)
    if not match:
        raise AssertionError(f"unsupported flag expression {expression!r}")
    value = int(match.group(1))
    if match.group(2) is not None:
        value <<= int(match.group(2))
    return value


def parse_const(text, pattern, label):
    match = re.search(pattern, text)
    if not match:
        raise AssertionError(f"missing {label}")
    return int(match.group(1))


def add_field_after(header_text, name, field_name, declaration):
    cleaned = strip_comments(header_text)
    struct = re.search(
        rf"typedef struct FiberCpuSlice{name}V1\s*\{{(.*?)\}}\s*FiberCpuSlice{name}V1\s*;",
        cleaned, re.S)
    if not struct:
        raise AssertionError(f"missing C struct FiberCpuSlice{name}V1")
    body = struct.group(1)
    field = re.search(
        rf"\b(?:uint64_t|uint32_t|int32_t)\s+{re.escape(field_name)}\s*;", body)
    if not field:
        raise AssertionError(f"missing C field {name}.{field_name}")
    updated_body = body[:field.end()] + "\n    " + declaration + body[field.end():]
    return cleaned[:struct.start(1)] + updated_body + cleaned[struct.end(1):]


def verify(header_text, rust_text):
    for name in ("Request", "Result"):
        definitions = re.findall(
            rf"#\[repr\(C\)\][^{{]*pub struct Slice{name}\s*\{{", rust_text)
        if len(definitions) != 1:
            raise AssertionError(
                f"expected one Rust Slice{name} definition, found {len(definitions)}")
    for constant in ("CPU_SLICE_ABI_VERSION", "CPU_SLICE_REQUEST_SIZE", "CPU_SLICE_RESULT_SIZE"):
        definitions = re.findall(rf"pub const {constant}\s*:", rust_text)
        if len(definitions) != 1:
            raise AssertionError(
                f"expected one Rust {constant} definition, found {len(definitions)}")

    version = parse_const(header_text, r"#define FIBER_CPU_SLICE_ABI_VERSION\s+(\d+)u?", "ABI version")
    request_size = parse_const(
        header_text, r"#define FIBER_CPU_SLICE_REQUEST_SIZE\s+(\d+)u?", "request size")
    result_size = parse_const(
        header_text, r"#define FIBER_CPU_SLICE_RESULT_SIZE\s+(\d+)u?", "result size")

    header_exits = {
        name: int(value)
        for name, value in re.findall(
            r"FIBER_CPU_SLICE_EXIT_([A-Z0-9_]+)\s*=\s*(\d+)", strip_comments(header_text))
    }
    rust_exits = {
        name: int(value)
        for name, value in re.findall(
            r"pub const CPU_SLICE_EXIT_([A-Z0-9_]+): u32 = (\d+);", rust_text)
    }
    if not header_exits or header_exits != rust_exits:
        raise AssertionError(f"exit enum mismatch: header={header_exits} rust={rust_exits}")

    header_flags = {
        name: parse_flag_value(value)
        for name, value in re.findall(
            r"FIBER_CPU_SLICE_FLAG_([A-Z0-9_]+)\s*=\s*([^,\n]+)", strip_comments(header_text))
    }
    rust_flags = {
        name: parse_flag_value(value)
        for name, value in re.findall(
            r"pub const CPU_SLICE_FLAG_([A-Z0-9_]+): u32 = ([^;]+);", rust_text)
    }
    if not header_flags or header_flags != rust_flags:
        raise AssertionError(f"flag enum mismatch: header={header_flags} rust={rust_flags}")

    rust_constants = {
        "ABI_VERSION": parse_const(
            rust_text, r"pub const CPU_SLICE_ABI_VERSION: u32 = (\d+);", "Rust ABI version"),
        "REQUEST_SIZE": parse_const(
            rust_text, r"pub const CPU_SLICE_REQUEST_SIZE: usize = (\d+);", "Rust request size"),
        "RESULT_SIZE": parse_const(
            rust_text, r"pub const CPU_SLICE_RESULT_SIZE: usize = (\d+);", "Rust result size"),
    }
    if rust_constants != {
            "ABI_VERSION": version, "REQUEST_SIZE": request_size, "RESULT_SIZE": result_size}:
        raise AssertionError(
            f"constant mismatch: header=({version},{request_size},{result_size}) rust={rust_constants}")

    for name, expected_size in (("Request", request_size), ("Result", result_size)):
        c_fields, c_offsets, computed_size = parse_c_layout(header_text, name)
        if computed_size != expected_size:
            raise AssertionError(
                f"header FiberCpuSlice{name}V1 size {computed_size} != macro {expected_size}")

        cleaned_header = strip_comments(header_text)
        header_asserts = {
            field: int(value)
            for field, value in re.findall(
                rf"static_assert\(offsetof\(FiberCpuSlice{name}V1,\s*(\w+)\)\s*==\s*(\d+)\);",
                cleaned_header)
        }
        for field, (_, offset, _) in c_offsets.items():
            if field in header_asserts and header_asserts[field] != offset:
                raise AssertionError(
                    f"header offsetof({name}.{field}) asserts {header_asserts[field]}, layout is {offset}")

        rust_fields = parse_rust_struct(rust_text, f"Slice{name}")
        if rust_fields != c_fields:
            raise AssertionError(
                f"field mismatch for Slice{name}: header={c_fields} rust={rust_fields}")

        rust_asserts = {
            field: int(value)
            for field, value in re.findall(
                rf"assert!\(std::mem::offset_of!\(Slice{name}, (\w+)\) == (\d+)\);", rust_text)
        }
        expected_offsets = {field: offset for field, (_, offset, _) in c_offsets.items()}
        if rust_asserts != expected_offsets:
            raise AssertionError(
                f"offset mismatch for Slice{name}: expected={expected_offsets} rust={rust_asserts}")

        size_assert = rf"assert!\(std::mem::size_of::<Slice{name}>\(\) == CPU_SLICE_{name.upper()}_SIZE\);"
        if not re.search(size_assert, rust_text):
            raise AssertionError(f"missing Rust size assertion for Slice{name}")


class CpuSliceAbiTests(unittest.TestCase):
    def test_checked_in_mirror_matches_actual_header(self):
        verify(HEADER.read_text(), rust_sources())

    def test_check_detects_header_changes_and_drift(self):
        header = HEADER.read_text()
        rust = rust_sources()
        verify(header, rust)

        added = add_field_after(header, "Result", "i386_claim_request", "uint64_t extra_field;")
        self.assertNotEqual(added, header)
        with self.assertRaises(AssertionError):
            verify(added, rust)

        resized = re.sub(
            r"(#define\s+FIBER_CPU_SLICE_RESULT_SIZE\s+)\d+u?",
            r"\g<1>152u", header, count=1)
        self.assertNotEqual(resized, header)
        with self.assertRaises(AssertionError):
            verify(resized, rust)

        header_offset = re.sub(
            r"(static_assert\(offsetof\(FiberCpuSliceResultV1,\s*consumed_work\)\s*==\s*)\d+(\);)",
            r"\g<1>72\2", header, count=1)
        if header_offset == header:
            header_offset = re.sub(
                r"(static_assert\(offsetof\(FiberCpuSliceResultV1,\s*i386_claim_request\)\s*==\s*)\d+(\);)",
                r"\g<1>128\2", header, count=1)
        self.assertNotEqual(header_offset, header)
        with self.assertRaises(AssertionError):
            verify(header_offset, rust)

        wrong_offset = re.sub(
            r"(assert!\(std::mem::offset_of!\(SliceResult,\s*i386_claim_request\)\s*==\s*)\d+(\);)",
            r"\g<1>128\2", rust, count=1)
        self.assertNotEqual(wrong_offset, rust)
        with self.assertRaises(AssertionError):
            verify(header, wrong_offset)

        wrong_flag = re.sub(
            r"(pub const CPU_SLICE_FLAG_NATIVE_SERVICES:\s*u32\s*=\s*)1\s*<<\s*5",
            r"\g<1>1 << 4", rust, count=1)
        self.assertNotEqual(wrong_flag, rust)
        with self.assertRaises(AssertionError):
            verify(header, wrong_flag)


if __name__ == "__main__":
    unittest.main()
