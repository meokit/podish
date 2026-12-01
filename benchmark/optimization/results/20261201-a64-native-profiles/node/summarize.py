#!/usr/bin/env python3
"""Reduce Node profiles to sample counts and per-isolate timelines."""

from collections import Counter, defaultdict
import json
from pathlib import Path
import re
import sys


SAMPLE_FRAME = re.compile(r'^([ +!|:]*?)(\d+) (.+?)  \(in (.+?)\)')
SAMPLE_THREAD = re.compile(r'^    (\d+) Thread_\d+(.*)$')
WAIT_LEAVES = {'__psynch_cvwait', '__workq_kernreturn', '__open_nocancel', 'mach_msg2_trap',
               '__poll_nocancel', '__read_nocancel', 'semaphore_wait_trap', 'semaphore_timedwait_trap',
               '__ulock_wait', '__ulock_wait2', '__semwait_signal', '__select', 'kevent', '__sigsuspend_nocancel'}
COMPILE_STACKS = ('::CompilationPool::CompilationPool', '::OptimizeLLVMFunction', '::arm_jit::Compile')
ENGINE_STACKS = ('::aarch64::RunCooperative', '::aarch64::RunDispatch', '::aarch64::Run(', 'AArch64_Run')
COMPILED_STACKS = ('::RunArmCompiled', '::ExecuteArmCompiled', '::TryRunArm', '::RunLLVMArmCompiled')


def host_profile(path, arena=None):
    totals = Counter()
    leaves = defaultdict(Counter)
    thread_totals = Counter()
    stack = []
    thread = 'unlabelled'
    expected_samples = 0

    def close(depth):
        while stack and stack[-1][0] >= depth:
            _, count, symbol, module, child_count, address = stack.pop()
            if stack:
                stack[-1][4] += count
            exclusive = count - child_count
            if exclusive <= 0:
                continue
            chain = tuple(entry[2] for entry in stack)
            contains = lambda signatures: any(signature in frame for frame in chain + (symbol,) for signature in signatures)
            if symbol in WAIT_LEAVES:
                category = 'wait or kernel leaf'
            elif arena and address is not None and arena[0] <= address < arena[1]:
                category = 'emitted Podish code'
            elif contains(COMPILE_STACKS) or module == 'libLLVM.dylib':
                category = 'LLVM compilation'
            elif contains(ENGINE_STACKS):
                if contains(COMPILED_STACKS) or module == '<unknown binary>':
                    category = 'unresolved under native engine or emitted code'
                elif module == 'libfibercpu.dylib':
                    category = 'native interpreter and dispatch'
                else:
                    category = 'engine callback or native runtime'
            elif symbol == 'ThreadNative_SpinWait':
                category = 'managed spin wait'
            elif module == 'libfibercpu.dylib':
                category = 'other libfibercpu'
            else:
                category = 'other host'
            totals[category] += exclusive
            leaves[category][f'{symbol} ({module})'] += exclusive
            thread_totals[thread, category] += exclusive

    for line in path.read_text(errors='replace').splitlines():
        if line.startswith('Total number in stack'):
            break
        if match := SAMPLE_THREAD.match(line):
            close(0)
            thread = match[2].strip().lstrip(': ') or 'unlabelled'
            expected_samples += int(match[1])
        elif match := SAMPLE_FRAME.match(line):
            prefix, count, symbol, module = match.groups()
            depth = len(prefix)
            close(depth)
            pc = re.search(r'\[0x([\da-f]+)[,\]]', line[match.end():])
            stack.append([depth, int(count), symbol, module, 0, int(pc[1], 16) if pc else None])
    close(0)
    if sum(totals.values()) != expected_samples:
        raise ValueError(f'sample tree did not account for all thread observations in {path}')
    return {'thread_sample_categories': dict(totals),
            'selected_leaf_counts': {key: counter.most_common(14) for key, counter in leaves.items()},
            'thread_categories': {f'{label} / {category}': count for (label, category), count in thread_totals.items()}}


def js_profile(path):
    profile = json.loads(path.read_text())
    frames = {node['id']: node['callFrame'] for node in profile['nodes']}
    parents = {child: node['id'] for node in profile['nodes'] for child in node.get('children', [])}
    clock = Counter()
    hits = Counter()
    leaf = defaultdict(Counter)
    for pc, delta in zip(profile['samples'], profile['timeDeltas'], strict=True):
        frame = frames[pc]
        function = frame['functionName']
        urls = []
        functions = []
        cursor = pc
        while cursor:
            urls.append(frames[cursor]['url'])
            functions.append(frames[cursor]['functionName'])
            cursor = parents.get(cursor)
        if function in ('(idle)', '(program)', '(garbage collector)', '(root)'):
            category = function
        elif any('/terser/' in url for url in urls):
            if 'minify' in functions:
                category = 'Terser minify stack'
            else:
                category = 'Terser module stack'
        elif 'processChunkSync' in functions or 'zlibBufferSync' in functions:
            category = 'zlib synchronous binding stack'
        elif 'smpHot' in functions:
            category = 'worker input generation'
        elif any(url.endswith('/shared-node.js') for url in urls):
            category = 'other shared worker script stack'
        elif any('/enhanced-resolve/' in url for url in urls):
            category = 'enhanced-resolve stack'
        else:
            category = 'other JavaScript stack'
        clock[category] += delta
        hits[category] += 1
        leaf[category][function or '(anonymous)'] += 1
    return {'samples': len(profile['samples']), 'duration_us': profile['endTime'] - profile['startTime'],
            'category_sample_counts': dict(hits), 'category_timestamp_deltas_us': dict(clock),
            'top_leaves': {key: counts.most_common(8) for key, counts in leaf.items()}}


def timeline(path):
    events = json.loads(path.read_text())['traceEvents']
    counts = Counter()
    durations = Counter()
    starts = defaultdict(list)
    threads = {}
    for event in events:
        name, phase = event['name'], event['ph']
        if name == 'thread_name':
            threads[event['tid']] = event.get('args', {}).get('name')
        if name in ('process_name', 'thread_name') or phase == 'M':
            continue
        counts[name, phase] += 1
        if phase == 'B':
            starts[event['tid'], name].append(event['ts'])
        elif phase == 'E' and starts[event['tid'], name]:
            durations[name] += event['ts'] - starts[event['tid'], name].pop()
        elif phase == 'X':
            durations[name] += event['dur']
    return {'event_counts': {f'{name} / {phase}': count for (name, phase), count in counts.items()},
            'summed_event_us': dict(durations), 'threads': threads}


def perf_profile(path):
    text = path.read_text(errors='replace')
    rows = []
    for line in text.splitlines():
        if match := re.match(r'\s*([\d.]+)%\s+(\d+)\s+(\S+)\s+(.*?)\s+\[[.k]\]\s+(.*?)\s+.*', line):
            share, samples, command, library, symbol = match.groups()
            # perf pads the symbol column, independently of internal spaces in demangled symbols.
            symbol = re.split(r'\s{2,}', re.split(r'\[[.k]\]', line, maxsplit=1)[-1].strip(), maxsplit=1)[0]
            rows.append([float(share), int(samples), command, library, symbol])
    return {'lost': int(re.search(r'Total Lost Samples: (\d+)', text)[1]),
            'event_count_approx_ns': int(re.search(r'Event count \(approx.\): (\d+)', text)[1]),
            'top_32': rows[:32]}


def reduce(arm):
    result_file = arm / 'result.json'
    output = json.loads(result_file.read_text()) if result_file.is_file() else {}
    log = arm / 'run.log'
    if not output and log.is_file():
        output['failure_log_excerpt'] = log.read_text(errors='replace').splitlines()[:16]
    if output.get('capture') == 'timeline':
        log_text = log.read_text(errors='replace')
        pauses = [float(value) for value in re.findall(r'\bpause=([\d.]+)', log_text)]
        output['gc_nvp'] = {'pauses': len(pauses), 'summed_pause_ms': round(sum(pauses), 3),
                            'max_pause_ms': max(pauses, default=0)}
        output['smp_hot_optimize_times_ms'] = [list(map(float, match)) for match in re.findall(
            r'\bsmpHot\b[^\n]*?\btook ([\d.]+), ([\d.]+), ([\d.]+) ms', log_text)]
    for path in (arm / 'profile').glob('*.cpuprofile'):
        thread = path.name.split('.')[-3]
        output.setdefault('v8_cpu_profiles', {})[thread] = js_profile(path)
    for path in (arm / 'profile').glob('trace-*.json'):
        output.setdefault('v8_timelines', {})[path.name] = timeline(path)
    if (arm / 'host.sample').is_file():
        arena = None
        if (arm / 'vmmap.txt').is_file():
            mappings = re.findall(r'^Untagged\s+([\da-f]+)-([\da-f]+)\s+\[128\.0M[^\]]+\] rwx/rwx',
                                  (arm / 'vmmap.txt').read_text(), re.M)
            if len(mappings) == 1:
                arena = tuple(int(address, 16) for address in mappings[0])
                output['host_jit_arena'] = [hex(address) for address in arena]
        output['host_samples'] = host_profile(arm / 'host.sample', arena)
    if (arm / 'perf.txt').is_file():
        output['perf_samples'] = perf_profile(arm / 'perf.txt')
        match = re.search(r'\((\d+) samples\)', log.read_text(errors='replace'))
        if match:
            output['perf_samples']['samples'] = int(match[1])
    if (arm / 'engine.csv').is_file():
        totals = {}
        for line in (arm / 'engine.csv').read_text().splitlines():
            if line.startswith('total,'):
                _, name, value = line.split(',')
                totals[name] = int(value)
        if totals:
            output['arm_engine_totals'] = totals
    if (arm / 'guest-symbols.json').is_file():
        output['guest_elf_symbols'] = json.loads((arm / 'guest-symbols.json').read_text())
    return output


if __name__ == '__main__':
    print(json.dumps({arm.name: reduce(arm) for path in sys.argv[1:] if (arm := Path(path)).is_dir()}, indent=2))
