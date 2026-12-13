"""Summarize android_boot.py --cache-trace output without assuming cross-worker log order."""
import argparse
from bisect import bisect_left
from collections import Counter, defaultdict, OrderedDict
import json
from pathlib import Path
import re
import struct

# CacheRecord / CacheEvent in browser_smp.cpp and browser_smp.h.
RECORD = struct.Struct('<QQIIII')
DECODE, COMPILE, PEER, MEMBER, RECLAIM, BATCH, OVERFLOW, MARKER, LOCAL, INCREMENTAL, COMPACT_DECODE = range(11)


def summarize(raw):
    reclaimed = defaultdict(list)
    overflow = defaultdict(list)
    uncertain = defaultdict(list)
    gaps = Counter()
    counts = defaultdict(Counter)
    victims = defaultdict(Counter)
    for blocks, valid, mmu, generation, size, tag in RECORD.iter_unpack(raw):
        kind, lane = divmod(tag, 256)
        if kind == INCREMENTAL:
            scanned, affected = divmod(valid, 1 << 32)
            if affected > scanned:
                raise ValueError('invalid page counts for incremental invalidation')
            counts['incremental']['max_gap'] = max(blocks, counts['incremental']['max_gap'])
            counts['incremental'].update(events=1, pages_scanned=scanned, pages_invalidated=affected,
                                         retained_bytes=size, no_match=int(affected == 0))
        if kind in (OVERFLOW, MARKER):
            if kind == OVERFLOW:
                overflow[mmu, lane].append(generation)
                if valid != 0:
                    uncertain[mmu, lane].append(generation)
                gaps[blocks] += 1  # pc field holds invalidation sequence distance
                label = ['no_match', 'match', 'unknown', 'full_marker'][valid]
                counts['overflow'].update({label: 1, label + '_bytes': size, f'bytes_{lane}': size})
            else:
                counts['marker'].update(events=1, bytes=size)
        if kind == RECLAIM:
            reclaimed[mmu, lane].append(generation)
            victims[mmu].update({f'bytes_{lane}': size, 'blocks': blocks, 'valid': valid})
    for history in (reclaimed, overflow, uncertain):
        for generations in history.values():
            generations.sort()

    def crossed(history, lo, hi):
        index = bisect_left(history, lo)
        return index < len(history) and history[index] < hi

    # Per-lane streams preserve local order. Never infer wall-clock ordering
    # between different workers from the arrival order of console messages.
    previous = {}
    compiled = defaultdict(set)
    compiled_mmu = set()
    compiled_site = set()
    sampled = defaultdict(Counter)
    lru = defaultdict(OrderedDict)
    for pc, digest, mmu, generation, value, tag in RECORD.iter_unpack(raw):
        kind, lane = divmod(tag, 256)  # 0 = solo, N+1 = parallel lane N
        if kind in (RECLAIM, OVERFLOW, MARKER, INCREMENTAL):
            continue
        if kind == COMPACT_DECODE:
            units, value = divmod(value, 1 << 16)
            raw = 32 + 12 * units
            if not units or value != (raw + 15) & ~15:
                raise ValueError('incorrect compact block size')
            counts['layout'].update(samples=1, slots=units, previous_bytes=32 + 16 * units,
                                    compact_bytes=value, padding_bytes=value - raw)
            kind = DECODE
        if kind == BATCH:
            counts['batch'].update(modules=1, bytes=value, members=digest)
            continue
        group = {DECODE: 'decode', COMPILE: 'compile', PEER: 'peer', LOCAL: 'local', MEMBER: 'member'}[kind]
        stats = counts[group]
        stats['total'] += 1
        if kind in (COMPILE, PEER, LOCAL):
            if kind == COMPILE:
                if (lane, mmu, pc, digest) in compiled_site:
                    stats['repeat_site'] += 1
                elif (lane, mmu, digest) in compiled_mmu:
                    stats['new_pc'] += 1
                elif digest in compiled[lane]:
                    stats['new_mmu'] += 1
                compiled_site.add((lane, mmu, pc, digest))
                compiled_mmu.add((lane, mmu, digest))
                compiled[lane].add(digest)
            for capacity in (256, 1024, 4096):
                cache = lru[lane, capacity]
                if digest in cache:
                    stats[f'lru_{capacity}'] += 1
                    cache.move_to_end(digest)
                else:
                    cache[digest] = None
                    if len(cache) > capacity:
                        cache.popitem(last=False)
        if kind == DECODE:
            sampled[mmu, pc, digest][lane] += value
            stats[f'bytes_{lane}'] += value
        # Track one installation history per site across all three module sources.
        key = (DECODE if kind == DECODE else MEMBER if kind == MEMBER else COMPILE, lane, mmu, pc, digest)
        prior = previous.get(key)
        previous[key] = (generation, value)
        if prior is None:
            reason = 'first_in_lane'
        else:
            old, pointer = prior
            if generation < old:
                raise ValueError('out-of-order cache generation')
            if crossed(reclaimed.get((mmu, lane), ()), old, generation):
                reason = 'after_global'
            elif crossed(overflow.get((mmu, lane), ()), old, generation):
                reason = 'after_overflow'
                if not crossed(uncertain.get((mmu, lane), ()), old, generation):
                    stats['overflow_no_match_only'] += 1
            elif generation != old:
                reason = 'other_reset'
            elif kind == DECODE:
                reason = 'same_generation'
            elif pointer == value:
                reason = 'same_block'
            else:
                reason = 'other_block'
        stats[reason] += 1
        if kind == DECODE and reason == 'after_global':
            victims[mmu]['redecoded_sample_bytes'] += value
        if kind in (COMPILE, PEER, LOCAL) and reason == 'after_global':
            victims[mmu]['reinstalled'] += 1
        if kind == MEMBER and reason == 'after_global':
            victims[mmu]['resubmitted'] += 1

    if gaps:
        for limit in (1024, 2048, 4096, 8192, 16384, 32768):
            counts['gaps'][f'above_{limit}'] = sum(n for size, n in gaps.items() if size > limit)
        counts['gaps']['max'] = max(gaps)
    for by_lane in sampled.values():
        counts['decode'][f'sites_in_{len(by_lane)}_caches'] += 1
        if len(by_lane) > 1:
            counts['decode']['multi_cache_bytes'] += sum(by_lane.values())
    counts['compile']['distinct_lane_modules'] = sum(map(len, compiled.values()))
    counts['compile']['distinct_modules'] = len(set().union(*compiled.values()))
    c = counts['compile']
    c['cross_lane_extra'] = c['distinct_lane_modules'] - c['distinct_modules']
    c['repeat_local'] = c['total'] - c['distinct_lane_modules']
    if c['repeat_site'] + c['new_pc'] + c['new_mmu'] != c['repeat_local']:
        raise ValueError('compile classification mismatch')
    if counts['batch']['members'] != counts['member']['total']:
        raise ValueError('incomplete batch trace')
    return dict(counts=counts, victims={str(k): v for k, v in sorted(victims.items())})


def analyze(directory):
    result = summarize((directory / 'cache.bin').read_bytes())
    profile = json.loads((directory / 'profile.json').read_text())
    for msg in profile['smp']:
        if 'compiles=' in msg:
            summary = {k: int(v) for k, v in re.findall(r'(\w+)=(\d+)', msg)}
            for group, key in [('compile', 'compiles'), ('peer', 'peer_reuses'), ('local', 'local_reuses')]:
                if result['counts'][group]['total'] != summary.get(key, 0):
                    raise ValueError(f'incomplete {group} trace')
            result['smp'] = summary
    logs = (directory / 'guest.log').read_text()
    result['global'] = [dict(sec=float(t), bytes=int(n)) for t, n in re.findall(
        r'^([\d.]+) .*?\[GlobalCodeCacheReclaimed\].*?reclaimed=(\d+)', logs, re.M)]
    result['release_ms'] = [float(x) for x in re.findall(r'\[boot profile reclaim\] release_ms=([\d.]+)', logs)]
    traced_bytes = sum(n for victim in result['victims'].values() for k, n in victim.items() if k.startswith('bytes_'))
    if traced_bytes != sum(row['bytes'] for row in result['global']):
        raise ValueError('reclaimed bytes do not match the scheduler log')
    result['local_flushes'] = logs.count('[CodeCacheBudgetFlush]')
    result['content'] = profile.get('content')
    result['vcpus'] = profile['vcpus']
    return result


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    args = parser.parse_args()
    print(json.dumps(analyze(args.directory), indent=2))
