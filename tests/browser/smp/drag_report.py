"""Summarize a Settings trace, clipping events to adjacent submits inside each drag."""

import argparse
import csv
import json
import math
import re
import statistics
from bisect import bisect_left, bisect_right
from collections import Counter
from pathlib import Path


def distribution(xs):
    xs = sorted(x for x in xs if x is not None)
    if not xs:
        return None
    return dict(
        n=len(xs),
        median=statistics.median(xs),
        p95=xs[math.ceil(len(xs) * 0.95) - 1],
        maximum=xs[-1],
    )


def active(rows, drags):
    return [r for r in rows if any(d['start'] <= r[0] < d['end'] for d in drags)]


def matched_touches(drags, received):
    # Queue coalescing can discard moves. Match only equal packets in order,
    # within the same gesture. Do not attribute a frame to a particular move.
    delays, sent, delivered = [], 0, 0
    for i, drag in enumerate(drags):
        pending = drag['touches']
        sent += len(pending)
        end = drags[i + 1]['start'] if i + 1 < len(drags) else drag['end'] + 500
        pos = 0
        for t, *packet in received:
            if not drag['start'] <= t < end:
                continue
            delivered += 1
            match = next(
                (j for j in range(pos, len(pending)) if pending[j][1:] == packet and pending[j][0] <= t),
                None,
            )
            if match is not None:
                delays.append(t - pending[match][0])
                pos = match + 1
    return dict(
        sent=sent,
        delivered=delivered,
        matched=len(delays),
        dequeueMs=distribution(delays),
    )


class Timeline:
    """A single stream of synchronous, non-overlapping operations."""

    def __init__(self, spans):
        self.spans = sorted(spans)
        self.starts = [r[0] for r in self.spans]

    def clip(self, lo, hi):
        left = max(0, bisect_right(self.starts, lo) - 1)
        right = bisect_left(self.starts, hi)
        return [(max(lo, t), min(t + ms, hi)) for t, ms in self.spans[left:right] if t + ms > lo]


def longest_span(times, lo, hi):
    points = [lo, *times[bisect_right(times, lo) : bisect_left(times, hi)], hi]
    return max((b - a, a) for a, b in zip(points, points[1:]))


def gap_rows(frames, drags, trace):
    owner, gpu = trace['owner'], trace['gpu']
    waits = Timeline((t, ms) for t, _, ms in trace['waits'])
    fences = Timeline((r[0], r[1]) for r in owner['fences'])
    sleep = Timeline((r[0], r[1]) for r in owner['sleep'])
    draws = Timeline((t, ms) for t, _, ms in trace['indexedDraws'])
    presents = [r for r in gpu['fences'] if r[1] == 5]
    # Window buffers (21) and compositor targets (5) have independent IDs.
    # Count events inside the gap without implying dependency or frame identity.
    finishes = [r[0] for r in gpu['fences'] if r[1] == 21]
    created = [r[0] for r in gpu['fences'] if r[1] == 24]
    indexed = [r[0] for r in gpu['draws']]
    ticks = [r[0] for r in owner['ticks']]
    touches = [r[0] for r in owner['touch']]
    for i, drag in enumerate(drags, 1):
        rows = active(frames, [drag])
        for first, second in zip(rows, rows[1:]):
            lo, hi = first[0], second[0]
            gles = waits.clip(lo, hi)
            dequeue_ms, dequeue_start = longest_span(touches, lo, hi)
            gap = dict(
                drag=i,
                start=lo,
                ms=hi - lo,
                prevDoneMs=first[1] - lo if len(first) > 1 else None,
                ticks=bisect_left(ticks, hi) - bisect_left(ticks, lo),
                touches=bisect_left(touches, hi) - bisect_left(touches, lo),
                sendGapMs=longest_span(drag['inputs'], lo, hi)[0],
                dequeueGapMs=dequeue_ms,
                dequeueGapStart=dequeue_start,
                tickGapMs=longest_span(ticks, lo, hi)[0],
                glesCount=len(gles),
                glesMs=sum(b - a for a, b in gles),
                indexedMs=sum(b - a for a, b in draws.clip(lo, hi)),
                fenceMs=sum(b - a for a, b in fences.clip(lo, hi)),
                sleepMs=sum(b - a for a, b in sleep.clip(lo, hi)),
            )
            gap['otherMs'] = gap['ms'] - gap['glesMs'] - gap['fenceMs'] - gap['sleepMs']
            gap['longestNoGlesMs'] = max(
                b - a for a, b in zip([lo] + [b for _, b in gles], [a for a, _ in gles] + [hi])
            )
            gap['windowFinishes'] = bisect_left(finishes, hi) - bisect_left(finishes, lo)
            first_draw = bisect_left(indexed, lo)
            gap['indexedCalls'] = bisect_left(indexed, hi) - first_draw
            gap['firstIndexedMs'] = indexed[first_draw] - lo if gap['indexedCalls'] else None
            gap['afterFirstIndexedMs'] = hi - indexed[first_draw] if gap['indexedCalls'] else None
            gap['gpuFences'] = bisect_left(created, hi) - bisect_left(created, lo)
            gap['lastFenceToSubmitMs'] = (
                hi - created[bisect_left(created, hi) - 1] if gap['gpuFences'] else None
            )
            # Match only a present that actually encloses the compositor submit.
            present = next(
                (r for r in presents if r[5] is not None and r[0] <= hi <= r[0] + r[5]),
                None,
            )
            gap['encodeMs'] = hi - present[0] if present else None
            yield gap


def summarize(path, group):
    result = json.loads((path / 'result.json').read_text())
    trace = json.loads((path / f'{group}-trace.json').read_text())
    drags = result[group]['drags']
    rows = list(gap_rows(result['frames'], drags, trace))
    if len(rows) != result[group]['intervals']:
        raise ValueError('Frame interval count mismatch')
    owner, gpu = trace['owner'], trace['gpu']
    report = dict(
        touch=matched_touches(drags, owner['touch']),
        tickAgeMs=distribution(t[1] for t in active(owner['ticks'], drags)),
        fences={},
        intervals={},
        slowest=sorted(rows, key=lambda r: -r['ms'])[:5],
    )
    for op in sorted({r[2] for r in owner['fences']}):
        sent = [r for r in active(owner['fences'], drags) if r[2] == op]
        handled = [r for r in active(gpu['fences'], drags) if r[1] == op]
        report['fences'][op] = dict(
            spacingMs=distribution(
                b[0] - a[0]
                for drag in drags
                for events in [active(handled, [drag])]
                for a, b in zip(events, events[1:])
            ),
            replyMs=distribution(r[1] for r in sent),
            pollMs=distribution(r[7] for r in sent if len(r) > 8 and r[8] == 1),
            dispatchMs=distribution(r[5] for r in handled),
            completionMs=distribution(r[6] for r in handled),
        )
    for label, subset in [
        ('all', rows),
        ('upTo50', [r for r in rows if r['ms'] <= 50]),
        ('over50', [r for r in rows if r['ms'] > 50]),
        ('fastFourIndexed', [r for r in rows if r['indexedCalls'] == 4 and r['ms'] <= 50]),
        (
            'slowFourIndexed',
            [r for r in rows if r['indexedCalls'] == 4 and r['ms'] > 50],
        ),
        ('atLeast80', [r for r in rows if r['ms'] >= 80]),
    ]:
        if not subset:
            continue
        report.setdefault('indexedCallCounts', {})[label] = dict(Counter(r['indexedCalls'] for r in subset))
        report['intervals'][label] = {
            key: distribution(r[key] for r in subset)
            for key in rows[0]
            if key not in ('drag', 'start', 'dequeueGapStart')
        }
    report['totalMs'] = {
        key: sum(r[key] for r in rows)
        for key in ('ms', 'glesMs', 'indexedMs', 'fenceMs', 'sleepMs', 'otherMs')
    }
    return report, rows


def cpu_breakdown(path, result, symbols, rows, r2r_symbols=None):
    """Intersect sampled wall time with the profile's touch and long-gap windows."""
    import runpy

    summarize = runpy.run_path(
        str(Path(__file__).resolve().parents[2] / 'android/summarize-browser-cpu-profile.py')
    )
    names = summarize['load_symbols'](symbols)
    managed = summarize['load_symbols'](r2r_symbols) if r2r_symbols else {}
    origin = result['profileNavigationStart'] * 1000
    windows = [(d['start'], d['end']) for d in result['profile']['drags']]
    slow = [(r['start'], r['start'] + r['ms']) for r in rows if r['ms'] > 50]
    output = {}
    for suffix in ['', '-gpu', '-peer']:
        source = path / f'scroll{suffix}.cpuprofile'
        if not source.exists():
            continue
        raw = json.loads(source.read_text())
        start, end = (raw[k] / 1000 - origin for k in ['startTime', 'endTime'])
        if not (
            start <= windows[0][0] < windows[-1][1] <= end
            and abs(result['profileStartedByMs'] - start) < 2000
        ):
            raise ValueError('Cannot align V8 samples with the navigation clock')
        cats, leaves = Counter(), Counter()
        stalls = Counter()
        parents = {child: n['id'] for n in raw['nodes'] for child in n.get('children', [])}
        gaps = [
            (r['dequeueGapStart'], r['dequeueGapStart'] + r['dequeueGapMs'])
            for r in rows
            if r.get('dequeueGapMs', 0) > 50
        ]
        samples = [Counter() for _ in gaps]
        node_map = {}
        for n in raw['nodes']:
            frame = n['callFrame']
            category, name = summarize['attribution'](frame, names)
            if managed and '.r2r.' in frame['url']:
                match = re.fullmatch(r'wasm-function\[(\d+)\]', name)
                if match and int(match[1]) in managed:
                    name = managed[int(match[1])]
                    category = 'CoreCLR R2R managed'
            if suffix == '-gpu' and '.wasm' in frame['url']:
                category = 'ANGLE Wasm'
            for prefix in ('AArch64_RunBrowserRound', 'AArch64_BeginBrowserRound', 'AArch64_AdvanceBrowserRound'):
                if name.startswith(prefix):
                    category = prefix
                    break
            node_map[n['id']] = category, name
        t = previous = start
        for idx, delta in zip(raw['samples'], raw['timeDeltas']):
            t += delta / 1000
            # V8 can report a negative delta. Never count a time span twice.
            if t <= previous:
                continue
            a, previous = previous, t
            category, name = node_map[idx]
            weight = sum(max(0, min(t, hi) - max(a, lo)) for lo, hi in windows)
            for (lo, hi), counts in zip(gaps, samples):
                overlap = min(t, hi) - max(a, lo)
                if overlap > 0:
                    counts[idx] += overlap
            cats[category] += weight
            leaves[name] += weight
            stalls[category] += sum(max(0, min(t, hi) - max(a, lo)) for lo, hi in slow)

        def percent(values):
            total = sum(values.values())
            return {k: round(100 * v / total, 2) for k, v in values.most_common(16) if v}

        details = []
        for (lo, hi), counts in zip(gaps, samples):
            leaf, stack = Counter(), Counter()
            for idx, ms in counts.items():
                leaf[node_map[idx][1]] += ms
                seen = set()
                while idx is not None:
                    seen.add(node_map[idx][1])
                    idx = parents.get(idx)
                for method in sorted(seen):
                    if method != '(root)':
                        stack[method] += ms
            details.append(
                dict(
                    start=lo,
                    ms=hi - lo,
                    topLeafMs=dict(leaf.most_common(6)),
                    inclusiveMs={k: v for k, v in stack.most_common() if v >= (hi - lo) * 0.05}
                    if not suffix
                    else {},
                )
            )
        output[suffix.lstrip('-') or 'owner'] = dict(
            dequeueGapsOver50=details,
            sampledMs=sum(cats.values()),
            start=start,
            end=end,
            activePercent=percent(cats),
            topLeaves=percent(leaves),
            over50Ms=sum(stalls.values()),
            over50Percent=percent(stalls),
        )
    return output


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('path', type=Path)
    parser.add_argument('--group', choices=('scroll', 'profile'), default='scroll')
    parser.add_argument('--symbols', type=Path, help='Native Wasm symbol map for the same publish')
    parser.add_argument(
        '--r2r-symbols', type=Path, help='Composite R2R symbol map matching the sampled Wasm code section'
    )
    args = parser.parse_args()
    if args.symbols and args.group != 'profile':
        parser.error('--symbols requires --group profile')
    if args.r2r_symbols and not args.symbols:
        parser.error('--r2r-symbols requires --symbols')
    summary, rows = summarize(args.path, args.group)
    if args.symbols and args.group == 'profile':
        result = json.loads((args.path / 'result.json').read_text())
        summary['cpu'] = cpu_breakdown(args.path, result, args.symbols, rows, args.r2r_symbols)
    prefix = args.path / f'{args.group}-intervals'
    prefix.with_suffix('.json').write_text(json.dumps(summary, indent=2) + '\n')
    with prefix.with_suffix('.csv').open('w', newline='') as f:
        writer = csv.DictWriter(f, fieldnames=list(rows[0]), lineterminator='\n')
        writer.writeheader()
        writer.writerows(rows)
