#!/usr/bin/env python3
"""Create independent gradient ASTC payload/reference data using pinned astcenc.

The encoder must be built externally from the ANGLE-pinned Arm astc-encoder
2319d9c4d4af53a7fc7c52985e264ce6e8a02a9b, Apache-2.0. No binary enters git.
"""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
from PIL import Image

FOOTPRINTS = [(4,4),(5,4),(5,5),(6,5),(6,6),(8,5),(8,6),(8,8),(10,5),(10,6),(10,8),(10,10),(12,10),(12,12)]


def srgb(v):
    f = v / 255
    return round(255 * (f / 12.92 if f <= .04045 else ((f + .055) / 1.055)**2.4))


def rgba_payload_order(path):
    # astcenc's first compressed row maps to its decoded image's logical top
    # row, regardless of TGA file storage origin. GLES interprets this same
    # payload row as y=0 (bottom). Keep the canonical CLI logical row order.
    return Image.open(path).convert("RGBA").tobytes()


def cli(exe, args, out):
    result = subprocess.run([str(exe), *map(str, args)], check=True, text=True, capture_output=True)
    out.write_text(result.stdout + result.stderr)


def array(name, data):
    rows = [",".join(f"0x{b:02x}" for b in data[i:i + 32]) for i in range(0, len(data), 32)]
    return f"static const unsigned char {name}[] = {{\n" + ",\n".join(rows) + "\n};\n"


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--encoder", required=True, type=Path)
    p.add_argument("--fixtures", required=True, type=Path)
    p.add_argument("--out", required=True, type=Path)
    args = p.parse_args()
    out = args.out
    out.mkdir(parents=True, exist_ok=False)
    version = subprocess.check_output([str(args.encoder), "-version"], text=True)
    (out / "encoder.txt").write_text(version)
    entries = []
    arrays = []
    # Validate void-extent fixtures against the independent CLI too.
    manifest = json.loads((args.fixtures / "manifest.json").read_text())
    for case in manifest["cases"]:
        name = case["name"]
        decoded = out / f"{name}.tga"
        cli(args.encoder, ["-dl", args.fixtures / f"{name}.astc", decoded], out / f"{name}.log")
        rgba = rgba_payload_order(decoded)
        expected = (args.fixtures / case["linear_expected"]).read_bytes()
        assert len(rgba) == len(expected) and max(abs(a-b) for a,b in zip(rgba, expected)) <= 1, name
    for srgb_mode in (False, True):
        for i, (bx, by) in enumerate(FOOTPRINTS):
            name = f"{'s' if srgb_mode else 'l'}-{bx}x{by}"
            container = out / f"{name}.astc"
            decoded = out / f"{name}.tga"
            cli(args.encoder, ["-cs" if srgb_mode else "-cl", args.fixtures / "gradient.tga", container,
                               f"{bx}x{by}", "-medium", "-j", "1"], out / f"{name}-encode.log")
            cli(args.encoder, ["-ds" if srgb_mode else "-dl", container, decoded],
                out / f"{name}-decode.log")
            data = container.read_bytes()
            assert data[:4] == bytes.fromhex("13 ab a1 5c") and data[4:7] == bytes((bx, by, 1))
            w,h,z = [int.from_bytes(data[o:o+3], "little") for o in (7,10,13)]
            assert (w,h,z) == (37,29,1)
            raw = data[16:]
            assert len(raw) == ((w+bx-1)//bx)*((h+by-1)//by)*16
            assert any((int.from_bytes(raw[b:b+2],"little") & 0x1ff) != 0x1fc for b in range(0,len(raw),16))
            rgba = bytearray(rgba_payload_order(decoded))
            if srgb_mode:
                for j in range(len(rgba)):
                    if j % 4 != 3:
                        rgba[j] = srgb(rgba[j])
            raw_name, rgba_name = f"{name}.blocks", f"{name}.rgba"
            (out / raw_name).write_bytes(raw)
            (out / rgba_name).write_bytes(rgba)
            fmt = (0x93d0 if srgb_mode else 0x93b0) + i
            entries.append(dict(format=fmt, width=w, height=h, payload=raw_name, reference=rgba_name,
                                payload_sha256=hashlib.sha256(raw).hexdigest(),
                                reference_sha256=hashlib.sha256(rgba).hexdigest()))
            arrays.append(array(f"data_{fmt:x}",raw))
            arrays.append(array(f"rgba_{fmt:x}",rgba))
    header = ''.join(arrays) + "static const struct {unsigned fmt; int w,h; const unsigned char *data,*rgba; int size;} refs[] = {\n"
    for e in entries:
        fmt=e["format"]
        header += f"{{0x{fmt:x},{e['width']},{e['height']},data_{fmt:x},rgba_{fmt:x},sizeof(data_{fmt:x})}},\n"
    (out / "astc-reference.h").write_text(header + "};\n")
    (out / "reference.json").write_text(json.dumps(entries,indent=2)+"\n")
    print(f"{len(manifest['cases'])} constant decoder checks; {len(entries)} nonconstant references generated")


if __name__ == "__main__":
    main()
