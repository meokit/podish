#!/usr/bin/env python3
"""Run native kernel regressions with either the managed CLI or its NativeAOT executable."""
import argparse
import os
from pathlib import Path
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
CASES = [
    ("native-kernel", ()),
    ("native-vfs-mm", ("/dev/shm",)),
    ("native-vfs-mm", ("/tmp",)),
    ("native-futex", ()),
    ("smp-ready-stress", ("10000",)),
    ("smp-futex-stress", ("200",)),
    ("smp-futex-stress", ("200", "queued")),
    ("smp-futex-stress", ("200", "handoff")),
    ("smp-futex-stress", ("16", "parked")),
    ("smp-futex-stress", ("16", "batch")),
    ("smp-fault-stress", ("128",)),
    ("smp-fault-stress", ("64", "--processes")),
    ("smp-syscall-stress", ("fd", "100")),
    ("smp-syscall-stress", ("clock", "100")),
    ("smp-syscall-stress", ("identity", "10000")),
]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cli", type=Path)
    parser.add_argument("--vcpus", type=int, default=4)
    args = parser.parse_args()
    cli = [args.cli.resolve()]
    if args.cli.suffix == ".dll":
        cli.insert(0, "dotnet")
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        (root / "bin").mkdir()
        for name, argv in CASES:
            guest = root / "bin" / name
            if not guest.exists():
                subprocess.run(["zig", "cc", "-target", "aarch64-linux-musl", "-O3", "-static",
                                "-pthread", "-s", "-o", guest, HERE / (name + ".c")], check=True)
            print(name, *argv, flush=True)
            result = subprocess.run(
                [*cli, "run", "--rm", "--rootfs", root, "--log-driver", "none", "--memory", "1G",
                 "--vcpus", str(args.vcpus), "-XX:JitMode=region", "--", "/bin/" + name, *argv],
                env=dict(os.environ, PODISH_SKIP_BLOCKS_EXPORT="1"), check=True, timeout=90,
                stdout=subprocess.PIPE, text=True)
            print(result.stdout.strip(), flush=True)
            if name == "smp-futex-stress" and argv[-1] == "handoff":
                if "futex-check=20100 woken=400 " not in result.stdout:
                    raise RuntimeError("Incomplete bidirectional futex handoff")
            if name == "smp-ready-stress" and "checksum=e38071104ecbc3cd " not in result.stdout:
                raise RuntimeError("Incomplete runnable workload")
            if name.startswith("native-") and f"{name}-ok" not in result.stdout:
                raise RuntimeError(f"{name} guest did not finish")


if __name__ == "__main__":
    main()
