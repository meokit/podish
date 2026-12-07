#!/usr/bin/env python3
"""Index an already physically trimmed Stage 2 tar, without stock base layers."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
from tempfile import TemporaryDirectory

REPO = Path(__file__).resolve().parents[1]


def sha256(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def verify_index(rootfs, image):
    meta = json.loads(image.read_text())
    if meta['Architecture'] != 'arm64' or len(meta['Layers']) != 1:
        raise ValueError('Expected one physically trimmed ARM64 rootfs layer')
    layer = meta['Layers'][0]
    blob, index = (image.parent / layer[k] for k in ('BlobPath', 'IndexPath'))
    digest = 'sha256:' + sha256(rootfs)
    if layer['Digest'] != digest or 'sha256:' + sha256(blob) != digest or layer['Size'] != rootfs.stat().st_size:
        raise ValueError('Indexed blob differs from the physical rootfs')
    entries = json.loads(index.read_text())
    indexed = {entry['Path']: entry for entry in entries}
    if len(indexed) != len(entries) or any('/.wh.' in name for name in indexed):
        raise ValueError('Duplicate paths or whiteouts in the physical index')
    normal = lambda n: '/' + n.removeprefix('./').strip('/')
    with tarfile.open(rootfs, 'r:') as archive:
        expected = {'/'}
        members = {normal(m.name): m for m in archive if m.name != '.'}
        for name, member in members.items():
            if member.islnk():
                target = members[normal(member.linkname)]
            else:
                target = member
            typ = 0x8000 if target.isfile() else 0x4000 if target.isdir() else 0xA000 if target.issym() else None
            if typ is None:
                # Special boot device nodes belong to the runtime, not the tarfs index.
                continue
            expected.add(name)
            entry = indexed.get(name)
            if entry is None or (entry['Type'], entry['Mode'], entry['Uid'], entry['Gid']) != (
                    typ, target.mode, target.uid, target.gid):
                raise ValueError(f'Missing or changed index metadata: {name}')
            if typ == 0x8000 and (entry['Size'], entry['DataOffset']) != (target.size, target.offset_data):
                raise ValueError(f'Incorrect file offset or size in index: {name}')
            if typ == 0xA000 and entry['SymlinkTarget'] != target.linkname:
                raise ValueError(f'Incorrect symlink target in index: {name}')
            if entry['BlobDigest'] != digest:
                raise ValueError(f'Incorrect blob reference in index: {name}')
        if expected != set(indexed):
            raise ValueError('Index has paths not present in the physical archive')
    return {'image_sha256': sha256(image), 'blob_sha256': sha256(blob), 'index_sha256': sha256(index),
            'indexed_entries': len(entries), 'whiteouts': 0}


def prepare(rootfs, out):
    if out.exists():
        raise ValueError('Use a new output directory')
    out.parent.mkdir(parents=True, exist_ok=True)
    # The existing indexer moves its input. Supply a byte-identical private copy.
    with TemporaryDirectory(dir=out.parent) as scratch:
        private = Path(scratch) / 'rootfs.tar'
        shutil.copyfile(rootfs, private)
        subprocess.run([sys.executable, str(REPO / 'scripts/apple/index-tarfs.py'),
                        str(private), str(out), 'localhost/podish-redroid13:stage2-browser'], check=True)
    image = out / 'image.json'
    metadata = json.loads(image.read_text())
    # index-tarfs.py has Debian desktop defaults. Use the Android import
    # configuration explicitly instead of leaving i386/desktop settings.
    metadata.update(Architecture='arm64', Registry='localhost', Repository='podish-redroid13',
                    Tag='stage2-browser', ConfigUser=None, ConfigEntrypoint=None, ConfigCmd=None,
                    ConfigEnv=None, ConfigWorkingDir=None)
    image.write_text(json.dumps(metadata, indent=2) + '\n')
    report = verify_index(rootfs, image)
    (out / 'index-verification.json').write_text(json.dumps(report, indent=2) + '\n')
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('rootfs', type=Path)
    parser.add_argument('out', type=Path)
    args = parser.parse_args()
    print(json.dumps(prepare(args.rootfs.resolve(), args.out.resolve()), indent=2))


if __name__ == '__main__':
    main()
