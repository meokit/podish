# AArch64 SMP performance investigation

The follow-up [vCPU quiescence measurements](aarch64-smp-quiescence.md) time the native stop transition through peer acknowledgement and owner replay.

The cooperative round keeps one native execution scope per selected AArch64 lane. The decoder still gets the same 4,096-instruction checkpoints and the same block overshoot rules. Every selected lane may execute its first checkpoint even if a peer already requested a stop. Before further execution, the lane checks the stop flag, code-cache pressure, the global LLVM flush request and epoch, and pending LLVM publications. Exact steps use the existing single-instruction path. Mixed rounds keep i386 on vCPU 0 and use the nonblocking LLVM guard when an AArch64 worker could be joined by an i386 callback. Single-task slices and the SMP-disabled build use the ordinary entry point.

## Test setup

The macOS tests used an Apple M5 Max, macOS 27.2.1, LLVM 21.1.8, and .NET 11. Both A/B binaries were Release AArch64-only builds with the `3m` specialization preset and SMP enabled. The controls used four configured vCPUs in both variants. The only isolated A/B change was moving the cooperative loop from managed code into native execution. The later combined measurements include the managed file and memory changes.

The Make workload compiled zlib 1.3.1 `libz.a` at `-O3` using GCC 13.5.0 from `gcc:13-bookworm` for `linux/arm64`, manifest `sha256:4b7dec7edbee1a8fa73502fb4fa17634d1a71d2afd0ec3ccaae1372b9d2d28c3`. Each run extracted a fresh working tree. The guest timer covered `make libz.a`. CLI elapsed also covered process and filesystem setup, configure, and post-build `make test`. The archive SHA-256 was `5667f830a5b2c3827ee0393f736a8dac4f93ca22ba00a4f2782fe964d18f118d`. Node used `node:16-bullseye-slim`, version 16.20.2, with two V8 workers, asynchronous TurboFan optimization and checksum `2755658240,2063620608`. The Node timing includes CLI startup and uses two LLVM compiler workers with a hot threshold of 32 in exact and region modes. Podish profiling was disabled during timing. Node kept the same V8 optimization trace flags in every variant to verify that TurboFan finished.

## Where the time went on macOS

Each profile covers one whole CLI invocation of the pre-change build. Durations summed across live threads can overlap. Lane CPU covers the native slice including synchronous callbacks. Start parking measures a worker between assignments. The owner join starts after lane 0 returns and includes live peer execution. The post-native interval starts when the last active lane returns. Neither the full join nor the summed parking times measure mutex contention.

| LLVM exact, four vCPUs | Node workers | zlib `make -j4` |
| --- | ---: | ---: |
| Parallel rounds in scheduler timing probe | 6,490 | 153,957 |
| Rounds with all four lanes active | 429 | 144,541 |
| Solo slice calls | 6,014 | 129,341 |
| Native chunks across parallel lanes | 152,899 | 3,913,058 |
| Parallel lane dispatches | 14,742 | 599,664 |
| Summed parallel slice CPU | 1.38 s | 35.37 s |
| Owner prepare / complete walls | 3.5 / 65.9 ms | 62.2 / 607.9 ms |
| Owner after lane 0 / after last native wall | 102.1 / 12.1 ms | 3,150.3 / 335.1 ms |
| Earliest service stop to last native return | 80.9 ms | 2,213.9 ms |
| Summed start / completion spin wall | 62.0 / 24.2 ms | 3,202.2 / 1,018.3 ms |
| Summed worker start parking wall | 3.107 s | 28.598 s |

The separate trigger profile classified the earliest stopping lane in each round. On Node, 5,293 of 6,021 triggering rounds started with a fault. They included 4,512 writes, 403 instruction fetches, and 378 reads. The largest syscall counts were `mprotect` 283, `futex` 124, and `munmap` 122. On zlib, 109,239 of 150,413 triggering rounds started with a fault, including 54,899 writes, 36,901 instruction fetches, and 17,439 reads. A further 41,165 began with a deferred syscall, led by `readlinkat` 24,109, `openat` 4,506, and `newfstatat` 2,389. Nine stopped for other native statuses. The trigger counts classify the earliest reported stop, so later stops in the same round can have other causes.

The native lock probe first tried each acquisition immediately and measured elapsed wall until it acquired a blocking lock or rejected a try-only request. Held wall is summed across acquisitions. Compiler condition waits and compiler job CPU are recorded separately.

| Native LLVM exact domain | Node attempts / blocked wall / summed hold | zlib attempts / blocked wall / summed hold |
| --- | ---: | ---: |
| Shared execution gate | 164,991 / 0 / 1.94 s | 4,024,966 / 0 / 41.85 s |
| Compiler cache map | 606 / 10.7 µs / 0.240 ms | 19,707 / 0.658 ms / 7.19 ms |
| Compiler link | 246 / 5.1 µs / 6.08 ms | 3,497 / 0.598 ms / 95.46 ms |
| Queue `CanSubmit` | 1,335 / try-only / 0.068 ms | 35,231 / try-only / 2.25 ms |

The execution gate had no failed initial try in either sample and no generation flush at the ordinary arena size. Its instrumented acquisition wall was 9.08 ms on Node and 404.27 ms on zlib. The map lock had 3 and 350 failed initial tries, respectively. The link lock had 1 and 23. Queue admission saw 1 and 208 busy tries, against 971 and 18,572 credit or capacity rejections with the lock acquired. Compiler duplicate-key condition waits totaled 11.46 ms on Node and 18.03 ms on zlib. Compiler workers used 1.426 s and 19.36 s of CPU, respectively. Waiting on an empty compiler queue took 1.33 s and 20.65 s of summed worker wall.

The managed lock probe counted attempts, failed immediate tries, time to acquire after a failed try, and held wall in the selected FD, file, inode, and page scopes. No selected domain recorded a failed immediate try in these samples. On zlib the largest domains were HostPage at 4,196,254 attempts and 121.54 ms held, and backing slots at 1,995,498 attempts and 266.65 ms held. FD writes took 10,348 attempts and 7.95 ms held. File position took 1,679 attempts and 1.47 ms held. The Node profile recorded 245,170 HostPage attempts and 159,679 backing-slot attempts. Both runs reported zero runtime monitor contentions. This covers the wrapped scopes and the sampled invocations. It does not bound contention in unrelated workloads or in unmeasured locks.

The zlib native probe took 4.7% longer than the same diagnostic binary with its counters disabled in a single comparison. The separate managed lock and trigger probe took 2.8% longer. The A/B speed measurements below use uninstrumented builds.

A separate zlib invocation captured `readlinkat` paths and results after path argument decoding. All 40,412 calls used `AT_FDCWD`. There were 35,470 `EINVAL` results on non-symlinks, including 33,640 directories and 1,830 ordinary files. There were 4,916 `ENOENT` results and 26 successful symlink reads. The most frequent paths were `/usr`, `/usr/local`, and the GCC directories under `/usr/local/lib`. Every `EINVAL` path used 63 or fewer bytes before its NUL terminator. The 40,412 call count includes calls that did not trigger the first stop of a parallel round.

## Isolated cooperative-round results

Each mode had an excluded warmup per build, then alternating paired order. Make used three measured pairs and Node used seven. The measured zlib `-j4` build ran unchanged in all pairs. A frozen `-j1` run measured 24.266 s in the interpreter and 23.040 s in exact mode on the same four-vCPU configuration.

| Mac workload, four vCPUs | Original median | Cooperative median | Paired median speedup and range |
| --- | ---: | ---: | ---: |
| zlib build, interpreter | 12.487 s | 12.477 s | 1.008×, 0.999–1.015× |
| zlib build, LLVM exact | 13.222 s | 13.031 s | 1.025×, 1.007–1.026× |
| zlib CLI, LLVM exact | 19.816 s | 19.652 s | 1.017×, 1.005–1.018× |
| Node CLI, interpreter | 1.504 s | 1.493 s | 1.003×, 1.001–1.036× |
| Node CLI, LLVM exact | 1.586 s | 1.576 s | 1.005×, 0.993–1.033× |
| Node CLI, LLVM region | 1.615 s | 1.595 s | 1.013×, 0.988–1.120× |

The exact zlib pairs all improved. Median host CPU fell from 68.23 s to 67.08 s. The interpreter and Node gains were small compared with the spread between pairs. The five-translation-unit acceptance fixture compiled in about 0.8 s and did not speed up at `-j4` in the earlier Mac runs.

## Windows memory preparation check

The Windows tests used an AMD Ryzen AI Max PRO 390, .NET 11 and Clang 22.1.3. Both builds were Release AArch64-only interpreter builds with the `3m` preset and four vCPUs. Five alternating pairs followed one excluded warmup per build. For the isolated VM comparison the native loaded image bytes were identical.

The first-touch fixture uses four guest threads and 32,768 pages per thread, for 512 MiB in total. It reported checksum `5499705688064` in every run. Guest median time was 0.791811 s before and 0.786753 s after worker demand-zero preparation. Paired median speedup was 1.006×, with a range of 0.970–1.039×. CLI medians were 1.395831 and 1.383044 s. A separate instrumented run counted 131,076 prepared and committed pages across the whole invocation, with zero discarded. The isolated VM Node comparison used `--concurrent-recompilation` with V8 trace flags omitted. CLI medians were 2.165492 and 2.199422 s and both produced the expected worker checksum.

The combined Windows build before the cached `readlinkat` experiment ran three measured before/after zlib pairs at `make -j4`, alternating order after a warmup. Guest build medians were 30.136 and 30.095 s. CLI medians were 42.356 and 41.527 s. The paired medians were 1.048× for build time and 1.050× for CLI time, with ranges of 0.904–1.117× and 0.935–1.081×. Both ranges cross parity. All hashes and self-tests matched.

The single-task Windows control pinned each CLI to logical CPU 22. Three measured pairs after warmup timed BusyBox SHA-256 of `/usr/local/bin/node` from `node:18-alpine`. The SMP-disabled median was 4.723250 s and the four-vCPU SMP median was 4.798467 s, a 1.59% elapsed increase. Every run returned `121b6b8ae376f4de53592f1cca35ec4d4ee4691bb093dd650907e4eb7e6cef16`. The same pinned comparison at 60,000 CoreMark iterations returned 3,367.19 and 3,304.33 iter/s, a 1.87% throughput decrease. CoreMark validated its CRCs in all six measured runs.

## Combined macOS validation

This series includes the cooperative round, worker demand-zero preparation and the FD publication changes. It precedes the separate cached `readlinkat` experiment.

| Workload | SMP off, one vCPU | SMP on, one vCPU | SMP on, four vCPUs |
| --- | ---: | ---: | ---: |
| CoreMark exact, one runnable task | 16,090.10 iter/s | 16,413.62 iter/s | 16,432.50 iter/s |
| Node interpreter, elapsed | 1.504 s | 1.490 s | 1.482 s |
| Node exact, elapsed | 1.533 s | 1.540 s | 1.567 s |
| Node region, elapsed | 1.603 s | 1.602 s | 1.586 s |

CoreMark ran 200,000 fixed iterations in three rotated comparisons with valid CRCs. Node ran five rotated comparisons per execution mode. All measured changes from the SMP-disabled build stayed within 5%. The four-vCPU LLVM exact Node run took 2.23% longer than the SMP-disabled build. Both workloads passed all checks.

Final zlib medians below use three alternating pairs after one warmup per setting. Both settings use four configured vCPUs.

| Mode | `-j1` / `-j4` Make wall | `-j1` / `-j4` CLI wall | Paired Make speedup | Paired CLI speedup |
| --- | ---: | ---: | ---: | ---: |
| Interpreter | 24.249 / 12.521 s | 30.469 / 18.780 s | 1.938×, 1.910–1.955× | 1.625×, 1.612–1.632× |
| LLVM exact | 23.179 / 12.927 s | 29.610 / 19.484 s | 1.796×, 1.779–1.804× | 1.520×, 1.510–1.526× |

The combined Mac builds passed 8 of 8 dual-guest native tests, 8 of 8 AArch64-only SMP native tests, 7 of 7 SMP-disabled native tests, and 149 of 149 focused dual-guest managed tests. Four-vCPU Make and Node acceptance passed in the interpreter and both LLVM modes. The exact and region runs executed generated LLVM code in parallel slices and recorded CPU time in compiler workers. Native regressions cover a preset stop flag, the first checkpoint, the final partial checkpoint, precise stepping and the mixed i386 callback gate.

A separate cooperative exact zlib run with a 256 KiB LLVM arena completed 13 global epoch resets and produced the expected archive and self-test results. The diagnostic recorded 26 attempts at the exclusive flush gate, 18 failed immediate tries, and 3.43 ms of summed blocking wall. This forced-pressure run verifies progress and is excluded from the timing tables.

## Cached `readlinkat` follow-up

The worker path probes up to 64 pathname bytes and handles a positive cached lookup when the mounted filesystem and each traversed inode satisfy the stability checks. Missing cache entries, unresolved walks and contextual symlinks return to the owner. For a cached ordinary file or directory, the worker returns `EINVAL` without changing the guest output buffer.

The separate exact zlib probes compared the same combined runtime with and without the cached path. Each run recorded 26,285 worker-eligible `readlinkat` attempts. The worker completed 23,060 in the cached build, or 87.73%, all returning `EINVAL`. The number of rounds whose first reported stop was `readlinkat` fell from 24,003 to 2,789. The total number of rounds with an early stop fell from 148,511 to 130,225. These are diagnostic counts from separate runs. The larger 40,412 total includes calls outside worker attempts.

The latest Mac candidate passed 153 targeted managed tests, including cached readlink, mixed architecture, loader, descriptor races and resident page cases. In five uninstrumented paired Node runs, exact elapsed medians were 1.587 s before and 1.570 s after, with a paired speedup of 1.011× and range 0.997–1.027×. Region medians were 1.596 and 1.602 s, with a paired speedup of 0.995× and range 0.990–1.016×.

The Mac exact comparison used three rotated triples after warmup and an identical native library in both builds. At `-j4` the cached path improved median Make elapsed from 12.956 to 12.596 s and CLI elapsed from 19.538 to 19.152 s. Paired speedups were 1.029× for Make with a range of 1.020–1.034×, and 1.019× for CLI with a range of 1.014–1.024×. Median host CPU fell from 66.924 to 65.549 s. The final cached build's `-j1` median was 23.429 s and its four-vCPU `-j4` paired build speedup was 1.860×, with a range of 1.847–1.860×.

The isolated Mac interpreter `-j4` comparison used three rotated pairs after warmup. Median build time improved from 12.522 to 12.206 s and CLI time improved from 18.901 to 18.593 s. The paired speedups were 1.020× for Make with a range of 1.015–1.026×, and 1.017× for CLI with a range of 1.014–1.018×. Median host CPU fell from 47.080 to 46.572 s. One final interpreter `-j1` run of the same cached build took 24.223 s for Make and 30.453 s end to end.

The Windows interpreter comparison also used an identical native library. After warmup, three rotated zlib `-j4` pairs had Make medians of 29.140 and 27.116 s, with a paired speedup of 1.075× and range 1.034–1.100×. CLI medians were 41.419 and 38.295 s, with a paired speedup of 1.067× and range 1.019–1.082×. The archive and tests matched across all pairs.

The cached Mac build passed the final four-vCPU Make and Node acceptance in all three execution modes. Exact and region again executed generated LLVM code during parallel slices and recorded compiler worker CPU time. The archive and worker results matched the original fixtures.

The final Mac single-task CoreMark check used LLVM exact and 200,000 fixed iterations. Three rotated pairs after warmup had medians of 16,302.58 iter/s with SMP compiled out and 16,236.40 iter/s with SMP enabled and four configured vCPUs, a 0.41% throughput decrease. Every run validated its CRCs.

## Reproduction

Use `tests/aarch64/smp-make-benchmark.py` with the official `zlib-1.3.1.tar.gz` archive. Pull the pinned `linux/arm64` images into the chosen image store first. Use the same host, image store, guest arguments and vCPU count for both binaries. Keep profilers outside timed comparisons.

```sh
python3 tests/aarch64/smp-make-benchmark.py \
  --cli "$PODISH_CLI" --store "$PODISH_STORE" --zlib "$ZLIB_ARCHIVE" \
  --workload zlib --repetitions 3 --control-repetitions 0 --jit-mode exact

for mode in off exact region; do
  python3 tests/aarch64/smp-acceptance.py \
    --cli "$PODISH_CLI" --store "$PODISH_STORE" --vcpus 4 --jit-mode "$mode"
done
```

The exact pre-change source was captured from HEAD `c26d9c193e9990ce4d7144fd9a0f70f99e50d32f` and its working tree before this phase. The delta archive SHA-256 is `864c2480e2cdd58ba296caab0e14e52a297198dc9868f7fc22a0956e71ee312f`. The macOS scratch workspace `/private/tmp/podish-aarch64-smp.h3tBaM3i` contains `tune-baseline.lMZqjRqR` with the snapshots and binaries. The raw measurements and scripts are also saved in the development checkout under `artifacts/aarch64-smp-tuning`. The `podish-tune-*-probe.py` scripts apply the probes to copies of the captured source. The native probe writes CSV rows with a `.json` suffix.

In that scratch workspace, `podish-tune-prepare.sh` restores the frozen source. The managed probe script prepares `tune-profile-src` before the variant build. The workload scripts use the workspace's `sdk11`, OCI `store`, official zlib archive, and cached native build dependencies. Run the following on a fresh set of scratch output directories.

```sh
sh podish-tune-prepare.sh
cp -cR tune-baseline.lMZqjRqR/src tune-profile-src
python3 podish-tune-managed-probe.py tune-profile-src
sh podish-tune-build-variants.sh
python3 podish-tune-run-comparison.py probe
sh podish-tune-managed-lock-workloads.sh
python3 podish-tune-run-comparison.py ab
```
