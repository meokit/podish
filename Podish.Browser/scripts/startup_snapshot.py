#!/usr/bin/env python3
"""Package and verify a qualified, externally captured Browser startup snapshot.

Capture and qualification belong to the real-runtime test harness. This tool
never creates a snapshot or claims a test passed; it binds its outputs to the
release inputs so deploy-only retries cannot mix releases.
"""
import argparse
import hashlib
import json
from pathlib import Path
import shutil

MAGIC = b'PODISHSNAP1\n'
FIELDS = ('architecture', 'imageDigest', 'indexDigest', 'mountFingerprint', 'deviceAbi',
          'displayBackend', 'dataMode', 'snapshotAbi')
CHECKS = ('cleanProfile', 'emptyData', 'noExternalCredentials', 'freshWorkerRestore',
          'visibleFrameAndTouch', 'independentInstances', 'endToEndFaster')


def digest(path):
    with path.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()


def tree_digest(root):
    h = hashlib.sha256()
    for p in sorted(root.rglob('*')):
        if p.is_symlink():
            raise ValueError('Runtime tree contains a symlink')
        if p.is_file():
            h.update(p.relative_to(root).as_posix().encode() + b'\0' + bytes.fromhex(digest(p)))
    return h.hexdigest()


def package_info(path):
    with path.open('rb') as f:
        if f.read(len(MAGIC)) != MAGIC:
            raise ValueError('Invalid snapshot magic')
        n = int.from_bytes(f.read(4), 'big')
        if not 0 < n <= 64 * 1024:
            raise ValueError('Invalid snapshot manifest length')
        raw = f.read(n)
        if len(raw) != n:
            raise ValueError('Truncated snapshot manifest')
        manifest = json.loads(raw)
        state = manifest['state']
        if type(state.get('byteLength')) is not int or not 0 < state['byteLength'] <= 512 * 1024 * 1024:
            raise ValueError('Snapshot state exceeds supported bounds')
        sha = hashlib.sha256()
        length = 0
        while chunk := f.read(1024 * 1024):
            sha.update(chunk)
            length += len(chunk)
            if length > 512 * 1024 * 1024:
                raise ValueError('Snapshot state exceeds supported bounds')
    if manifest.get('formatVersion') != 1 or manifest.get('snapshotAbi') != 1 or manifest.get('dataMode') != 'temporary':
        raise ValueError('Unsupported snapshot format or data mode')
    if not 0 < length <= 512 * 1024 * 1024:
        raise ValueError('Snapshot state exceeds supported bounds')
    if length != state['byteLength'] or sha.hexdigest() != state['sha256']:
        raise ValueError('Snapshot state length or digest mismatch')
    if any(not isinstance(manifest.get(k), str) or not manifest[k] for k in FIELDS if k != 'snapshotAbi'):
        raise ValueError('Missing snapshot compatibility field')
    return manifest


def bindings(publish, image, sidecar, run_id):
    if not run_id.isdecimal() or int(run_id) <= 0:
        raise ValueError('Invalid Browser run ID')
    return {'browserRunId': run_id, 'runtimeSha256': tree_digest(publish),
            'imageManifestSha256': hashlib.sha256(image).hexdigest(),
            'imageCacheSha256': hashlib.sha256(sidecar).hexdigest()}


def verify(artifact, publish, image, sidecar, run_id):
    record = json.loads((artifact / 'qualification.json').read_text())
    if record.get('bindings') != bindings(publish, image, sidecar, run_id):
        raise ValueError('Startup snapshot release provenance mismatch')
    if any(record.get('checks', {}).get(k) is not True for k in CHECKS):
        raise ValueError('Startup snapshot qualification is incomplete')
    if not isinstance(record.get('startupPoint'), str) or not record['startupPoint']:
        raise ValueError('Missing startup point')
    package = artifact / 'startup.podish-snapshot'
    meta = package_info(package)
    if record.get('compatibility') != {k: meta[k] for k in FIELDS}:
        raise ValueError('Snapshot profile does not match qualification')
    sha = digest(package)
    if record.get('packageSha256') != sha or record.get('packageByteLength') != package.stat().st_size:
        raise ValueError('Snapshot package digest or length mismatch')
    entry = {'id': sha, 'url': f'/android/snapshots/{sha}.podish-snapshot',
             'byteLength': package.stat().st_size, 'sha256': sha,
             'startupPoint': record['startupPoint'], **record['compatibility']}
    return entry, package


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--package', type=Path, required=True)
    parser.add_argument('--qualification', type=Path, required=True, help='Real-runtime qualification JSON with checks and startupPoint')
    parser.add_argument('--publish-dir', type=Path, required=True)
    parser.add_argument('--image-release-dir', type=Path, required=True)
    parser.add_argument('--browser-run-id', required=True)
    parser.add_argument('--out', type=Path, required=True)
    args = parser.parse_args()
    from android_pages import prepare_image
    image, sidecar, _ = prepare_image(args.image_release_dir / 'browser')
    meta = package_info(args.package)
    record = json.loads(args.qualification.read_text())
    record.update(bindings=bindings(args.publish_dir, image, sidecar, args.browser_run_id),
                  compatibility={k: meta[k] for k in FIELDS}, packageSha256=digest(args.package),
                  packageByteLength=args.package.stat().st_size)
    args.out.mkdir(parents=True, exist_ok=False)
    try:
        shutil.copyfile(args.package, args.out / 'startup.podish-snapshot')
        (args.out / 'qualification.json').write_text(json.dumps(record, indent=2) + '\n')
        verify(args.out, args.publish_dir, image, sidecar, args.browser_run_id)
    except Exception:
        shutil.rmtree(args.out)
        raise


if __name__ == '__main__':
    main()
