#!/usr/bin/env python3
import argparse
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
from xml.etree import ElementTree


ANDROID_DIR = Path(__file__).resolve().parent
AOSP_TAG = "android-13.0.0_r83"
AOSP_MANIFEST_COMMIT = "f5d5c1675fabbca4cebc0d1b618ff6f7b6f14025"
REDROID_PATCHES_COMMIT = "a5c70c0dd89c12b5027c902ab4182f31d38f3bb7"


def git(path, *args, env=None, capture=False):
    return subprocess.run(
        ["git", "-C", str(path), *args],
        check=True,
        env=env,
        text=True,
        stdout=subprocess.PIPE if capture else None,
    ).stdout


def require_revision(path, expected):
    actual = git(path, "rev-parse", "HEAD", capture=True).strip()
    if actual != expected:
        raise ValueError(f"{path} is at {actual}, expected {expected}")


def require_clean_project(path):
    top = Path(git(path, "rev-parse", "--show-toplevel", capture=True).strip())
    if top != path.resolve():
        raise ValueError(f"{path} is not a Git project")
    status = git(path, "status", "--porcelain", "--untracked-files=normal", capture=True)
    if status:
        raise ValueError(f"{path} has local changes or untracked files; use a fresh source checkout")


def patch_series(root):
    series = sorted(root.rglob("*.patch"))
    if not series:
        raise ValueError(f"No patches in {root}")
    for patch in series:
        yield patch.parent.relative_to(root), patch


def check_projects(source, redroid_patches):
    require_revision(source / ".repo" / "manifests", AOSP_MANIFEST_COMMIT)
    require_revision(redroid_patches, REDROID_PATCHES_COMMIT)
    require_clean_project(redroid_patches)

    for project in ElementTree.parse(ANDROID_DIR / "redroid.xml").findall("project"):
        require_revision(source / project.attrib["path"], project.attrib["revision"])

    projects = {}
    for root in (redroid_patches / AOSP_TAG, ANDROID_DIR / "patches"):
        for project, patch in patch_series(root):
            projects.setdefault(source / project, []).append(patch)

    for project, series in sorted(projects.items()):
        require_clean_project(project)
        # Use a temporary index so each patch is checked on top of its predecessors.
        with TemporaryDirectory(prefix="podish-android-index-") as temporary:
            env = dict(os.environ, GIT_INDEX_FILE=str(Path(temporary) / "index"))
            git(project, "read-tree", "HEAD", env=env)
            for patch in series:
                git(project, "apply", "--cached", "--whitespace=nowarn", str(patch), env=env)
    return projects


def main():
    parser = argparse.ArgumentParser(description="Apply the pinned ReDroid and Podish patch series.")
    parser.add_argument("source", type=Path, help="Synced external Android source tree")
    parser.add_argument("redroid_patches", type=Path, help="Pinned external redroid-patches repository")
    parser.add_argument("--check", action="store_true", help="Check without changing source files")
    args = parser.parse_args()

    try:
        projects = check_projects(args.source.resolve(), args.redroid_patches.resolve())
        if not args.check:
            for project, series in sorted(projects.items()):
                for patch in series:
                    git(project, "apply", "--whitespace=nowarn", str(patch))
    except (OSError, subprocess.CalledProcessError, ValueError) as error:
        parser.exit(1, f"{error}\n")

    action = "Checked" if args.check else "Applied"
    print(f"{action} {sum(map(len, projects.values()))} patches across {len(projects)} projects.")


if __name__ == "__main__":
    main()
