#!/usr/bin/env python3
"""Real guest logical quota enforcement and adjustable quota across restarts."""
import argparse
from pathlib import Path
import subprocess

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("--dotnet", type=Path, required=True)
p.add_argument("--cli", type=Path, required=True)
p.add_argument("--image", type=Path, required=True)
p.add_argument("--out", type=Path, required=True)
p.add_argument("--format", choices=("silkfs", "persistentfs"), default="persistentfs")
args = p.parse_args()
args.out.mkdir(parents=True, exist_ok=False)
volume = (args.out / "volume").resolve()
volume.mkdir()
common = [str(args.dotnet.resolve()), str(args.cli.resolve()), "run", "--rm", "--network", "private",
          "--fs-backend", "layerfs", "--data-volume", f"{volume}:/data",
          "--data-volume-format", args.format, "--tmpfs", "/tmp", "--tmpfs", "/run"]
cases = [
    (4096, "initial", """set -eu
if dd if=/dev/zero of=/data/q bs=1024 count=8; then exit 1; fi
test "$(stat -c %s /data/q)" = 4096
sync
echo ALPINE_QUOTA_PASS
"""),
    (8192, "grow", """set -eu
test "$(stat -c %s /data/q)" = 4096
dd if=/dev/zero of=/data/q bs=1024 count=8
test "$(stat -c %s /data/q)" = 8192
sync
echo ALPINE_QUOTA_PASS
"""),
    (2048, "shrink", """set -eu
test "$(stat -c %s /data/q)" = 8192
if echo z >> /data/q; then exit 1; fi
rm /data/q
dd if=/dev/zero of=/data/q2 bs=1024 count=2
sync
echo ALPINE_QUOTA_PASS
"""),
]
for quota, label, script in cases:
    cmd = common + ["--data-quota-bytes", str(quota), str(args.image.resolve()), "/bin/sh", "-c", script]
    result = subprocess.run(cmd, cwd=args.out, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=90)
    (args.out / f"{label}.log").write_text(result.stdout)
    print(result.stdout, end="")
    if result.returncode or "ALPINE_QUOTA_PASS" not in result.stdout:
        raise SystemExit(f"Quota {label} failed ({result.returncode})")
print("PASS actual Alpine quota enforcement, grow and shrink across sessions")
