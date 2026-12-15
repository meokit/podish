#!/usr/bin/env python3
"""Run native kernel regressions with either the managed CLI or its NativeAOT executable."""
import argparse
from contextlib import closing
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
CASES = [
    ("native-kernel", ()),
    ("native-host-io", ()),
    ("native-vfs-mm", ("/dev/shm",)),
    ("native-vfs-mm", ("/tmp",)),
    ("native-vfs-mm", ("/data",)),
    ("native-silk-read", ("seed",)),
    ("native-silk-read", ("verify",)),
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
        root = Path(tmp) / "root"
        (root / "bin").mkdir(parents=True)
        (root / "data").mkdir()
        volume = Path(tmp).resolve() / "silkfs"
        volume.mkdir()
        for name, argv in CASES:
            guest = root / "bin" / name
            if not guest.exists():
                subprocess.run(["zig", "cc", "-target", "aarch64-linux-musl", "-O3", "-static",
                                "-pthread", "-s", "-o", guest, HERE / (name + ".c")], check=True)
            print(name, *argv, flush=True)
            cold = name == "native-silk-read"
            mounts = ["--data-volume", f"{volume}:/data"] if cold or argv == ("/data",) else []
            env = dict(os.environ, PODISH_SKIP_BLOCKS_EXPORT="1")
            if cold:
                env.update(SILKFS_PAGE_CACHE_MODE="Software", SILKFS_INLINE_THRESHOLD_BYTES="4096")
            result = subprocess.run(
                [*cli, "run", "--rm", "--rootfs", root, "--log-driver", "none", "--memory", "1G",
                 "--vcpus", str(args.vcpus), "-XX:JitMode=region", *mounts, "--", "/bin/" + name, *argv],
                env=env, check=True, timeout=90,
                stdout=subprocess.PIPE, text=True)
            print(result.stdout.strip(), flush=True)
            if cold and argv == ("seed",):
                payloads = list((volume / "live").glob("*.bin"))
                if len(payloads) != 1 or payloads[0].stat().st_size != 6 * 4096:
                    raise RuntimeError("Cold-read guest did not persist its external payload")
            elif mounts:
                # Independently inspect the committed volume after the last close.
                uri = (volume / "metadata.sqlite3").as_uri() + "?mode=ro"
                with closing(sqlite3.connect(uri, uri=True)) as db:
                    if db.execute("PRAGMA integrity_check").fetchall() != [("ok",)]:
                        raise RuntimeError("SilkFS integrity check failed")
                    if db.execute("PRAGMA foreign_key_check").fetchall():
                        raise RuntimeError("SilkFS has broken references")
                    if db.execute("SELECT ino FROM inodes").fetchall() != [(1,)]:
                        raise RuntimeError("SilkFS retained a deleted inode")
            if name == "smp-futex-stress" and argv[-1] == "handoff":
                if "futex-check=20100 woken=400 " not in result.stdout:
                    raise RuntimeError("Incomplete bidirectional futex handoff")
            if name == "smp-ready-stress" and "checksum=e38071104ecbc3cd " not in result.stdout:
                raise RuntimeError("Incomplete runnable workload")
            if name.startswith("native-") and f"{name}-ok" not in result.stdout:
                raise RuntimeError(f"{name} guest did not finish")


if __name__ == "__main__":
    main()
