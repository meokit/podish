#!/usr/bin/env python3
"""Compare two exported, uncompressed rootfs tars by path and payload bytes."""
import argparse
from collections import defaultdict
import json
from pathlib import Path, PurePosixPath
import tarfile

from importlib.util import spec_from_file_location, module_from_spec

SPEC = spec_from_file_location('verify_stage2_rootfs', Path(__file__).with_name('verify-stage2-rootfs.py'))
VERIFY = module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)


def inventory(path):
    with tarfile.open(path, 'r:') as tar:
        return {name: entry.size if entry.isfile() else 0
                for name, entry in VERIFY.members(tar).items()}


def compare(before, after):
    a, b = inventory(before), inventory(after)
    directories = defaultdict(lambda: [0, 0])
    for index, files in enumerate((a, b)):
        for name, size in files.items():
            parts = PurePosixPath(name).parts
            # Include the partition and its immediate children; this distinguishes
            # product, system_ext, vendor, frameworks, fonts and flattened APEXes.
            for depth in range(1, min(len(parts) - 1, 2) + 1):
                directories['/'.join(parts[:depth])][index] += size
    def sizes(old, new):
        return {'baseline_bytes': old, 'candidate_bytes': new, 'saved_bytes': old - new}
    return {
        'tar': sizes(before.stat().st_size, after.stat().st_size),
        'file_payload': sizes(sum(a.values()), sum(b.values())),
        'tar_overhead': sizes(before.stat().st_size - sum(a.values()),
                              after.stat().st_size - sum(b.values())),
        'directory_payload': {name: sizes(*pair) for name, pair in sorted(directories.items())},
        'removed_paths': {name: a[name] for name in sorted(a.keys() - b.keys())},
        'added_paths': {name: b[name] for name in sorted(b.keys() - a.keys())},
        'resized_paths': {name: sizes(a[name], b[name]) for name in sorted(a.keys() & b.keys())
                          if a[name] != b[name]},
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('baseline', type=Path)
    parser.add_argument('candidate', type=Path)
    args = parser.parse_args()
    print(json.dumps(compare(args.baseline, args.candidate), sort_keys=True, indent=2))


if __name__ == '__main__':
    main()
