#!/usr/bin/env python3
"""Assert the tailnet data-plane FFI symbols exist only with the qualification feature."""
import subprocess
import sys
from pathlib import Path

CRATE = Path(__file__).resolve().parents[1]
LIB = CRATE / "target/release/libfiberish_netstack.a"
SYMBOLS = ("fiber_tailnet_create", "fiber_tailnet_create_exit", "fiber_tailnet_step")


def build(features):
    command = ["cargo", "build", "--release"]
    if features:
        command += ["--features", features]
    subprocess.run(command, cwd=CRATE, check=True)


def symbols():
    result = subprocess.run(["nm", "-g", str(LIB)], text=True, errors="replace",
                            capture_output=True)
    # nm exits non-zero for archive members without symbols; the output is still
    # the complete symbol table we need.
    out = result.stdout + result.stderr
    found = set()
    for line in out.splitlines():
        parts = line.split()
        if len(parts) >= 3 and parts[-1].lstrip("_") in SYMBOLS:
            found.add(parts[-1].lstrip("_"))
    return found


def main():
    build(None)
    default = symbols()
    if default:
        print(f"FAIL default staticlib exports {sorted(default)}", file=sys.stderr)
        return 1
    print("OK   default staticlib has none of: " + ", ".join(SYMBOLS))
    build("qualification")
    qualified = symbols()
    missing = set(SYMBOLS) - qualified
    if missing:
        print(f"FAIL qualification staticlib is missing {sorted(missing)}", file=sys.stderr)
        return 1
    print("OK   qualification staticlib exports: " + ", ".join(sorted(qualified)))
    # Leave the tree in the default configuration for the next builder.
    build(None)
    return 0


if __name__ == "__main__":
    sys.exit(main())
