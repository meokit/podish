"""Measure a disposable Native Android launch on macOS, including process CPU seconds."""
import argparse
import json
import os
from pathlib import Path
import signal
import subprocess
import time

import psutil

from browser_boot_milestones import boot_milestones


def profile(cli, image, out, cpus=None, timeout=240):
    out.mkdir(parents=True)
    config = json.loads((Path(__file__).resolve().parents[2] / "spec/android/device-v1.json").read_text())
    device = out / "device.json"
    device.write_text(json.dumps(config["defaults"]))
    engine = out / "engine.log"
    launcher = ["dotnet", str(cli)] if cli.suffix == ".dll" else [str(cli)]
    command = [*launcher, "--root", str(out / "store"), "--log-level", "info", "--log-file", str(engine),
               "android", "run", "--config", str(device), "--image", str(image),
               "--data-volume", f"{out / 'data'}:/data"]
    if cpus is not None:
        command += ["--vcpus", str(cpus)]
    resolved = json.loads(subprocess.check_output([*command, "--dry-run", "--check-runtime"]))
    report = {"cpus": int(resolved[resolved.index("--vcpus") + 1])}
    events = {"init": "Executing: /init", "surfaceflinger": "starting service 'surfaceflinger'",
              "zygote": "starting service 'zygote'", "bootanim": "starting service 'bootanim'"}
    with (out / "console.log").open("w") as log:
        started = time.monotonic()
        p = subprocess.Popen(command, stdout=log, stderr=log, start_new_session=True)
        try:
            ps = psutil.Process(p.pid)
            pos = 0
            while p.poll() is None and time.monotonic() - started < timeout:
                time.sleep(0.2)
                if not engine.exists():
                    continue
                with engine.open("rb") as stream:
                    stream.seek(pos)
                    data = stream.read()
                    # Keep the final partial log line for the next poll.
                    end = data.rfind(b"\n") + 1
                    pos += end
                    text = data[:end].decode(errors="replace")
                reached = [key for key, token in events.items() if token in text]
                if "init_boot_completed_action" in boot_milestones(text):
                    reached.append("complete")
                for key in reached:
                    if key in report:
                        continue
                    t = ps.cpu_times()
                    report[key] = [round(time.monotonic() - started, 2), round(t.system + t.user, 2)]
                    print(out.name, key, report[key], flush=True)
                    (out / "result.json").write_text(json.dumps(report, indent=2) + "\n")
                if "complete" in report:
                    return
            raise RuntimeError(f"Did not observe Android init boot completion. See {engine}")
        finally:
            if p.poll() is None:
                os.killpg(p.pid, signal.SIGINT)
                try:
                    p.wait(timeout=6)
                except subprocess.TimeoutExpired:
                    os.killpg(p.pid, signal.SIGKILL)
                    p.wait()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cli", type=Path)
    parser.add_argument("image", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument("--vcpus", type=int)
    parser.add_argument("--timeout", type=int, default=240)
    args = parser.parse_args()
    profile(args.cli.resolve(), args.image.resolve(), args.out.resolve(), args.vcpus, args.timeout)
