#!/usr/bin/env python3
"""Run a bounded native Alpine workload against each SilkFS storage mode.

Use a prepared Alpine ARM64 OCI image with /data, /tmp and /run mountpoints.
The image is copied into the new output directory and never modified in place.
Durations are end-to-end host wall time, including guest startup and sync.
"""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import time

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("--dotnet", type=Path, required=True)
p.add_argument("--cli", type=Path, required=True)
p.add_argument("--image", type=Path, required=True)
p.add_argument("--out", type=Path, required=True)
args = p.parse_args()
out = args.out.resolve()
out.mkdir(parents=True)
image = out / "image"
shutil.copytree(args.image, image)

cases = [
    ("small", """set -eu
mkdir /data/small
i=0
while [ "$i" -lt 512 ]; do
    printf '%0512d' "$i" > "/data/small/f$i"
    i=$((i+1))
done
sync
test "$(ls /data/small | wc -l)" = 512
echo SMALL_PASS
"""),
    ("bulk", """set -eu
dd if=/dev/zero of=/data/bulk bs=65536 count=512
sync
test "$(stat -c %s /data/bulk)" = 33554432
echo BULK_PASS
"""),
    ("verify", """set -eu
test "$(stat -c %s /data/small/f511)" = 512
test "$(cat /data/small/f511)" = "$(printf '%0512d' 511)"
test "$(stat -c %s /data/bulk)" = 33554432
echo VERIFY_PASS
"""),
]
rows = []
for threshold, mode in [(0, "HostMapped"), (4096, "HostMapped"), (4096, "Software"), (0, "Software")]:
    trial = out / f"{threshold}-{mode}"
    trial.mkdir()
    volume = trial / "volume"
    volume.mkdir()
    env = dict(os.environ, SILKFS_INLINE_THRESHOLD_BYTES=str(threshold), SILKFS_PAGE_CACHE_MODE=mode)
    for label, script in cases:
        cmd = [
            str(args.dotnet.resolve()), str(args.cli.resolve()), "run", "--rm", "--network", "private",
            "--fs-backend", "layerfs", "--data-volume", f"{volume}:/data", "--data-volume-format", "silkfs",
            "--tmpfs", "/tmp", "--tmpfs", "/run", str(image), "/bin/sh", "-c", script
        ]
        start = time.monotonic()
        result = subprocess.run(cmd, cwd=trial, env=env, stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT, text=True, timeout=120)
        elapsed = time.monotonic() - start
        (trial / f"{label}.log").write_text(result.stdout)
        passed = result.returncode == 0 and label.upper() + "_PASS" in result.stdout
        row = {
            "threshold": threshold, "mode": mode, "case": label, "seconds": elapsed,
            "live_files": len(list((volume / "live").glob("*.bin"))), "pass": passed
        }
        if label == "small":
            row["files_per_second"] = 512 / elapsed
        elif label == "bulk":
            row["end_to_end_mib_per_second"] = 32 / elapsed
            if match := re.search(r"33554432 bytes.*copied, ([0-9.]+) seconds", result.stdout):
                row["guest_dd_mib_per_second"] = 32 / float(match.group(1))
        rows.append(row)
        print(json.dumps(row), flush=True)
        (out / "results.json").write_text(json.dumps(rows, indent=2) + "\n")
        if not passed:
            raise SystemExit(f"Failed {threshold}/{mode}/{label}; see {trial / (label + '.log')}")
