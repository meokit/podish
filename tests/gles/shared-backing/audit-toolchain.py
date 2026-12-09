#!/usr/bin/env python3
"""Read-only Wasm target-feature and imported-memory ABI inventory.

No binary is rewritten. For an archive count every object, including
unrecognized formats and absent metadata, so a positive subset is not
mistaken for shared-memory link qualification.
"""
import argparse
from collections import Counter
import json
from pathlib import Path


def uleb(data, pos):
    result = shift = 0
    while pos < len(data) and shift < 70:
        b = data[pos]
        pos += 1
        result |= (b & 127) << shift
        if b < 128:
            return result, pos
        shift += 7
    raise ValueError("truncated LEB")


def name(data, pos):
    n, pos = uleb(data, pos)
    if n > len(data) - pos:
        raise ValueError("truncated name")
    return bytes(data[pos:pos+n]).decode(), pos+n


def limits(data, pos):
    flags, pos = uleb(data, pos)
    minimum, pos = uleb(data, pos)
    maximum = None
    if flags & 1:
        maximum, pos = uleb(data, pos)
    return dict(flags=flags, minimum=minimum, maximum=maximum, shared=bool(flags & 2)), pos


def sections(data):
    if bytes(data[:8]) != b"\0asm\x01\0\0\0":
        raise ValueError("not Wasm v1")
    pos = 8
    while pos < len(data):
        ident = data[pos]
        size, pos = uleb(data, pos+1)
        if size > len(data) - pos:
            raise ValueError("truncated section")
        yield ident, data[pos:pos+size]
        pos += size


def inspect(data):
    features, memories = [], []
    for ident, sec in sections(data):
        if ident == 0:
            section_name, p = name(sec, 0)
            if section_name == "target_features":
                n, p = uleb(sec, p)
                for _ in range(n):
                    prefix = chr(sec[p])
                    feature, p = name(sec, p+1)
                    features.append(prefix+feature)
        elif ident == 2:
            n, p = uleb(sec, 0)
            for _ in range(n):
                module, p = name(sec, p)
                field, p = name(sec, p)
                kind = sec[p]
                p += 1
                if kind == 0:
                    _, p = uleb(sec, p)
                elif kind == 1:
                    # These pinned artifacts use ordinary single-byte
                    # function/extern reference table types.
                    if sec[p] not in (0x70, 0x6f):
                        raise ValueError("unsupported table type")
                    _, p = limits(sec, p+1)
                elif kind == 2:
                    lim, p = limits(sec, p)
                    memories.append(dict(import_module=module, import_name=field, **lim))
                elif kind == 3:
                    if sec[p] not in (0x7f,0x7e,0x7d,0x7c,0x7b,0x70,0x6f):
                        raise ValueError("unsupported global type")
                    p += 2
                elif kind == 4:
                    _, p = uleb(sec, p)
                    _, p = uleb(sec, p)
                else:
                    raise ValueError("unknown import kind")
        elif ident == 5:
            n, p = uleb(sec, 0)
            for _ in range(n):
                lim, p = limits(sec, p)
                memories.append(dict(defined=True, **lim))
    return dict(features=features, memories=memories)


def members(data):
    if data[:8] != b"!<arch>\n":
        raise ValueError("not ordinary ar archive")
    pos, names = 8, b""
    while pos < len(data):
        header = data[pos:pos+60]
        if len(header) != 60 or header[58:60] != b"`\n":
            raise ValueError("bad archive header")
        tag = header[:16].decode().strip()
        size = int(header[48:58])
        start = pos+60
        if size > len(data)-start:
            raise ValueError("truncated archive entry")
        block = memoryview(data)[start:start+size]
        pos = start+size+(size&1)
        if tag == "//":
            names = bytes(block)
            continue
        if tag in ("/", "/SYM64/"):
            continue
        if tag.startswith("#1/"):
            count = int(tag[3:])
            fname = bytes(block[:count]).rstrip(b"\0").decode()
            block = block[count:]
        elif tag.startswith("/") and tag[1:].isdigit():
            offset = int(tag[1:])
            fname = names[offset:].split(b"\n",1)[0].rstrip(b"/").decode()
        else:
            fname = tag.rstrip("/")
        if fname.startswith("__.SYMDEF"):
            continue
        yield fname, block


def audit(file):
    data = file.read_bytes()
    if file.suffix != ".a":
        return inspect(memoryview(data))
    rows = []
    for fname, block in members(data):
        try:
            rows.append(dict(member=fname, **inspect(block)))
        except (ValueError, IndexError, UnicodeError) as e:
            rows.append(dict(member=fname, error=str(e)))
    counts = Counter(f for row in rows for f in row.get("features", []))
    return dict(members=len(rows), errors=sum("error" in r for r in rows),
                feature_counts=dict(sorted(counts.items())),
                no_target_features=sum(not r.get("features") for r in rows),
                objects=rows)


if __name__ == "__main__":
    p=argparse.ArgumentParser()
    p.add_argument("files",type=Path,nargs="+")
    p.add_argument("--out",type=Path,required=True)
    a=p.parse_args()
    report={}
    for f in a.files:
        report[f.name]=audit(f)
    a.out.write_text(json.dumps(report,indent=2)+"\n")
    for f,r in report.items():
        if "members" in r:
            print(f,r["members"],r["errors"],"atomics+",r["feature_counts"].get("+atomics",0),
                "shared-mem-",r["feature_counts"].get("-shared-mem",0))
        else:
            print(f,r["memories"])
