#!/usr/bin/env python3
"""Resolve measured SwiftShader guest PCs from the exact prepared image's mini-debug symbols."""
import argparse
import hashlib
import json
import lzma
from pathlib import Path
import re
import subprocess
import struct
from tempfile import TemporaryDirectory

PATH = "/vendor/lib64/hw/vulkan.pastel.so"
THREAD = re.compile(r"\[egl probe thread\] pid=(\d+) tid=(\d+) .*? pc=(\S+) lr=(\S+).*? slice_ms=([\d.]+) ready_ms=([\d.]+)")


def read_layer_file(metadata_path, path):
    image = json.loads(metadata_path.read_text())
    # The prepared image has full regular-file entries; a future whiteout or
    # non-file replacement must not silently resolve to a lower layer.
    name = Path(path)
    whiteouts = {str(p.parent / (".wh." + p.name)) for p in (name, *name.parents) if p.name}
    opaque = {str(p / ".wh..wh..opq") for p in name.parents}
    for layer in reversed(image["Layers"]):
        entries = json.loads((metadata_path.parent / layer["IndexPath"]).read_text())
        for entry in entries:
            if entry["Path"] == path:
                offset, size = entry["DataOffset"], entry["Size"]
                if entry["Type"] != 0x8000 or offset < 0 or size <= 0:
                    raise ValueError(f"Not an indexed regular file: {path}")
                with (metadata_path.parent / layer["BlobPath"]).open("rb") as blob:
                    blob.seek(offset)
                    data = blob.read(size)
                if len(data) != size:
                    raise ValueError("Truncated layer file")
                return layer["Digest"], data
        if any(e["Path"] in whiteouts or e["Path"] in opaque for e in entries):
            raise ValueError(f"{path} is hidden by a whiteout")
    raise ValueError(f"No indexed file: {path}")


def file_offset_to_va(data, offset):
    # A profile PC is a byte offset in an indexed ELF file, not a
    # relocated guest VA. Resolve it through that ELF's executable LOAD.
    if data[:6] != b"\x7fELF\x02\x01":
        raise ValueError("Expected a little-endian ELF64 file")
    phoff = struct.unpack_from("<Q", data, 32)[0]
    phentsize, phnum = struct.unpack_from("<HH", data, 54)
    if phentsize < 56:
        raise ValueError("Invalid ELF64 program entry")
    for i in range(phnum):
        p_type, flags, p_offset, vaddr, _, filesz, _, _ = struct.unpack_from(
            "<IIQQQQQQ", data, phoff + i * phentsize)
        if p_type == 1 and flags & 1 and p_offset <= offset < p_offset + filesz:
            return vaddr + offset - p_offset
    raise ValueError(f"No executable LOAD includes file offset {offset:#x}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image", type=Path)
    parser.add_argument("log", type=Path)
    parser.add_argument("ndk_bin", type=Path)
    parser.add_argument("--tid", type=int, required=True)
    parser.add_argument("--start", type=float, default=None, help="Browser elapsed seconds")
    parser.add_argument("--end", type=float, default=None, help="Browser elapsed seconds")
    args = parser.parse_args()

    layer, data = read_layer_file(args.image, PATH)
    print(f"layer={layer} sha256={hashlib.sha256(data).hexdigest()} bytes={len(data)}")
    with TemporaryDirectory(prefix="podish-egl-symbols-") as temp_name:
        temp = Path(temp_name)
        guest = temp / "vulkan.pastel.so"
        guest.write_bytes(data)
        subprocess.run([str(args.ndk_bin / "llvm-objcopy"), "--dump-section",
                        f".gnu_debugdata={temp / 'debug.xz'}", str(guest)], check=True)
        debug = temp / "debug.elf"
        debug.write_bytes(lzma.decompress((temp / "debug.xz").read_bytes()))
        slice_ms = ready_ms = 0.0
        samples = 0
        for line in args.log.read_text().splitlines():
            match = THREAD.search(line)
            if not match or int(match[2]) != args.tid:
                continue
            stamp = line.split()[0]
            if args.start is not None or args.end is not None:
                if not stamp.startswith("T+"):
                    raise ValueError("--start/--end require timestamped Browser console lines")
                timestamp = float(stamp[2:])
                if args.start is not None and timestamp < args.start:
                    continue
                if args.end is not None and timestamp > args.end:
                    continue
            pc, lr = match[3], match[4]
            if pc.startswith(PATH + "+0x"):
                pc = pc.split("+", 1)[1]
                va = file_offset_to_va(data, int(pc, 16))
                function = subprocess.check_output([str(args.ndk_bin / "llvm-symbolizer"),
                    f"--obj={debug}", hex(va)], text=True).splitlines()[0]
            else:
                function = pc
            slice_ms += float(match[5])
            ready_ms += float(match[6])
            samples += 1
            print(f"{stamp} pid={match[1]} tid={match[2]} pc={pc} lr={lr} slice_ms={match[5]} ready_ms={match[6]} {function}")
        print(f"samples={samples} summed_slice_ms={slice_ms:.1f} summed_ready_ms={ready_ms:.1f}")
        if samples == 0:
            raise SystemExit("No matching sampled threads")


if __name__ == "__main__":
    main()
