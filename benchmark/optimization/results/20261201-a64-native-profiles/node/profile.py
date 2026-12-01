#!/usr/bin/env python3
"""Run and validate one Node timing or profiling arm from the macOS host."""

import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import re
import resource
import shlex
import subprocess
import time


HERE = Path(__file__).resolve().parent
FROZEN_STDOUT = 'minification validated'
MINIFIED_SHA = '271d6d2918f7dd64273be432df8b0870b7f5116c3824492e693b43617ef5536a'
ASYNC_CHECK = 'node-check=2755658240,2063620608'
WORKERS_CHECK = 'smp-node-check=[[2201625062,6977854],[2537115533,6977971],[1438398318,6977913],[930389162,6977971]]'
NODE_IMAGE = 'docker.io/library/node:16-bullseye-slim'
V8_TRACE = ['--trace-opt', '--trace-concurrent-recompilation', '--concurrent-recompilation']
TRACE_CATEGORIES = 'v8,v8.execute,disabled-by-default-v8.compile,disabled-by-default-v8.gc,node.worker'


def command_for(args):
    if args.workload in ('cold', 'phase', 'steady'):
        path = HERE / 'minify-phases.cjs'
        source = path.read_text() if args.workload != 'cold' else None
        command = ['/opt/bench/node', '--random-seed=20261119']
        vcpus = 1
        root_name = 'panel'
        script = 'cd /opt/bench/webpack; '
        if args.workload == 'cold':
            script += 'set -- "$@" -e "$(cat /opt/nested-training/minify.cjs)"; '
        else:
            if args.workload == 'steady':
                script += 'export MINIFY_ROUNDS=80; '
    else:
        vcpus = args.vcpus
        root_name = 'node'
        source = None
        command = ['/usr/local/bin/node', *V8_TRACE]
        fixture = ['/benchmark/acceptance-node.js'] if args.workload == 'async' else ['/benchmark/shared-node.js', '256']
        script = 'set -- "$@" ' + shlex.join(fixture) + '; '

    profile_path = '/tmp/' + args.profile_name
    if args.capture == 'js':
        command += ['--cpu-prof', '--cpu-prof-interval=1000', '--cpu-prof-dir=' + profile_path]
    elif args.capture == 'ticks':
        command += ['--prof', '--logfile=' + profile_path + '/v8.log']
    elif args.capture == 'timeline':
        command += ['--trace-gc-nvp', '--trace-event-categories=' + TRACE_CATEGORIES,
                    '--trace-event-file-pattern=' + profile_path + '/trace-${pid}-${rotation}.json']
    elif args.capture == 'perf':
        command += ['--perf-basic-prof']

    if source is not None:
        command += ['-e', source]
    if args.repeats == 1:
        if root_name == 'node':
            return root_name, vcpus, [*command, *fixture]
        script += 'exec "$@"'
    else:
        script += f'for ((ordinal=0; ordinal<{args.repeats}; ordinal++)); do "$@"; done'
    return root_name, vcpus, ['/bin/bash', '--noprofile', '--norc', '-ec', script, 'node-profile', *command]


def validate(args, log):
    if args.workload in ('cold', 'phase', 'steady'):
        outputs = re.findall(r'^minification validated$', log, re.M)
        if len(outputs) != args.repeats:
            raise RuntimeError('frozen minification output failed')
        result = dict(stdout_sha256=hashlib.sha256((FROZEN_STDOUT + '\n').encode()).hexdigest())
        if args.workload != 'cold':
            phases = [json.loads(line) for line in log.splitlines() if line.startswith('{"rounds":')]
            rounds = 80 if args.workload == 'steady' else 1
            if len(phases) != args.repeats or any(
                    row['digest'] != MINIFIED_SHA or row['rounds'] != rounds for row in phases):
                raise RuntimeError('minified JavaScript digest or round count failed')
            result['phases'] = phases
        return result
    expected = ASYNC_CHECK if args.workload == 'async' else WORKERS_CHECK
    if log.splitlines().count(expected) != args.repeats:
        raise RuntimeError('worker checksum failed')
    queued = re.findall(r'^.*(?:marking|queued).*smpHot.*concurrent.*$', log, re.M | re.I)
    completed = re.findall(r'^.*completed optimizing.*smpHot.*$', log, re.M)
    if not queued or not completed:
        raise RuntimeError('concurrent TurboFan verification failed')
    result = dict(check=expected, turbo_fan_queued=len(queued), turbo_fan_completed=len(completed))
    if args.workload == 'workers':
        work_ns = [int(value) for value in re.findall(r'^work-ns=(\d+)$', log, re.M)]
        if len(work_ns) != args.repeats:
            raise RuntimeError('missing worker work time')
        result['work_ns'] = work_ns
    return result


def run_podish(args, output, root_name, vcpus, guest):
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(('FIBERCPU_', 'PODISH_', 'DYLD_', 'DOTNET_STARTUP_HOOKS'))}
    env.update(PODISH_SKIP_BLOCKS_EXPORT='1', DOTNET_TieredCompilation='0', LC_ALL='C')
    command = [str(args.sdk / 'dotnet'), str(args.cli), 'run', '--rm', '--log-driver', 'none', '--vcpus', str(vcpus)]
    if args.jit_mode:
        command.append('-XX:JitMode=' + args.jit_mode)
    if args.pipeline:
        command.append('-XX:LlvmPipeline=' + args.pipeline)
    for name, value in args.env:
        env[name] = value
    if args.capture == 'jit':
        env['FIBERCPU_LLVM_JIT_SCHEDULER_TRACE'] = str(output / 'scheduler.csv')
    if args.capture == 'engine':
        env['FIBERCPU_ARM_JIT_PROFILE'] = str(output / 'engine.csv')
        if args.guest_pc:
            env['FIBERCPU_GCC_GUEST_PROFILE'] = str(output / 'guest-pc.csv')
    if args.capture in ('js', 'timeline', 'ticks'):
        profile = output / 'profile'
        profile.mkdir(exist_ok=True)
        command += ['-v', f'{profile}:/tmp/{args.profile_name}:rw']
    if root_name == 'panel':
        command += ['--rootfs', str(args.panel_root), '--memory', '1G']
        cwd = args.cli.parent
    else:
        command += ['--fs-backend', 'overlay-tmpfs', '--platform', 'linux/arm64',
                    '-v', './podish-native-gap-input:/benchmark:ro', NODE_IMAGE]
        cwd = args.store
    command += ['--', *guest]
    (output / 'command.txt').write_text(shlex.join(command) + '\n')
    sampler = None
    mapping = None
    with (output / 'run.log').open('wb') as log:
        started = time.monotonic()
        process = subprocess.Popen(command, cwd=cwd, env=env, stdin=subprocess.DEVNULL, stdout=log,
                                   stderr=subprocess.STDOUT)
        if args.capture == 'host':
            time.sleep(args.sample_delay)
            sampler = subprocess.Popen(['/usr/bin/sample', str(process.pid), str(args.sample_seconds), '1',
                                        '-file', str(output / 'host.sample')], stdout=log, stderr=log)
            if args.map_delay is not None:
                time.sleep(args.map_delay)
                with (output / 'vmmap.txt').open('wb') as vmmap:
                    mapping = subprocess.Popen(['/usr/bin/vmmap', '-w', str(process.pid)], stdout=vmmap,
                                               stderr=subprocess.STDOUT)
        status = process.wait(timeout=240)
        elapsed = time.monotonic() - started
        if sampler is not None:
            sampler.wait(timeout=30)
        if mapping is not None:
            mapping.wait(timeout=30)
    usage = resource.getrusage(resource.RUSAGE_CHILDREN)
    return status, elapsed, usage


def native_command(args, output, root_name, vcpus, guest):
    root = str(args.vm_root / root_name)
    orb = [str(args.orb), '-m', args.vm, 'sudo', '-n']
    command = ['/usr/bin/taskset', '-c', '0' if vcpus == 1 else f'0-{vcpus - 1}', '/usr/sbin/chroot', root,
               '/usr/bin/env', '-i', 'LC_ALL=C', 'LANG=C', 'TZ=UTC', 'HOME=/root',
               'PATH=/usr/local/bin:/usr/bin:/bin', *guest]
    if args.capture == 'wall':
        # Measure inside the VM, with SSH/OrbStack command transport excluded.
        timer = ('import resource,subprocess,sys,time; start=time.monotonic_ns(); '
                 'code=subprocess.call(sys.argv[1:]); '
                 'print(f"node-profile-real={(time.monotonic_ns()-start)/1e9:.9f}"); '
                 'usage=resource.getrusage(resource.RUSAGE_CHILDREN); '
                 'print(f"node-profile-cpu={usage.ru_utime:.9f},{usage.ru_stime:.9f}"); sys.exit(code)')
        native = shlex.join(['/usr/bin/python3', '-c', timer, *command])
    elif args.capture == 'perf':
        capture = '/mnt/mac' + str(output / 'perf.data')
        record = [args.perf, 'record', '-e', 'cpu-clock:u', '-F', '997', '-o', capture, '--', *command]
        report = [args.perf, 'report', '-i', capture, '--stdio', '--no-children', '--percent-limit', '0.1', '-n',
                  '--sort', 'comm,dso,symbol', '--symfs', root]
        native = shlex.join(record) + '\n' + shlex.join(report) + ' > ' + shlex.quote('/mnt/mac' + str(output / 'perf.txt'))
        native += '\n' + shlex.join(report[:-2]) + ' > ' + shlex.quote('/mnt/mac' + str(output / 'perf-direct.txt'))
    else:
        profile = root + '/tmp/' + args.profile_name
        native = '\n'.join([shlex.join(['mkdir', profile]), shlex.join(command),
                            shlex.join(['cp', '-r', profile, '/mnt/mac' + str(output / 'profile')])])
    script = 'set -eu\n' + native
    (output / 'command.txt').write_text(script + '\n')
    return [*orb, '/bin/bash', '-c', script]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('arm', choices=('native', 'podish'))
    parser.add_argument('workload', choices=('cold', 'phase', 'steady', 'async', 'workers'))
    parser.add_argument('capture', choices=('wall', 'host', 'perf', 'js', 'ticks', 'timeline', 'jit', 'engine'))
    parser.add_argument('output', type=Path)
    parser.add_argument('--workspace', type=Path, required=True)
    parser.add_argument('--runtime', type=Path, required=True)
    parser.add_argument('--vm-root', type=Path, required=True)
    parser.add_argument('--cli', type=Path)
    parser.add_argument('--vm', default='fibercpu-coremark')
    parser.add_argument('--orb', type=Path, default=Path.home() / '.orbstack/bin/orb')
    parser.add_argument('--perf', default='/usr/lib/linux-tools/6.8.0-151-generic/perf')
    parser.add_argument('--jit-mode', choices=('off', 'exact', 'region'))
    parser.add_argument('--pipeline')
    parser.add_argument('--env', nargs=2, default=[], action='append')
    parser.add_argument('--repeats', type=int, default=1)
    parser.add_argument('--vcpus', type=int, default=4)
    parser.add_argument('--sample-delay', type=float, default=0.3)
    parser.add_argument('--sample-seconds', type=int, default=3)
    parser.add_argument('--map-delay', type=float, help='seconds from sample launch to host vmmap snapshot')
    parser.add_argument('--guest-pc', action='store_true', help='sample guest AArch64 PCs in an engine diagnostic run')
    args = parser.parse_args()
    if args.capture in ('host', 'jit', 'engine') and args.arm != 'podish' or args.capture == 'perf' and args.arm != 'native':
        parser.error('capture mode does not match arm')
    args.sdk = args.runtime / 'sdk11'
    args.store = args.runtime / 'store'
    args.panel_root = args.workspace / 'panel-root'
    args.cli = args.cli or args.workspace / 'delivery-cli/Podish.Cli.dll'
    args.cli = args.cli.resolve()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    args.profile_name = 'podish-node-profile-' + hashlib.sha256(str(output).encode()).hexdigest()[:12]
    root_name, vcpus, guest = command_for(args)
    if args.arm == 'podish':
        status, elapsed, usage = run_podish(args, output, root_name, vcpus, guest)
    else:
        start = time.monotonic()
        with (output / 'run.log').open('wb') as log:
            status = subprocess.run(native_command(args, output, root_name, vcpus, guest), stdin=subprocess.DEVNULL,
                                    stdout=log, stderr=subprocess.STDOUT, timeout=240).returncode
        elapsed = time.monotonic() - start
    log = (output / 'run.log').read_text(errors='replace')
    if status:
        raise RuntimeError(f'{args.arm} exited {status}, see {output / "run.log"}')
    result = dict(arm=args.arm, workload=args.workload, capture=args.capture, vcpus=vcpus, repeats=args.repeats,
                  **validate(args, log))
    if args.arm == 'podish':
        result['wall_s'] = elapsed
        if args.capture == 'wall':
            result.update(process_user_s=usage.ru_utime, process_system_s=usage.ru_stime)
    else:
        match = re.search(r'^node-profile-real=([\d.]+)$', log, re.M)
        if match:
            result['wall_s'] = float(match[1])
        match = re.search(r'^node-profile-cpu=([\d.]+),([\d.]+)$', log, re.M)
        if match:
            result.update(process_user_s=float(match[1]), process_system_s=float(match[2]))
    if args.capture == 'jit':
        trace = (output / 'scheduler.csv').read_text().splitlines()
        result['scheduler_events'] = Counter(line.partition(',')[0] for line in trace)
        result['llvm_worker_cpu_ns'] = [int(line.split(',')[1]) for line in trace if line.startswith('worker_cpu_ns,')]
    if args.capture == 'engine' and not (output / 'engine.csv').is_file():
        raise RuntimeError('engine capture requires the AArch64 attribution diagnostic build')
    (output / 'result.json').write_text(json.dumps(result, indent=2) + '\n')
    print(json.dumps(result), flush=True)


if __name__ == '__main__':
    main()
