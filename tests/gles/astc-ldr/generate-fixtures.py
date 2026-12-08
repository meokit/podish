#!/usr/bin/env python3
"""Generate small, original ASTC LDR conformance fixtures outside the repository.

Constant-color blocks use ASTC's UNORM16 void-extent representation. The
gradient TGA is a separate source for external astcenc compression/decode,
not a claim that the constant blocks exercise the general ASTC decoder.
All raw RGBA files are bottom row first (GLES texture coordinate order).
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct

FOOTPRINTS = (
    (4, 4), (5, 4), (5, 5), (6, 5), (6, 6), (8, 5), (8, 6),
    (8, 8), (10, 5), (10, 6), (10, 8), (10, 10), (12, 10), (12, 12),
)
COLORS = (
    (224, 48, 96, 255), (32, 192, 112, 160), (80, 64, 208, 96),
    (144, 176, 40, 32), (48, 112, 184, 0), (192, 96, 144, 224),
    (120, 216, 56, 128),
)


def block_count(n, block):
    return (n + block - 1) // block


def color_at(x, y, bx, by, salt):
    return COLORS[(x // bx + 3 * (y // by) + salt) % len(COLORS)]


def constant_block(rgba):
    # LDR void extent, all extent coordinates at their special all-ones value.
    # Expand each 8-bit channel to the corresponding normalized 16-bit value.
    return bytes.fromhex("fc fd ff ff ff ff ff ff") + struct.pack(
        "<4H", *(v * 257 for v in rgba)
    )


def payload(width, height, bx, by, salt):
    return b"".join(
        constant_block(color_at(x, y, bx, by, salt))
        for y in range(0, height, by)
        for x in range(0, width, bx)
    )


def linearize(v):
    c = v / 255
    return round(255 * (c / 12.92 if c <= .04045 else ((c + .055) / 1.055) ** 2.4))


def pixels(width, height, bx, by, salt, srgb=False):
    result = bytearray()
    for y in range(height):
        for x in range(width):
            color = color_at(x, y, bx, by, salt)
            if srgb:
                color = tuple(linearize(v) for v in color[:3]) + color[3:]
            result.extend(color)
    return bytes(result)


def astc_container(width, height, bx, by, raw):
    return (bytes.fromhex("13 ab a1 5c") + bytes((bx, by, 1))
            + b"".join(v.to_bytes(3, "little") for v in (width, height, 1)) + raw)


def gradient_tga(width=37, height=29):
    # Uncompressed 32bpp TGA; descriptor says bottom-left origin, 8 alpha bits.
    header = struct.pack("<BBBHHBHHHHBB", 0, 0, 2, 0, 0, 0, 0, 0, width, height, 32, 8)
    data = bytearray()
    for y in range(height):
        for x in range(width):
            r = (17 + 5*x + 3*y) % 256
            g = (29 + 3*x + 7*y) % 256
            b = (83 + 9*x + y) % 256
            a = (61 + 2*x + 5*y) % 256
            data.extend((b, g, r, a))
    return header + data


def generate(out):
    out.mkdir(parents=True, exist_ok=False)
    files = {}
    cases = []

    def save(name, data):
        (out / name).write_bytes(data)
        files[name] = {"bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}

    for i, (bx, by) in enumerate(FOOTPRINTS):
        w, h = 3*bx - 1, 2*by + 1  # unequal dimensions, partial edge blocks
        for case, width, height, salt in (
            ("npot", w, h, 0),
            ("aligned", 3*bx, 3*by, 1),
            ("edge-update", bx-1, 1, 4),
            ("one-block", 1, 1, 5),
        ):
            name = f"{bx}x{by}-{case}"
            raw = payload(width, height, bx, by, salt)
            save(name + ".blocks", raw)
            save(name + ".astc", astc_container(width, height, bx, by, raw))
            save(name + ".rgba", pixels(width, height, bx, by, salt))
            save(name + ".sample-srgb.rgba", pixels(width, height, bx, by, salt, True))
            cases.append({
                "name": name, "width": width, "height": height,
                "block": [bx, by], "linear_enum": hex(0x93B0+i),
                "srgb_enum": hex(0x93D0+i), "salt": salt,
                "payload": name + ".blocks",
                "linear_expected": name + ".rgba",
                "srgb_expected": name + ".sample-srgb.rgba",
            })
    save("gradient.tga", gradient_tga())
    (out / "manifest.json").write_text(json.dumps({
        "cases": cases, "files": files, "pixel_origin": "bottom-left",
        "sample_target": "linear RGBA8, nearest, no blending or dithering",
        "constant_tolerance_per_channel": 1,
    }, indent=2) + "\n")


def self_test():
    assert len(FOOTPRINTS) == 14 and len(set(FOOTPRINTS)) == 14
    assert constant_block((0, 255, 128, 64)).hex() == "fcfdffffffffffff0000ffff80804040"
    assert linearize(0) == 0 and linearize(255) == 255 and linearize(128) == 55
    for bx, by in FOOTPRINTS:
        w, h = 3*bx-1, 2*by+1
        raw = payload(w, h, bx, by, 0)
        assert len(raw) == 9*16
        assert raw[:16] != raw[16:32] and raw[:16] != raw[48:64]
        image = pixels(w, h, bx, by, 0)
        assert len(image) == w*h*4
        assert image[:4] == bytes(COLORS[0])
        assert image[-4:] == bytes(color_at(w-1, h-1, bx, by, 0))
        assert pixels(w, h, bx, by, 0, True)[3::4] == image[3::4]
        assert len(astc_container(w, h, bx, by, raw)) == 16 + len(raw)
    assert len(gradient_tga()) == 18 + 37*29*4
    assert 16 * block_count(4096, 4)**2 == 16 * 1024**2
    assert 16 * block_count(4096, 8)**2 == 4 * 1024**2


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, help="new external directory for generated files")
    args = parser.parse_args()
    self_test()
    print("ASTC fixture arithmetic and layout self-check PASS (not GPU/decoder validation)")
    if args.out:
        generate(args.out)


if __name__ == "__main__":
    main()
