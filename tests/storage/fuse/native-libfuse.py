#!/usr/bin/env python3
"""Run independent real libfuse3 Alpine phases and retain every failure."""
import argparse
import json
from pathlib import Path
import resource
import subprocess
import time

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("--dotnet", type=Path, required=True)
p.add_argument("--cli", type=Path, required=True)
p.add_argument("--image", type=Path, required=True)
p.add_argument("--out", type=Path, required=True)
p.add_argument("--phase", action="append", choices=("basic", "namespace", "metadata", "mapped_read", "mapped", "permissions", "locks", "statfs", "stress", "concurrent", "disconnect", "persist_write", "persist_read"))
p.add_argument("--extra-run-arg", action="append", default=[])
p.add_argument("--direct", action="store_true", help="Run identical storage stress against backing volume without FUSE")
p.add_argument("--deadline", type=float, default=50)
args = p.parse_args()
if args.direct and args.phase not in (["stress"], ["concurrent"]):
    p.error("--direct requires exactly --phase stress or --phase concurrent")
args.out.mkdir(parents=True, exist_ok=False)
guest = (Path(__file__).parent / "guest-phase.sh").read_text()
if args.direct:
    guest = """set -eu
mkdir /data/fuse-backing
phase=$1
if [ "$phase" = concurrent ]; then
    children=""
    for worker in 0 1 2 3; do
        mkdir "/data/fuse-backing/worker-$worker"
        /bin/podish-fuse-client "/data/fuse-backing/worker-$worker" stress &
        children="$children $!"
    done
    for child in $children; do wait "$child"; done
    echo 'FUSE_CLIENT_PASS phase=concurrent'
else
    /bin/podish-fuse-client /data/fuse-backing "$phase"
fi
sync
echo 'DIRECT_PHASE_COMPLETE'
"""

results = []
for phase in args.phase or ("basic", "namespace", "metadata", "mapped_read", "mapped", "permissions", "locks", "statfs", "stress", "concurrent", "disconnect", "persist_write", "persist_read"):
    trial = args.out / phase
    trial.mkdir()
    volume = args.out / "persist-volume" if phase in ("persist_write", "persist_read") else trial / "volume"
    volume.mkdir(exist_ok=phase == "persist_read")
    command = [str(args.dotnet), str(args.cli), "run", "--rm", "--network", "private", "--fs-backend", "layerfs",
               "--data-volume", f"{volume.resolve()}:/data", "--data-volume-format", "persistentfs",
               "--data-quota-bytes", str(64 * 1024 * 1024), "--tmpfs", "/run", "--tmpfs", "/tmp",
               *args.extra_run_arg, str(args.image.resolve()), "/bin/sh", "-c", guest, "phase", phase]
    start = time.monotonic()
    before = resource.getrusage(resource.RUSAGE_CHILDREN)
    try:
        run = subprocess.run(command, cwd=trial, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                             timeout=args.deadline)
        code, output = run.returncode, run.stdout
    except subprocess.TimeoutExpired as ex:
        code, output = 124, ex.stdout or b""
    elapsed = time.monotonic() - start
    after = resource.getrusage(resource.RUSAGE_CHILDREN)
    (trial / "guest.log").write_bytes(output)
    text = output.decode("utf-8", "replace")
    result = dict(phase=phase, code=code, seconds=elapsed,
                  user_seconds=after.ru_utime-before.ru_utime,
                  sys_seconds=after.ru_stime-before.ru_stime,
                  passed=code == 0 and f"FUSE_CLIENT_PASS phase={phase}" in text and
                         ("DIRECT_PHASE_COMPLETE" in text if args.direct else
                          "FUSE_ACTUAL_MOUNT_OK" in text and "FUSE_UNMOUNT_OK" in text and
                          "LIBFUSE_INIT" in text and "FUSE_PHASE_COMPLETE" in text))
    print(json.dumps(result), flush=True)
    results.append(result)
    (args.out / "results.json").write_text(json.dumps(results, indent=2))
    # A broken initial FUSE attach should not consume seven full deadlines.
    if phase == "basic" and "FUSE_ACTUAL_MOUNT_OK" not in text:
        break
if not all(row["passed"] for row in results):
    raise SystemExit(1)
