#!/usr/bin/env python3
"""Run the AArch64 SMP Make/GCC and Node/V8 workloads inside Podish."""

import argparse
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time


MAKE = """
set -eu
work=$(mktemp -d)
cd "$work"
cat > Makefile <<'EOF'
.PHONY: all
all: check
check: main.o alpha.o beta.o gamma.o delta.o
	$(CC) -o $@ $^
%.o: %.c
	$(CC) -O2 -Wall -Werror -c -o $@ $<
EOF
cat > main.c <<'EOF'
#include <stdio.h>
int check_alpha(int), check_beta(int), check_gamma(int), check_delta(int);
int main(void) {
    int result = check_alpha(7) + check_beta(7) + check_gamma(7) + check_delta(7);
    printf("make-check=%d\\n", result);
    return result == 171 ? 0 : 1;
}
EOF
printf '%s\\n' 'int check_alpha(int x) { return x * x; }' > alpha.c
printf '%s\\n' 'int check_beta(int x) { return 3 * x + 1; }' > beta.c
printf '%s\\n' 'int check_gamma(int x) { return (x << 3) - 5; }' > gamma.c
printf '%s\\n' 'int check_delta(int x) { return x * 7; }' > delta.c
make -j"$1" CC="$2"
./check
"""

NODE = """
'use strict';
const {Worker} = require('worker_threads');
const barrier = new SharedArrayBuffer(4);
const workerSource = `
  const {parentPort, workerData} = require('worker_threads');
  const barrier = new Int32Array(workerData.barrier);
  if (Atomics.add(barrier, 0, 1) === 0) {
    while (Atomics.load(barrier, 0) < 2) {
      if (Atomics.wait(barrier, 0, 1, 30000) === 'timed-out') {
        throw new Error('second worker did not reach the barrier');
      }
    }
  } else {
    Atomics.notify(barrier, 0);
  }
  function smpHot(seed) {
    let value = seed;
    for (let i = 0; i < 512; ++i) {
      value = Math.imul(value ^ i, 1664525) + 1013904223 | 0;
    }
    return value;
  }
  let checksum = 0;
  let batch = 0;
  function warm() {
    for (let i = 0; i < 64; ++i) {
      checksum = (checksum + smpHot(workerData.seed + batch * 64 + i)) >>> 0;
    }
    if (++batch < 16) setImmediate(warm);
    else parentPort.postMessage(checksum);
  }
  warm();
`;
function start(seed) {
  return new Promise((resolve, reject) => {
    const worker = new Worker(workerSource, {eval: true, workerData: {seed, barrier}});
    let checksum;
    worker.on('message', result => { checksum = result; });
    worker.on('error', reject);
    worker.on('exit', code => {
      if (code || checksum === undefined) reject(new Error('worker exit ' + code));
      else resolve(checksum);
    });
  });
}
Promise.all([start(1), start(23)]).then(results => {
  console.log('\\nnode-check=' + results.join(','));
}, error => {
  console.error(error);
  process.exitCode = 1;
});
"""


def node_checksum(seed):
    mask = 2**32 - 1
    checksum = 0
    for value in range(seed, seed + 1024):
        for index in range(512):
            value = ((value ^ index) * 1664525 + 1013904223) & mask
        checksum = (checksum + value) & mask
    return checksum


def run(cli, args, image, command, trace):
    env = os.environ.copy()
    env["FIBERCPU_LLVM_JIT_SCHEDULER_TRACE"] = str(trace)
    jit_args = [f"-XX:JitMode={args.jit_mode}"]
    if args.jit_mode != "off":
        jit_args += ["-XX:JitWorkers=2", "-XX:JitHotThreshold=32"]
    started = time.monotonic()
    process = subprocess.run(
        cli + [
            "run", "--rm", "--log-driver", "none", "--fs-backend", "overlay-tmpfs",
            "--platform", "linux/arm64", "--vcpus", str(args.vcpus), *jit_args,
            image, "--", *command,
        ],
        cwd=args.store,
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=args.timeout,
    )
    print(process.stdout, end="")
    if process.returncode:
        raise RuntimeError(f"{image} exited with status {process.returncode}")
    print(f"{image} completed in {time.monotonic() - started:.2f}s")
    if args.jit_mode != "off":
        events = trace.read_text() if trace.is_file() else ""
        worker = re.search(r"^worker_cpu_ns,([1-9]\d*)$", events, re.M)
        if "arm_parallel_execute" not in events.splitlines() or not worker:
            raise RuntimeError(f"{image} did not execute asynchronously compiled Podish LLVM code in a parallel slice")
        print(f"Podish {args.jit_mode} LLVM code executed in a parallel slice, compiler worker CPU {worker[1]} ns")
    return process.stdout


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cli", type=Path, required=True, help="Podish executable or Podish.Cli.dll")
    parser.add_argument("--store", type=Path, default=Path.cwd(), help="Directory containing .fiberpod")
    parser.add_argument("--vcpus", type=int, default=4)
    parser.add_argument("--jit-mode", choices=("off", "exact", "region"), default="off")
    parser.add_argument("--workload", choices=("all", "make", "node"), default="all")
    parser.add_argument("--timeout", type=int, default=180)
    parser.add_argument("--gcc-image", default="docker.io/library/gcc:13-bookworm")
    parser.add_argument("--gcc", default="/usr/local/bin/aarch64-linux-gnu-gcc")
    parser.add_argument("--node-image", default="docker.io/library/node:16-bullseye-slim")
    args = parser.parse_args()
    cli_path = args.cli.resolve(strict=True)
    cli = ["dotnet", str(cli_path)] if cli_path.suffix == ".dll" else [str(cli_path)]
    if args.vcpus < 2:
        parser.error("SMP acceptance requires at least two vCPUs")

    try:
        with tempfile.TemporaryDirectory(prefix="podish-smp-acceptance-") as temporary:
            trace_dir = Path(temporary)
            if args.workload in ("all", "make"):
                output = run(cli, args, args.gcc_image,
                             ["/bin/sh", "-ec", MAKE, "make-acceptance", str(args.vcpus), args.gcc],
                             trace_dir / "make.trace")
                if "make-check=171" not in output.splitlines():
                    raise RuntimeError("Make/GCC checksum missing")
            if args.workload in ("all", "node"):
                output = run(cli, args, args.node_image,
                             ["/usr/local/bin/node", "--trace-opt", "--trace-concurrent-recompilation",
                              "--concurrent-recompilation", "-e", NODE],
                             trace_dir / "node.trace")
                expected = f"node-check={node_checksum(1)},{node_checksum(23)}"
                if expected not in output.splitlines():
                    raise RuntimeError(f"Node worker checksum missing: {expected}")
                if not re.search(r"(?:marking|queued)[^\r\n]*smpHot[^\r\n]*concurrent", output, re.I) or not re.search(
                    r"completed optimizing[^\r\n]*smpHot", output
                ):
                    raise RuntimeError("V8 did not complete asynchronous optimization of smpHot")
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
