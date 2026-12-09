#!/usr/bin/env python3
"""Build/cache the independent ANGLE Wasm module using its pinned source build."""
import argparse
import hashlib
import json
import subprocess
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
FILES = ("angle-webgpu.wasm", "angle-webgpu.mjs", "gles-commands.mjs", "probe.html")
MANIFEST = "angle-module-manifest.json"


def sha(p):
    with p.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def source_inputs():
    # Hash the actual checkout's inputs, not a previous artifact or a path
    # to a developer machine. The existing source builder pins ANGLE/Dawn,
    # depot_tools and the separate emsdk release.
    files = subprocess.check_output([
        "git", "ls-files", "android/build-angle-webgpu.sh", "android/build-angle-webgpu-wasm.sh",
        "android/angle-webgpu", "graphics/guest/include/GLES3", "graphics/bridge",
    ], cwd=REPO, text=True).splitlines()
    if not files:
        raise SystemExit("No tracked ANGLE source inputs")
    return {f: sha(REPO / f) for f in sorted(files)}


def verify(out):
    manifest = json.loads((out / MANIFEST).read_text())
    if manifest != {"schema": 1, "sources": source_inputs(),
                    "files": {n: sha(out / n) for n in FILES}}:
        raise SystemExit("ANGLE source/output manifest mismatch")
    subprocess.run(["node", str(REPO / "graphics/bridge/test_angle_manifest.mjs"),
                    str(out / "gles-commands.mjs")], check=True)
    print("PASS: independent ANGLE module source/output manifest")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--out", required=True, type=Path)
    p.add_argument("--build-root", type=Path)
    p.add_argument("--verify-only", action="store_true")
    a = p.parse_args()
    out = a.out.resolve()
    if a.verify_only or (out / MANIFEST).exists():
        verify(out)
        return
    if a.build_root is None or out.exists():
        p.error("a new output directory and --build-root are required")
    build = a.build_root.resolve()
    if (build == out or build in out.parents or out in build.parents or
            REPO in build.parents or build in REPO.parents or build == REPO or
            out in REPO.parents or out == REPO):
        p.error("ANGLE build root must be a separate external directory")
    subprocess.run(["bash", str(REPO / "android/build-angle-webgpu-wasm.sh"),
                    str(build), str(out)], check=True)
    (out / MANIFEST).write_text(json.dumps(
        {"schema": 1, "sources": source_inputs(),
         "files": {n: sha(out / n) for n in FILES}}, sort_keys=True, indent=2) + "\n")
    verify(out)


if __name__ == "__main__":
    main()
