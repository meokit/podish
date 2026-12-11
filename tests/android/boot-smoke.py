#!/usr/bin/env python3
"""Smoke-test the Android Bionic loader and Binder service manager in Podish."""

import argparse
from pathlib import Path
import re
import subprocess
import sys


GUEST_COMMAND = """set -eu
/system/bin/servicemanager &
manager=$!
trap 'kill "$manager" 2>/dev/null || :; wait "$manager" 2>/dev/null || :' EXIT
/system/bin/service list
"""


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rootfs", type=Path, required=True, help="prepared Android ARM64 root filesystem")
    parser.add_argument("--timeout", type=int, default=45, help="guest timeout in seconds")
    parser.add_argument("--strace", type=Path, help="write the guest syscall trace to this file")
    parser.add_argument("podish", nargs=argparse.REMAINDER, help="Podish executable or dotnet Podish.Cli.dll after --")
    args = parser.parse_args()

    rootfs = args.rootfs.resolve()
    for name in ("sh", "servicemanager", "service"):
        executable = rootfs / "system/bin" / name
        if not (executable.is_file() or executable.is_symlink()):
            parser.error(f"missing {executable}")
    if args.timeout <= 0:
        parser.error("--timeout must be positive")
    launcher = args.podish[1:] if args.podish[:1] == ["--"] else args.podish
    if not launcher:
        parser.error("pass the Podish launcher after --")

    command = list(launcher)
    if args.strace:
        command.extend(("--log-level", "trace", "--log-file", str(args.strace.resolve())))
    command.extend(("run", "--rm", "--android-binder", "--rootfs", str(rootfs)))
    if args.strace:
        command.append("--strace")
    command.extend(("/system/bin/sh", "-c", GUEST_COMMAND))

    try:
        result = subprocess.run(command, stdin=subprocess.DEVNULL, capture_output=True, timeout=args.timeout)
    except subprocess.TimeoutExpired as error:
        sys.stderr.buffer.write(error.stdout or b"")
        sys.stderr.buffer.write(error.stderr or b"")
        print(f"Android Binder smoke test did not finish in {error.timeout}s", file=sys.stderr)
        return 1
    except OSError as error:
        print(error, file=sys.stderr)
        return 1

    sys.stdout.buffer.write(result.stdout)
    sys.stderr.buffer.write(result.stderr)
    has_manager = re.search(rb"(?m)^\d+\tmanager: \[", result.stdout)
    if result.returncode != 0 or not has_manager:
        print(f"Android Binder smoke failed with process status {result.returncode}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
