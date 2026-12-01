#!/usr/bin/env python3
"""Symbolize sampled Podish guest PCs against the fixed-address Node ELF."""

from bisect import bisect_right
from collections import Counter
import json
from pathlib import Path
import re
import sys


def main(elf_headers, elf_symbols, guest_samples):
    headers = elf_headers.read_text()
    if not re.search(r'\bType:\s+EXEC\b', headers):
        raise ValueError('guest symbolization requires an ET_EXEC ELF')
    text_ranges = []
    for line in headers.splitlines():
        if not line.strip().startswith('LOAD'):
            continue
        _, _, virtual, _, _, mem_size, *flags, _ = line.split()
        if 'E' in flags:
            start = int(virtual, 16)
            text_ranges.append((start, start + int(mem_size, 16)))
    if not text_ranges:
        raise ValueError('missing executable PT_LOAD')
    symbols = []
    for line in elf_symbols.read_text(errors='replace').splitlines():
        match = re.fullmatch(r'([0-9a-f]+) ([0-9a-f]+) [tTwW] (.+)', line)
        if match:
            start, size = map(lambda value: int(value, 16), match.groups()[:2])
            if size:
                symbols.append((start, start + size, match[3]))
    symbols.sort()
    starts = [symbol[0] for symbol in symbols]
    samples = Counter()
    pcs = Counter()
    total = 0
    for line in guest_samples.read_text().splitlines():
        if not line.startswith('pc,'):
            continue
        pc = int(line.split(',')[1], 16)
        total += 1
        if not any(start <= pc < end for start, end in text_ranges):
            samples['outside executable Node segment'] += 1
            continue
        pcs[hex(pc)] += 1
        index = bisect_right(starts, pc) - 1
        if index >= 0 and pc < symbols[index][1]:
            samples[symbols[index][2]] += 1
        else:
            samples['unnamed location in Node text'] += 1
    return {'total_pc_samples': total, 'top_symbols': samples.most_common(24), 'top_node_text_pcs': pcs.most_common(24)}


if __name__ == '__main__':
    print(json.dumps(main(*(Path(name) for name in sys.argv[1:])), indent=2))
