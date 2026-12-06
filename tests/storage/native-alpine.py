#!/usr/bin/env python3
"""Two-process native Alpine persistence and mount isolation integration probe."""
import argparse
import subprocess
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--dotnet", required=True, type=Path)
parser.add_argument("--cli", required=True, type=Path)
parser.add_argument("--image", required=True, type=Path)
parser.add_argument("--out", required=True, type=Path, help="New independent trial directory")
parser.add_argument("--posix-probe", action="store_true", help="Require /bin/podish-storage-probe in the image")
parser.add_argument("--format", choices=("silkfs", "persistentfs"), default="silkfs")
parser.add_argument("--quota-bytes", type=int)
args = parser.parse_args()
args.out.mkdir(parents=True, exist_ok=False)
here = Path(__file__).resolve().parent
volume = (args.out / "volume").resolve()
volume.mkdir()
base = [
    str(args.dotnet.resolve()), str(args.cli.resolve()), "run", "--rm",
    "--network", "private", "--fs-backend", "layerfs",
    "--data-volume", f"{volume}:/data", "--data-volume-format", args.format,
    *(["--data-quota-bytes", str(args.quota_bytes)] if args.quota_bytes else []),
    "--tmpfs", "/tmp", "--tmpfs", "/run",
    str(args.image.resolve()), "/bin/sh", "-c"
]
for phase in ("write", "read"):
    guest_script = (here / f"alpine-{phase}.sh").read_text()
    if args.posix_probe:
        guest_script += f"\n/bin/podish-storage-probe {phase}\n"
    command = base + [guest_script]
    result = subprocess.run(command, cwd=args.out, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            text=True, timeout=90)
    (args.out / f"{phase}.log").write_text(result.stdout)
    print(result.stdout, end="")
    if (result.returncode or f"ALPINE_STORAGE_{phase.upper()}_PASS" not in result.stdout
            or (args.posix_probe and f"ALPINE_POSIX_{phase.upper()}_PASS" not in result.stdout)):
        raise SystemExit(f"{phase} failed: returncode={result.returncode}")
print("PASS Native Alpine, separate runtime processes, immutable root, data persistence, tmpfs isolation")
