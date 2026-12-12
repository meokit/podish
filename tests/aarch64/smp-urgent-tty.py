"""Measure foreground TTY read wake latency while AArch64 peers are busy."""

import argparse
import os
import hashlib
import json
import math
import random
import re
import statistics
import subprocess
import threading
import time
from pathlib import Path
from queue import Empty, Queue


IMAGE = "docker.io/library/gcc:13-bookworm"
STREAM_MARKER = re.compile(r"^urgent-(?:start |read |ack |check )")


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def observe(output, incoming, log):
    for raw in output:
        row = (time.perf_counter_ns(), raw.decode("utf-8", errors="replace").rstrip("\r\n"))
        log.append(row)
        incoming.put(row)
    incoming.put(None)


def next_marker(incoming, pattern, timeout):
    deadline = time.monotonic() + timeout
    while True:
        try:
            row = incoming.get(timeout=max(0.001, deadline - time.monotonic()))
        except Empty:
            raise TimeoutError(f"expected guest marker {pattern}") from None
        if row is None:
            raise RuntimeError(f"guest exited before marker {pattern}")
        if STREAM_MARKER.match(row[1]):
            matched = re.fullmatch(pattern, row[1])
            if not matched:
                raise RuntimeError(f"expected {pattern}, received {row[1]}")
            return row[0], matched
        if time.monotonic() >= deadline:
            raise TimeoutError(f"expected guest marker {pattern}")


def run(args, name, cli, label, workers, requests, seed):
    command = [
        args.dotnet, str(cli), "run", "--rm", "--interactive", "--tty", "--log-driver", "none",
        "--fs-backend", "overlay-tmpfs", "--platform", "linux/arm64", "--vcpus", str(args.vcpus),
        f"-XX:JitMode={args.jit_mode}", "-v", f"./{args.guest_dir.as_posix()}:/probe:ro", IMAGE, "--",
        "/probe/smp-urgent-tty", str(workers), str(requests),
    ]
    incoming = Queue()
    log = []
    randomizer = random.Random(seed)
    result = {"package": name, "label": label, "workers": workers, "requests": [], "command": command}
    env = dict(os.environ, PODISH_PREFIX=str(args.store.resolve() / ".fiberpod"))
    with subprocess.Popen(command, cwd=args.store, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT) as child:
        reader = threading.Thread(target=observe, args=(child.stdout, incoming, log), daemon=True)
        reader.start()
        try:
            _, start = next_marker(incoming, fr"urgent-start workers={workers} foreground=(\d+) background=(-?\d+)",
                                   args.timeout)
            foreground, background = map(int, start.groups())
            if foreground <= 0 or (workers and (background <= 0 or foreground == background)):
                raise RuntimeError("foreground and background guest groups did not separate")
            for index in range(requests):
                ready, _ = next_marker(incoming, fr"urgent-read {index}", args.timeout)
                time.sleep(args.settle + randomizer.uniform(0, args.jitter))
                sent = time.perf_counter_ns()
                child.stdin.write(f"wake-{index}\n".encode("ascii"))
                child.stdin.flush()
                received, reply = next_marker(incoming, fr"urgent-ack {index} (\d+)", args.timeout)
                advanced = int(reply[1])
                if (workers and advanced == 0) or (not workers and advanced):
                    raise RuntimeError(f"unexpected background progress {advanced} at request {index}")
                result["requests"].append({
                    "index": index, "stdin_to_guest_us": (received - sent) / 1000,
                    "ready_to_input_us": (sent - ready) / 1000, "background_progress": advanced,
                })
            next_marker(incoming, fr"urgent-check requests={requests} workers={workers}", args.timeout)
            child.stdin.close()
            status = child.wait(timeout=args.timeout)
            if status:
                raise RuntimeError(f"guest failed with exit code {status}")
        finally:
            if child.poll() is None:
                child.kill()
                child.wait()
            reader.join(timeout=5)
            (args.out / f"{label}.log").write_text(
                "".join(f"{tick} {text}\n" for tick, text in log), encoding="utf-8")
        if reader.is_alive() or sum(bool(STREAM_MARKER.match(line)) for _, line in log) != 2 * requests + 2:
            raise RuntimeError("guest output did not contain exactly one marker for every read and acknowledgment")
    (args.out / f"{label}.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    return result


def latency_stats(row):
    values = sorted(item["stdin_to_guest_us"] for item in row["requests"])
    return {
        "median_us": statistics.median(values),
        "p95_us": values[math.ceil(len(values) * 0.95) - 1],
        "max_us": values[-1],
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--old", type=Path, required=True)
    parser.add_argument("--new", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--store", type=Path, help="working directory with the Podish image store")
    parser.add_argument("--guest-dir", type=Path, default=Path("guest"),
                        help="mounted fixture directory relative to the image store")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--vcpus", type=int, default=4)
    parser.add_argument("--workers", type=int, action="append")
    parser.add_argument("--requests", type=int, default=80)
    parser.add_argument("--pairs", type=int, default=3)
    parser.add_argument("--settle", type=float, default=0.065)
    parser.add_argument("--jitter", type=float, default=0.010)
    parser.add_argument("--timeout", type=float, default=20)
    parser.add_argument("--jit-mode", choices=("off", "exact", "region"), default="off")
    args = parser.parse_args()
    args.out = args.out.resolve()
    args.out.mkdir(parents=True, exist_ok=True)
    args.store = args.store.resolve() if args.store else args.out
    if args.guest_dir.is_absolute() or ".." in args.guest_dir.parts:
        parser.error("--guest-dir must be a relative path in the image store")
    variant_work = args.workers if args.workers is not None else [args.vcpus]
    binary_hash = sha256(args.store / args.guest_dir / "smp-urgent-tty")
    packages = {"old": args.old.resolve(), "new": args.new.resolve()}
    hashes = {
        name: {file.name: sha256(file) for file in cli.parent.iterdir()
               if file.name in {"Podish.Cli.dll", "Fiberish.Core.dll", "fibercpu.dll", "libfibercpu.dylib", "libfibercpu.so"}}
        for name, cli in packages.items()
    }
    trials = {}
    for workers in variant_work:
        for name, cli in packages.items():
            run(args, name, cli, f"w{workers}-warm-{name}", workers, min(8, args.requests), 867)
        pairs = []
        for index in range(args.pairs):
            order = tuple(packages) if index % 2 == 0 else tuple(reversed(packages))
            batch = {}
            for name in order:
                label = f"w{workers}-pair{index + 1}-{name}"
                batch[name] = latency_stats(run(args, name, packages[name], label, workers, args.requests, 1200 + index))
                print(json.dumps({"label": label, **batch[name]}), flush=True)
            pairs.append(batch)
        trials[workers] = pairs
    summary = {"guest_sha256": binary_hash, "packages": hashes, "pairs": trials,
               "vcpus": args.vcpus, "requests_per_run": args.requests,
               "workload": "host stdin write to foreground guest TTY acknowledgment"}
    (args.out / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
