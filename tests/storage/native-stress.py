#!/usr/bin/env python3
"""Bounded, real ARM64 Alpine volume stress/profile, one engine process per phase.

Requires an immutable prepared Alpine image with alpine-storage-stress.c built at
/bin/podish-storage-probe. Run on macOS; /usr/bin/time -lp reports RSS in bytes
and process rusage. Every trial directory is new, and only its own process
session is killed in the crash/timeout phases.
"""
import argparse
import csv
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time

TIERS = {"small": (256, 8, 64), "large": (2048, 32, 64)}
PROFILE_PREFIX = "PODISH_VOLUME_PROFILE "
METRIC_PREFIX = "STRESS_METRIC "
LATENCY_PREFIX = "STRESS_LATENCY "
HOST_KEYS = {
    "maximum resident set size": "max_rss_bytes",
    "peak memory footprint": "peak_footprint_bytes",
    "instructions retired": "instructions_retired",
    "cycles elapsed": "cycles_elapsed",
    "page reclaims": "page_reclaims",
    "page faults": "page_faults",
    "block input operations": "block_input_operations",
    "block output operations": "block_output_operations",
    "voluntary context switches": "voluntary_context_switches",
    "involuntary context switches": "involuntary_context_switches",
}
WRITE_METRICS = {
    "small_file_create", "sequential_write_fsync", "random_page_write_fdatasync",
    "mmap_dirty_msync_fsync", "hot_overwrite",
}


def parse_values(line, prefix):
    values = dict(word.split("=", 1) for word in line[len(prefix):].split())
    return {key: (int(value) if value.isdigit() else value) for key, value in values.items()}


def parse_log(text):
    host = {}
    metrics, latency, profile = [], [], []
    for line in (s.strip() for s in text.splitlines()):
        if line.startswith(PROFILE_PREFIX):
            profile.append(parse_values(line, PROFILE_PREFIX))
        elif line.startswith(METRIC_PREFIX):
            metrics.append(parse_values(line, METRIC_PREFIX))
        elif line.startswith(LATENCY_PREFIX):
            latency.append(parse_values(line, LATENCY_PREFIX))
        elif m := re.fullmatch(r"(real|user|sys) ([0-9.]+)", line):
            host[f"{m.group(1)}_s"] = float(m.group(2))
        elif m := re.fullmatch(r"(\d+)\s+(.+)", line):
            if m.group(2) in HOST_KEYS:
                host[HOST_KEYS[m.group(2)]] = int(m.group(1))
    return host, metrics, latency, profile


def store_size(store):
    files = [path.stat() for path in store.rglob("*") if path.is_file()]
    return {
        "backing_files": len(files),
        "backing_logical_bytes": sum(f.st_size for f in files),
        "backing_allocated_bytes": sum(f.st_blocks * 512 for f in files),
    }


def kill_owned_session(process):
    if process.poll() is None:
        try:
            # start_new_session=True below created this exclusive process group.
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
    process.wait(timeout=10)


class Runner:
    def __init__(self, args):
        self.args = args
        self.rows = []
        self.args.out.mkdir(parents=True, exist_ok=False)
        metadata = {
            "host": dict(system=os.uname().sysname, release=os.uname().release, machine=os.uname().machine),
            "image": str(args.image.resolve()),
            "cli": str(args.cli.resolve()),
            "tiers": args.tier,
            "formats": args.format,
            "crash_count": args.crash_count,
            "profile_enabled": True,
            "notes": "macOS rusage is per emulator invocation; byte-store counters are logical, not physical device writes",
        }
        (args.out / "run.json").write_text(json.dumps(metadata, indent=2) + "\n")

    def command(self, store, fmt, quota, guest_args):
        return [
            "/usr/bin/time", "-lp", str(self.args.dotnet.resolve()), str(self.args.cli.resolve()),
            "run", "--rm", "--network", "private", "--fs-backend", "layerfs",
            "--data-volume", f"{store.resolve()}:/data", "--data-volume-format", fmt,
            *(["--data-quota-bytes", str(quota)] if quota is not None else []),
            "--tmpfs", "/tmp", "--tmpfs", "/run", str(self.args.image.resolve()),
            "/bin/podish-storage-probe", *map(str, guest_args),
        ]

    def phase(self, trial, tier, fmt, quota, label, guest_args, crash_delay=None):
        store = trial / "volume"
        log = trial / f"{label}.log"
        cmd = self.command(store, fmt, quota, guest_args)
        env = dict(os.environ, PODISH_STORAGE_PROFILE="1")
        (trial / f"{label}.argv.json").write_text(json.dumps(cmd, indent=2) + "\n")
        start = time.perf_counter_ns()
        timed_out = False
        armed = False
        with log.open("wb") as out:
            p = subprocess.Popen(cmd, cwd=trial, env=env, stdout=out,
                                 stderr=subprocess.STDOUT, start_new_session=True)
            try:
                if crash_delay is None:
                    p.wait(timeout=self.args.timeout)
                else:
                    deadline = time.monotonic() + self.args.timeout
                    while time.monotonic() < deadline and p.poll() is None:
                        if "CRASH_ARMED" in log.read_text(errors="replace"):
                            armed = True
                            time.sleep(crash_delay)
                            break
                        time.sleep(0.01)
                    if p.poll() is not None or not armed:
                        timed_out = not armed
                    kill_owned_session(p)
            except subprocess.TimeoutExpired:
                timed_out = True
                kill_owned_session(p)
            finally:
                if p.poll() is None:
                    kill_owned_session(p)
        host_elapsed = time.perf_counter_ns() - start
        text = log.read_text(errors="replace")
        host, metrics, latency, profiles = parse_log(text)
        if crash_delay is None:
            passed = not timed_out and p.returncode == 0 and "STORAGE_STRESS_PASS" in text
            if fmt == "persistentfs" and not self.args.allow_unprofiled:
                passed = passed and len(profiles) == 1 and profiles[0]["commit_attempts"] == profiles[0]["commit_successes"]
        else:
            passed = not timed_out and armed and "CRASH_COMMIT_ACK" in text and p.returncode == -signal.SIGKILL
        logical = sum(m["bytes"] for m in metrics if m["name"] in WRITE_METRICS)
        row = {
            "tier": tier, "format": fmt, "quota_bytes": quota, "phase": label,
            "pass": passed, "returncode": p.returncode, "timeout": timed_out,
            "host_elapsed_ns": host_elapsed, "crash_delay_s": crash_delay,
            **store_size(store), **host,
            "metrics": metrics, "latency": latency, "profiles": profiles,
            "logical_workload_write_bytes": logical,
        }
        if len(profiles) == 1:
            profile = profiles[0]
            total = sum(profile[k] for k in ("metadata_write_bytes", "payload_write_bytes", "header_write_bytes"))
            row["adapter_write_bytes"] = total
            if logical:
                row["adapter_write_amp"] = total / logical
        self.rows.append(row)
        self.save()
        print(f"{tier:12} {fmt:13} {label:15} {'PASS' if passed else 'FAIL'} "
              f"{host_elapsed / 1e9:7.3f}s store={row['backing_allocated_bytes'] / 1048576:.2f}MiB", flush=True)
        if not passed:
            print(text[-4000:], file=sys.stderr)
            raise RuntimeError(f"{tier}/{fmt}/{label}: failed; inspect {log}")

    def save(self):
        (self.args.out / "results.json").write_text(json.dumps(self.rows, indent=2) + "\n")
        fields = ["tier", "format", "quota_bytes", "phase", "pass", "returncode", "host_elapsed_ns",
                  "real_s", "user_s", "sys_s", "max_rss_bytes", "peak_footprint_bytes",
                  "backing_files", "backing_logical_bytes", "backing_allocated_bytes",
                  "logical_workload_write_bytes", "adapter_write_bytes", "adapter_write_amp",
                  "commit_attempts", "commit_successes", "commit_ns", "metadata_serialize_ns",
                  "metadata_write_bytes", "payload_write_bytes", "header_write_bytes",
                  "flush_calls", "flush_ns", "quota_scans", "quota_scan_ns"]
        with (self.args.out / "results.csv").open("w", newline="") as out:
            writer = csv.DictWriter(out, fields, extrasaction="ignore")
            writer.writeheader()
            for row in self.rows:
                counters = row["profiles"][0] if len(row["profiles"]) == 1 else {}
                writer.writerow({**row, **counters})

    def matrix(self, tier, fmt, with_quota):
        n, mib, ops = TIERS[tier]
        quota = 128 * 1024 * 1024 if fmt == "persistentfs" and with_quota else None
        label = fmt if with_quota or fmt == "silkfs" else f"{fmt}-unlimited"
        trial = self.args.out / f"{tier}-{label}"
        trial.mkdir()
        (trial / "volume").mkdir()
        for phase, guest_args in (
            ("setup", ["setup", n]),
            ("io", ["io", mib]),
            ("hot-batch", ["hot", ops, 32]),
            ("hot-every", ["hot", ops, 1]),
            ("churn", ["churn", n]),
            ("verify", ["verify", n, mib, ops]),
        ):
            self.phase(trial, tier, fmt, quota, phase, guest_args)
        # Bounded process-kill stress at two different times into subsequent
        # volatile writes; every previously acknowledged durable file is checked.
        for i in range(1, self.args.crash_count + 1):
            delay = (0.005, 0.070, 0.15)[(i - 1) % 3]
            self.phase(trial, tier, fmt, quota, f"crash-{i}", ["crash", i], delay)
            self.phase(trial, tier, fmt, quota, f"recover-{i}", ["recover", n, mib, ops, i])

    def quota(self):
        trial = self.args.out / "quota-persistentfs"
        trial.mkdir()
        (trial / "volume").mkdir()
        self.phase(trial, "quota", "persistentfs", 64 * 4096, "quota-fill", ["quota-fill"])
        self.phase(trial, "quota", "persistentfs", 32 * 4096, "quota-shrink", ["quota-shrink"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", required=True, type=Path)
    parser.add_argument("--cli", required=True, type=Path)
    parser.add_argument("--image", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--tier", action="append", choices=TIERS)
    parser.add_argument("--format", action="append", choices=("silkfs", "persistentfs"))
    parser.add_argument("--persistent-unlimited", action="store_true",
                        help="Run additionally without quota, for comparison to SilkFS")
    parser.add_argument("--crash-count", type=int, default=2, choices=range(4))
    parser.add_argument("--timeout", type=int, default=120, choices=range(10, 301))
    parser.add_argument("--allow-unprofiled", action="store_true")
    parser.add_argument("--skip-quota", action="store_true")
    args = parser.parse_args()
    if sys.platform != "darwin":
        parser.error("runner currently uses macOS /usr/bin/time -lp")
    args.tier = args.tier or ["small", "large"]
    args.format = args.format or ["silkfs", "persistentfs"]
    for path in (args.dotnet, args.cli, args.image / "image.json"):
        if not path.is_file():
            parser.error(f"missing {path}")
    runner = Runner(args)
    for tier in args.tier:
        for fmt in args.format:
            runner.matrix(tier, fmt, True)
            if fmt == "persistentfs" and args.persistent_unlimited:
                runner.matrix(tier, fmt, False)
    if "persistentfs" in args.format and not args.skip_quota:
        runner.quota()
    print(f"PASS {len(runner.rows)} bounded Native Alpine phases; {args.out}")


if __name__ == "__main__":
    main()
