#!/usr/bin/env python3
"""Adapt a full Stage 2 tar to the existing, unmodified Native runner fixture layout."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tarfile

# The original runner always mounts these fixture files. Use the actual source
# binaries/configuration, plus only its diagnostic service declarations.
HARNESS_RC = b'''
# Disposable Native lifecycle harness, not part of the source image.
service podish_home_probe /system/bin/sh /podish-desktop/home-probe.sh
    user root
    group root system
    disabled
    oneshot

on property:hwservicemanager.ready=true && property:init.svc.vendor.gralloc-2-0=running
    start podish_home_probe

service podish_logcat /system/bin/logcat -b all -v brief -f /podish-desktop/logcat.txt
    disabled
    oneshot
    user root

on property:init.svc.logd=running
    start podish_logcat

# Same diagnostic timing/ART runtime knobs as the original Native harness.
on early-init
    setprop dalvik.vm.usejit false
    setprop ro.hw_timeout_multiplier 4
    setprop dalvik.vm.extra-opts -Xnorelocate
'''

GRAPHICS = {
    'hwcomposer.podish.so': '/vendor/lib64/hw/hwcomposer.podish.so',
    'egl-host/libGLES_podish_host.so': '/vendor/lib64/egl/libGLES_podish_host.so',
    'egl-host/libGLES_podish_thunks.so': '/vendor/lib64/egl/libGLES_podish_thunks.so',
}


def digest(path):
    sha = hashlib.sha256()
    with path.open('rb') as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            sha.update(chunk)
    return sha.hexdigest()


def prepare(rootfs, output, graphics, dotnet, cli):
    output.mkdir(parents=True)
    state, trial = output / 'android-state', output / 'android-trial'
    state.mkdir()
    services = trial / 'services'
    services.mkdir(parents=True)
    (trial / 'fuse-connections').mkdir()
    records = {}
    with tarfile.open(rootfs, 'r:') as tar:
        names = {m.name.removeprefix('./'): m for m in tar}
        for path, name in {
            'system/bin/init': 'init',
            'system/etc/init/hw/init.rc': 'init.rc',
            'vendor/etc/init/boringssl_self_test.rc': 'boringssl.rc',
        }.items():
            member = names[path]
            if not member.isfile():
                raise ValueError(f'Expected source regular file: {path}')
            data = tar.extractfile(member).read()
            if name == 'init.rc':
                data += HARNESS_RC
            target = trial / name
            target.write_bytes(data)
            target.chmod(member.mode)
            records[name] = {'source_path': path, 'sha256': digest(target)}
        # Stage 2 provides its own gralloc, GPU configuration, libandroid_runtime,
        # vold, netd, services JAR and preopt files. Never copy stock overrides.
        if 'vendor/lib64/hw/gralloc.podish.so' not in names:
            raise ValueError('Expected source-built gralloc.podish.so')
        # Match the original runner's EGL directory mount: the runtime must
        # subsequently overmount its generated thunks file inside this dir.
        # Keep all of the source-built EGL drivers, rather than hiding them.
        egl = services / 'egl-host'
        egl.mkdir()
        for name, member in names.items():
            if not name.startswith('vendor/lib64/egl/'):
                continue
            relative = Path(name).relative_to('vendor/lib64/egl')
            target = egl / relative
            if member.isdir():
                target.mkdir(parents=True, exist_ok=True)
            elif member.isfile():
                target.parent.mkdir(parents=True, exist_ok=True)
                with target.open('wb') as stream:
                    shutil.copyfileobj(tar.extractfile(member), stream)
                target.chmod(member.mode)
                records[str(target.relative_to(services))] = {'source_path': name, 'sha256': digest(target)}
            else:
                raise ValueError(f'Unexpected EGL subtree member: {name}')
    for source, target in GRAPHICS.items():
        path = services / source
        if path.exists():
            raise ValueError(f'Graphics adapter would overwrite source-built file: {source}')
        shutil.copy2(graphics / source, path)
        records[source] = {'target': target, 'sha256': digest(path)}
    volumes = ['hwcomposer.podish.so:/vendor/lib64/hw/hwcomposer.podish.so:ro',
               'egl-host:/vendor/lib64/egl:ro']
    (services / 'volumes.txt').write_text('\n'.join(volumes) + '\n')
    subprocess.run([str(dotnet), str(cli), '--root', str(state / '.fiberpod'),
                    'import', str(rootfs), 'localhost/podish-redroid13:stock'],
                   cwd=state, check=True)
    (output / 'fixture-provenance.json').write_text(json.dumps({
        'rootfs_sha256': digest(rootfs), 'artifacts': records,
        'note': 'Stock reference name required by the unmodified runner; content is full Stage 2.'
    }, indent=2) + '\n')


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for name in ('rootfs', 'output', 'graphics', 'dotnet', 'cli'):
        p.add_argument(name, type=lambda s: Path(s).expanduser().resolve())
    a = p.parse_args()
    prepare(a.rootfs, a.output, a.graphics, a.dotnet, a.cli)


if __name__ == '__main__':
    main()
