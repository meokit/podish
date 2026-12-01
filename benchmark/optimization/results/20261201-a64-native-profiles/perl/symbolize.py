#!/usr/bin/env python3
"""Resolve guest timer and Linux perf leaves, and summarize macOS sample stacks."""

import argparse
from bisect import bisect_right
from collections import Counter, defaultdict
import functools
import json
from pathlib import Path
import re
import subprocess


def category(symbol, module):
    name = symbol.lower()
    if "pc-sampler.so" in module or symbol in ("__restore_rt", "__kernel_rt_sigreturn"):
        return "sampling overhead"
    if "ld-linux" in module:
        return "loader, startup or compile"
    if symbol.startswith("[") or symbol.startswith("0x"):
        return "unresolved"
    if any(key in name for key in ("regexec", "regmatch", "regcomp", "regtry", "regcurly", "regrepeat", "regprop",
                                   "regclass", "regpat", "regatom", "regbranch", "regpiece", "reg_node", "pp_match",
                                   "reg_numbered_buff", "re_intuit", "regnext", "invlist")):
        return "regex"
    if any(key in name for key in ("_hv_", "hash", "_hek", "_hekwrap", "_he_new", "_hfreeentries")):
        return "hash"
    if any(key in name for key in ("malloc", "memalign", "calloc", "realloc", "safesys", "newsv", "sv_new",
                                   "sv_free", "_free", "sv_clear", "del_sv", "arena")):
        return "allocation and reclamation"
    if any(key in name for key in ("perlio", "readline", "sv_gets", "__read", "__write", "getc", "_io_")):
        return "input and output"
    if any(key in name for key in ("_sv_", "_av_", "_mg_", "_gv_", "pv_to_", "i32", "_utf8", "scan_num",
                                   "grok_number", "magic_get", "magic_set")):
        return "scalar, array or reference helpers"
    if any(key in name for key in ("_pp_", "runops")):
        return "Perl op dispatch and pp functions"
    if any(key in name for key in ("memcpy", "memmove", "memset", "memcmp", "strlen")):
        return "libc copy or strings"
    if any(key in name for key in ("perl_construct", "perl_destruct", "perly_", "_yylex", "perl_parse", "_yyparse",
                                   "_newop", "_boot_core", "_init_", "parse_body", "perl_alloc", "_locale")):
        return "loader, startup or compile"
    return "other"


def summarize(counts):
    grouped = Counter()
    for (module, symbol), count in counts.items():
        grouped[category(symbol, module)] += count
    return {"total": sum(counts.values()), "categories": dict(grouped.most_common()),
            "leaves": [{"module": module, "symbol": symbol, "count": count}
                       for (module, symbol), count in counts.most_common()]}


def arm_elfs(root, debug_root, readelf):
    @functools.cache
    def elf(path):
        file = root / path.lstrip("/")
        if file.is_symlink() and file.readlink().is_absolute():
            file = root / str(file.readlink()).lstrip("/")
        if not file.is_file():
            return None
        output = subprocess.check_output([readelf, "-lW", "-n", "-Ws", str(file)], text=True)
        build_id = re.search(r"Build ID:\s+([\da-f]+)", output)
        segments = []
        for line in output.splitlines():
            parts = line.split()
            if parts and parts[0] == "LOAD" and "E" in "".join(parts[6:-1]):
                segments.append(tuple(int(parts[i], 16) for i in (1, 2, 4)))
        if debug_root and build_id:
            key = build_id[1]
            debug = debug_root / ".build-id" / key[:2] / (key[2:] + ".debug")
            if debug.is_file():
                debug_symbols = subprocess.check_output([readelf, "-n", "-Ws", str(debug)], text=True)
                assert re.search(r"Build ID:\s+([\da-f]+)", debug_symbols)[1] == key
                output += debug_symbols
        functions = set()
        for line in output.splitlines():
            fields = line.split()
            if len(fields) >= 8 and fields[0].endswith(":") and fields[0][:-1].isdigit() and \
                    fields[3] in ("FUNC", "IFUNC", "GNU_IFUNC") and fields[6] != "UND":
                start, size = int(fields[1], 16), int(fields[2], 0)
                if size:
                    functions.add((start, start + size, fields[7].split("@")[0]))
        functions = sorted(functions)
        return segments, [item[0] for item in functions], functions

    return elf


def find_symbol(info, offset):
    if info:
        _, starts, functions = info
        index = bisect_right(starts, offset) - 1
        if index >= 0 and offset < functions[index][1]:
            return functions[index][2]
    return f"0x{offset:x}"


def file_pc_to_vaddr(info, offset):
    if info:
        for file_offset, vaddr, size in info[0]:
            if file_offset <= offset < file_offset + size:
                return offset - file_offset + vaddr
    return offset


def timer_profile(args):
    files = sorted(args.input.glob("*.pcs"))
    if not files:
        raise RuntimeError(f"no pc samples under {args.input}")
    elf = arm_elfs(args.root, args.debug_root, args.readelf)
    counts, lrs, per_module, locations = Counter(), Counter(), Counter(), Counter()
    per_run = []
    for path in files:
        sample_text, maps = path.read_text().split("\nmaps\n", 1)
        image_ranges = []
        auxv = None
        if "\nimages\n" in sample_text:
            sample_text, images = sample_text.split("\nimages\n", 1)
            sample_text, auxv = sample_text.rsplit("\nauxv ", 1)
            for line in images.splitlines():
                address, size, offset, module = line.split(maxsplit=3)
                address, size, offset = (int(value, 16) for value in (address, size, offset))
                image_ranges.append((address, address + size, offset, module))
        header, *samples = sample_text.splitlines()
        _, amount, _, dropped = header.split()
        if len(samples) != int(amount):
            raise RuntimeError(f"incomplete sample file {path}")
        ranges = []
        for line in maps.splitlines():
            parts = line.split(maxsplit=5)
            if len(parts) == 6 and "x" in parts[1]:
                lo, hi = (int(value, 16) for value in parts[0].split("-"))
                ranges.append((lo, hi, int(parts[2], 16), parts[5].strip()))

        def lookup(address):
            for lo, hi, vaddr, module in image_ranges:
                if lo <= address < hi:
                    offset = address - lo + vaddr
                    return module, find_symbol(elf(module) if module.startswith("/") else None, offset), offset
            for lo, hi, offset, module in ranges:
                if not lo <= address < hi:
                    continue
                offset += address - lo
                info = elf(module) if module.startswith("/") else None
                offset = file_pc_to_vaddr(info, offset)
                return module, find_symbol(info, offset), offset
            return "[unmapped]", f"0x{address:x}", address

        first = None
        for data in samples:
            pc, lr = map(lambda value: int(value, 16), data.split())
            module, symbol, offset = lookup(pc)
            counts[module, symbol] += 1
            per_module[module] += 1
            locations[module, symbol, offset] += 1
            if lr >= 4:
                lrs[(symbol, lookup(lr - 4)[1])] += 1
            if first is None:
                first = [module, symbol, hex(offset)]
        per_run.append({"file": path.name, "samples": int(amount), "dropped": int(dropped), "first": first,
                        "auxv_hwcap_hwcap2": auxv,
                        "perl_exec_addresses": [hex(lo) for lo, _, _, module in image_ranges if module == "/usr/bin/perl"]})
    result = summarize(counts)
    result["modules"] = dict(per_module.most_common())
    result["locations"] = [{"module": module, "symbol": symbol, "elf_pc": hex(offset), "count": count}
                           for (module, symbol, offset), count in locations.most_common(40)]
    result["pc_lr_hints"] = [{"symbol": symbol, "link_register_symbol": lr, "count": count}
                             for (symbol, lr), count in lrs.most_common(40)]
    result["processes"] = per_run
    return result


def perf_profile(args):
    counts = Counter()
    ignored = Counter()
    mapped = defaultdict(list)
    locations = Counter()
    elf = arm_elfs(args.root, args.debug_root, args.readelf) if args.root else None
    for line in args.input.read_text().splitlines():
        mmap = re.search(r"PERF_RECORD_MMAP2? (\d+)/\d+: \[(0x[0-9a-f]+)\((0x[0-9a-f]+)\) @ "
                         r"(0x[0-9a-f]+|[0-9]+)[^\]]*\]: ([rwxps-]{4}) (.+)$", line)
        if mmap:
            pid, address, size, offset, perms, module = mmap.groups()
            address, size, offset = (int(value, 0) for value in (address, size, offset))
            if "x" in perms:
                mapped[pid].append((address, address + size, offset, module))
            continue
        match = re.match(r"^\s*(\S+)\s+(\d+)(?:/\d+)?\s+((?:0x)?[a-f0-9]+)\s+(.+?)\s+\((.*)\)\s*$", line)
        if not match:
            ignored["parse"] += 1
            continue
        if not match[1].startswith("perl"):
            ignored[match[1]] += 1
            continue
        symbol = re.sub(r"\+0x[a-f0-9]+$", "", match[4]).split("@")[0]
        module = match[5]
        pc = int(match[3], 16)
        if elf:
            for lo, hi, offset, mapped_module in reversed(mapped[match[2]]):
                if lo <= pc < hi and module == mapped_module:
                    info = elf(module) if module.startswith("/") else None
                    offset = file_pc_to_vaddr(info, offset + pc - lo)
                    if symbol.startswith("["):
                        symbol = find_symbol(info, offset)
                    locations[module, symbol, offset] += 1
                    break
        counts[module, symbol] += 1
    if not counts:
        raise RuntimeError(f"no Perl CPU samples in {args.input}")
    return {**summarize(counts), "excluded_lines": dict(ignored),
            "locations": [{"module": module, "symbol": symbol, "elf_pc": hex(offset), "count": count}
                          for (module, symbol, offset), count in locations.most_common(40)],
            "perl_executable_mappings": {pid: [hex(lo) for lo, _, _, module in maps if module == "/usr/bin/perl"]
                                         for pid, maps in mapped.items() if any(x[3] == "/usr/bin/perl" for x in maps)}}


def sample_profile(args):
    threads = []
    frames = []
    thread = None
    perf = args.input.with_suffix(".perfmap")
    managed = []
    if perf.exists():
        for line in perf.read_text().splitlines():
            start, length, symbol = line.split(maxsplit=2)
            start, length = int(start, 16), int(length, 16)
            managed.append((start, start + length, symbol))
        managed.sort()
    starts = [start for start, _, _ in managed]

    def resolve(label):
        match = re.search(r"\[(0x[\da-f]+)\]\s*$", label)
        if match and "<unknown binary>" in label:
            addr = int(match[1], 16)
            index = bisect_right(starts, addr) - 1
            if index >= 0 and addr < managed[index][1]:
                return managed[index][2], "managed perf map"
        match = re.match(r"(.*?)\s+\(in (.*?)\)(?:\s|$)", label)
        return match.groups() if match else (label, "unspecified")

    def close_frame():
        _, incoming, children, symbol, module = frames.pop()
        if incoming != children:
            thread["leaves"][module, symbol] += incoming - children

    def end_thread():
        while frames:
            close_frame()
        if thread:
            counts = thread.pop("leaves")
            thread["leaves"] = [{"module": module, "symbol": symbol, "count": count}
                                for (module, symbol), count in counts.most_common()]
            threads.append(thread)

    for line in args.input.read_text().splitlines():
        if line.startswith("Total number in stack") or line.startswith("Binary Images:"):
            break
        root = re.match(r"^\s{4}(\d+) (Thread_[^\n]+)$", line)
        if root:
            end_thread()
            thread = {"thread": root[2], "ticks": int(root[1]), "leaves": Counter()}
            continue
        match = re.match(r"^    ([+ !:|]+?) (\d+) (.+)$", line)
        if not match or not thread:
            continue
        depth, count = len(match[1]), int(match[2])
        while frames and frames[-1][0] >= depth:
            close_frame()
        if frames:
            index, total, children, parent, binary = frames[-1]
            frames[-1] = (index, total, children + count, parent, binary)
        frames.append((depth, count, 0, *resolve(match[3])))
    end_thread()
    return {"threads": threads}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("format", choices=("timer", "perf", "sample"))
    parser.add_argument("input", type=Path)
    parser.add_argument("--root", type=Path, help="Copy of the ELF guest filesystem")
    parser.add_argument("--debug-root", type=Path, help="Directory containing matching .build-id/ entries")
    parser.add_argument("--readelf", default="llvm-readelf")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if args.format == "timer" and not args.root:
        parser.error("timer symbolization requires --root")
    collect = {"timer": timer_profile, "perf": perf_profile, "sample": sample_profile}[args.format]
    output = json.dumps(collect(args), indent=2) + "\n"
    if args.output:
        args.output.write_text(output)
    else:
        print(output, end="")


if __name__ == "__main__":
    main()
