#!/usr/bin/env python3
"""Run alternating Native guest comparisons. Backend selection comes from environment."""
import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time

p = argparse.ArgumentParser(description=__doc__)
p.add_argument('baseline', help='baseline CLI dll')
p.add_argument('candidate', help='candidate CLI dll')
p.add_argument('android_root', help='Android 13 rootfs')
p.add_argument('ndk_clang', help='AArch64 Android NDK clang')
p.add_argument('glue', help='generated glue directory containing egl/')
p.add_argument('output', help='new output directory')
p.add_argument('--runs', type=int, default=3)
p.add_argument('--iterations', type=int, default=5)
p.add_argument('--timeout', type=int, default=120)
p.add_argument('--freestanding-clang', help='clang with AArch64 Android target and lld; use Bionic from rootfs')
a = p.parse_args()
if not 1 <= a.runs <= 20 or not 1 <= a.iterations <= 100 or a.timeout < 1:
    p.error('invalid run count, iteration count or timeout')
out = Path(a.output).resolve()
out.mkdir(parents=True, exist_ok=False)
android, glue = Path(a.android_root).resolve(), Path(a.glue).resolve() / 'egl'
here = Path(__file__).resolve().parent
repo = here.parent.parent
with tempfile.TemporaryDirectory(prefix='native-transfer-') as temp:
    root = Path(temp) / 'root'
    runtime = 'apex/com.android.runtime'
    for path in (runtime + '/bin', runtime + '/lib64/bionic', 'system/bin', 'system/lib64', 'vendor/lib64/egl'):
        (root / path).mkdir(parents=True, exist_ok=True)
    shutil.copy2(android / runtime / 'bin/linker64', root / runtime / 'bin/linker64')
    for lib in (android / runtime / 'lib64/bionic').glob('*.so'):
        shutil.copy2(lib, root / runtime / 'lib64/bionic')
    (root / 'system/bin/linker64').symlink_to('/' + runtime + '/bin/linker64')
    for lib in ('libc', 'libdl', 'libm', 'libdl_android'):
        (root / 'system/lib64' / (lib + '.so')).symlink_to('/' + runtime + '/lib64/bionic/' + lib + '.so')
    shutil.copy2(glue / 'libGLES_podish_host.so', root / 'vendor/lib64/egl')
    (root / 'vendor/lib64/egl/libGLES_podish_thunks.so').touch()
    common = ['-O2', '-Wall', '-Wextra', '-Werror', '-I' + str(repo / 'graphics/guest/include')]
    if a.freestanding_clang:
        command = [a.freestanding_clang, '--target=aarch64-linux-android30', '-ffreestanding', '-fPIE', '-nostdlib', '-fuse-ld=lld', '-DPODISH_FREESTANDING', '-I' + str(here / 'native-transfer-freestanding'), *common, '-Wl,--dynamic-linker=/system/bin/linker64', '-Wl,-e,_start', '-pie', str(here / 'native-transfer-freestanding/start.S'), str(here / 'native-transfer-contract.c'), str(glue / 'libGLES_podish_host.so'), str(glue / 'libGLES_podish_thunks.so'), str(root / runtime / 'lib64/bionic/libc.so'), '-o', str(root / 'probe')]
    else:
        command = [a.ndk_clang, *common, str(here / 'native-transfer-contract.c'), str(glue / 'libGLES_podish_host.so'), str(glue / 'libGLES_podish_thunks.so'), '-o', str(root / 'probe')]
    subprocess.run(command, check=True)
    with (out / 'metadata.txt').open('w') as f:
        for name, path in [('baseline', a.baseline), ('candidate', a.candidate), ('fixture', root / 'probe')]:
            path = Path(path).resolve(); f.write(f'{name}={path} sha256={hashlib.sha256(path.read_bytes()).hexdigest()}\n')
        f.write(f'backend={os.environ.get("PODISH_HOST_GL_BACKEND", "angle")} runs={a.runs} iterations={a.iterations} timeout={a.timeout}\n')
    backend = os.environ.get("PODISH_HOST_GL_BACKEND", "angle").lower()
    failed = False
    for run in range(a.runs):
        # Alternate order to reduce monotonic drift.
        variants = [('baseline', a.baseline), ('candidate', a.candidate)]
        if run % 2: variants.reverse()
        for name, cli in variants:
            command = [os.environ.get('DOTNET', 'dotnet'), str(Path(cli).resolve()), 'run', '--rm', '--network', 'private', '--gles', '--rootfs', str(root), '-e', 'LD_LIBRARY_PATH=/vendor/lib64/egl', '--', '/probe', str(a.iterations)]
            start = time.time()
            try:
                result = subprocess.run(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=a.timeout)
                text = result.stdout.decode('utf-8', 'replace'); status = result.returncode
            except subprocess.TimeoutExpired as e:
                text = (e.stdout or b'').decode('utf-8', 'replace'); status = 124
            (out / f'{run:02d}-{name}.log').write_text(text)
            renderer_ok = any(line.startswith("RENDERER ") and backend in line.lower()
                              for line in text.splitlines())
            ok = status == 0 and 'PASS native-transfer-contract' in text and renderer_ok
            print(f'{run} {name} status={status} pass={ok} wall_s={time.time()-start:.2f}', flush=True)
            failed |= not ok
    if failed: raise SystemExit(1)
