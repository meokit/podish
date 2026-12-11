# AArch64 SMP performance investigation

The follow-up [vCPU quiescence measurements](aarch64-smp-quiescence.md) time the native stop transition through peer acknowledgement and owner replay.

The initial cooperative-round experiment kept one native execution scope per selected AArch64 lane. It retained the 4,096-instruction outer checkpoint and block overshoot rules. Mixed rounds kept i386 on vCPU 0 and used the nonblocking LLVM guard for AArch64 workers that an i386 callback could join. At that stage, single-task slices and the SMP-disabled build used the ordinary entry point.

The current SMP scheduler uses a 1,024-instruction shared stop checkpoint and a 16,384-instruction solo urgent checkpoint. Mixed ARM workers and peers entering with a service stop already pending retain their first outer checkpoint for that stop. Urgent host ingress can stop at the next short checkpoint. Exact steps and SMP-disabled execution retain the ordinary entry path. [External signal and foreground wake measurements](#macos-external-signal-and-foreground-wake-latency)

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

## Shared-address-space Node throughput

The follow-up used the same Apple M5 Max, macOS 27.2.1, LLVM 21.1.8, and .NET 11 with AArch64 Release, SMP enabled, and the `3m` preset. The comparison starts at `4847b014cc9912a9405fb09688ed7ecfb4c54f80`. The final source patch has SHA-256 `c1541c65043686850629a2fe3cf848efc80cd5246e01adaf2a191129b0ca9c43`. LLVM exact used two compiler workers and threshold 32. Every run used a fresh Podish process and the pinned `linux/arm64` Node 16.20.2 image manifest `6667d537c180a07f5ac85d7418f35a89d80166ba383ff5f93b7d2539172f2971`. [Source and run provenance](../artifacts/aarch64-node-shared-mm/timer-fix/README.md)

Both vCPU configurations ran the same four `worker_threads` in one guest address space. Each generated, compressed, and decompressed 256 fixed 64 KiB inputs. The four workloads verified 64 MiB per invocation. The fixture kept the original 120-second shared-memory start gate. Its SHA-256 is `5a304776a45cbcf9b1d871ff3d9e1ed7c074c43338495576849aaf7ff7977b59`, and the four verified hash/length pairs are `[[2201625062,6977854],[2537115533,6977971],[1438398318,6977913],[930389162,6977971]]`. Work wall begins when the host receives the marker that all four workers are ready and ends when it receives the last result marker. CLI wall includes startup and teardown. Host CPU sums process CPU across threads. [Guest fixture](../tests/aarch64/smp-shared-node.js)

- Four canceled futex timeouts remained indexed in the wheel when work started. With no live timer, the old nullable lookup still blocked extra execution in every measured full budget-only round. The explicit two-tick live deadline check admitted 12,938 of 13,285 such rounds in one follow-up profile. Early-lane wait fell from 7.236 to 2.526 summed vCPU-seconds, while guest retirement and native slice CPU were nearly constant. The independent owner idle change parks until an eligible deadline or an external wake and preserves canceled-only cleanup. [Timer profiles](../artifacts/aarch64-node-shared-mm/timer-fix/README.md)
- A separate probe counted about 66.6 million signed integer-to-double conversions. On native Arm64 without SoftFloat, conversions in the exactly representable range can retain host and guest floating-point state without a save/restore cycle. Two rotated runs after the timer change measured a four-vCPU work speedup of 1.209–1.311×. One-vCPU work also improved by 1.228–1.266×. [Isolated conversion measurements](../artifacts/aarch64-node-shared-mm/timer-fix/timed-fp-exact-double/summary.json)
- The four-vCPU LLVM probe observed 789.5 million generic atomic calls, all aligned halfword relaxed loads. LLVM's SROA pass weakened alignment because the original memory probe carried an unused stack-buffer input on a returning miss path. The shared probe now starts with an empty pointer and gets the host pointer only on a successful hit. Matched guest blocks generated `align 2` and an inline `ldrh` in place of the host helper relocation. Two same-managed-binary comparisons measured 1.072–1.087× work and 1.057–1.059× CLI speedups at four vCPUs. The focused native test also exercised odd addresses, odd host backing, cross-page replay, writeback and precise faults. [Isolated aligned-load measurements](../artifacts/aarch64-node-shared-mm/timer-fix/timed-halfword-alignment/summary.json)

The final comparison used three rotated old/new pairs per vCPU count after warmup, with all probes off. Values below are medians. Each speedup is the median of the three paired ratios, with their range in brackets. All 16 invocations, including warmups, produced the same checked outputs. [Final pair data](../artifacts/aarch64-node-shared-mm/timer-fix/release-timed-node/summary.json)

| Metric | Baseline, 1 vCPU | Final, 1 vCPU | Paired speedup | Baseline, 4 vCPUs | Final, 4 vCPUs | Paired speedup |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Work wall | 8.620 s | 6.969 s | 1.237× [1.234, 1.265] | 4.947 s | 2.760 s | 1.793× [1.749, 1.800] |
| CLI wall | 10.654 s | 9.012 s | 1.182× [1.180, 1.195] | 6.369 s | 4.172 s | 1.513× [1.512, 1.528] |
| Host CPU | 21.526 s | 18.176 s | 1.182× [1.177, 1.192] | 22.017 s | 16.089 s | 1.363× [1.358, 1.378] |

Pairing one and four vCPUs within each round and the same package, the work speedup rose from 1.742× [1.726, 1.779] to 2.525× [2.447, 2.533]. CLI speedup rose from 1.672× [1.669, 1.706] to 2.160× [2.138, 2.161]. Four-vCPU startup medians were 1.290 and 1.282 seconds. [Final pair and marker data](../artifacts/aarch64-node-shared-mm/timer-fix/release-timed-node/)

A different shared-address-space control ran two static AArch64 pthread workers with 50 million integer iterations each. All three pairs verified `2599871305,2960089664`. Guest work wall was 309.554→309.836 ms at one vCPU and 162.728→162.558 ms at four. The paired one-vCPU range was 0.992–1.003× and the four-vCPU range was 1.001–1.003×. [Pthread control data](../artifacts/aarch64-node-shared-mm/timer-fix/release-timed-pthread/summary.json)

The final-package Zstd check used the pinned full upstream GCC target, LLVM exact and four configured vCPUs. One `make -j4` run compiled 33 C translation units and one assembly object in 96.892 seconds, with CLI wall 98.120 seconds, host CPU 408.942 seconds and guest Make CPU 302.931 seconds. A later `make -j1` run with the same package took 219.766 seconds for Make and 220.926 seconds for the CLI. The single observations give 2.268× Make and 2.252× CLI speedups. Both archives matched `78119fdb30e98f98f3b04ee7f4f4e83898b0f6887886fc0d382c076894450b41`, and both round trips matched `262144,60820,4f2b21f9e23c85d1`. The earlier study provides three rotated `-j1`/`-j4` pairs. [Parallel spot](../artifacts/aarch64-node-shared-mm/timer-fix/release-zstd/summary.json) · [Serial spot](../artifacts/aarch64-node-shared-mm/timer-fix/release-zstd-j1/summary.json) · [Pinned inputs and three pairs](aarch64-zstd-build-benchmark.md)

One-runnable CoreMark used LLVM exact and 200,000 iterations. After warmup, final SMP-disabled throughput was 16,425.76 iterations per second and final SMP with four configured vCPUs was 16,389.41. The three paired enabled/disabled throughput ratios had median 0.9966× and range 0.9939–1.0005×. The disabled baseline was 16,413.62 iterations per second. All checked CRCs matched. Final native CTest passed 10/10 with SMP and 7/7 with SMP disabled. Real Make/GCC and Node passed in the interpreter and both LLVM modes, with generated ARM code executed in parallel slices in exact and region. [CoreMark pairs](../artifacts/aarch64-node-shared-mm/timer-fix/release-coremark/summary.json) · [Acceptance logs](../artifacts/aarch64-node-shared-mm/timer-fix/README.md)

One separate run per vCPU count used the final source with native-slice CPU/retirement and round timestamps. It recorded 18.845 billion guest instructions in 7.003 native CPU-seconds at one vCPU and 18.862 billion in 8.112 CPU-seconds at four. Native slice CPU per instruction was 0.372 versus 0.430 nanoseconds, or 15.7% higher at four vCPUs. The earlier baseline profile measured about 34% with extra instrumentation. The low-perturbation follow-up omits per-operation probes and does not isolate each source of the remaining gap. [One-vCPU counters](../artifacts/aarch64-node-shared-mm/timer-fix/release-profile-v1/native-engine-summary.json) · [Four-vCPU counters](../artifacts/aarch64-node-shared-mm/timer-fix/release-profile-v4/native-engine-summary.json)

In the four-vCPU profile, 12,915 full rounds without a stop request accumulated 1.945 vCPU-seconds after individual lanes acknowledged, or 20.8% of their available four-lane capacity. In the 3,827 rounds with an explicit request, time to the last peer acknowledgement summed to 19.061 ms, or 0.69% of the 2.775-second work window, with p50/p95/p99 of 2.583/17.292/44.417 microseconds. Early acknowledgement capacity sums across lanes, while request latency contributes at most once per round. [Round timestamps and denominators](../artifacts/aarch64-node-shared-mm/timer-fix/release-profile-v4/round-work-summary.json)

To run the tracked fixture, set `PODISH_CLI` to an absolute CLI DLL path, and set `PODISH_STORE` to the existing store for the pinned arm64 Node image. Run these commands from the repository. The fixture takes one required positive round count per worker. Use `256` for the measurements above.

```sh
fixture_dir=$(cd tests/aarch64 && pwd)
cd "$PODISH_STORE"
for cpus in 1 4; do
  dotnet "$PODISH_CLI" --root "$PODISH_STORE/.fiberpod" run --rm --log-driver none --vcpus "$cpus" \
    --fs-backend overlay-tmpfs --platform linux/arm64 \
    -XX:JitMode=exact -XX:JitWorkers=2 -XX:JitHotThreshold=32 \
    -v "$fixture_dir:/profile:ro" docker.io/library/node:16-bullseye-slim \
    -- /usr/local/bin/node --concurrent-recompilation /profile/smp-shared-node.js 256
done
```

For the source-pinned paired comparison, copy the checked fixture under `store/podish-node-shared-mm` and put the archived scripts under `node-shared-mm/timer-fix` in the Mac measurement workspace. Run the commands below from that script directory. The runner excludes one warmup per package and vCPU count, reverses order, and checks the work summaries against an independent host reference. Separate acceptance runs check asynchronous TurboFan completion and execution of generated code in the exact and region modes. [Workspace layout and scripts](../artifacts/aarch64-node-shared-mm/timer-fix/README.md)

```sh
sh qualify-probe-pointer-final.sh timings
sh qualify-probe-pointer-final.sh zstd
sh qualify-probe-pointer-final.sh off
sh qualify-probe-pointer-final.sh sole
sh qualify-probe-pointer-final.sh acceptance
```

## Extended continuation for a shared address space

This follow-up starts from `f1d5658b7c9835dd1af2e143d6af02ce91bd1ce0` and reuses the 64 MiB four-worker fixture, finite start gate, pinned Node image, and LLVM exact settings above. The existing initial budget remains 250,000 guest instructions. A full eligible AArch64 round in which all selected tasks share the same managed and native address space can now continue for a nominal maximum of 1,000,000 extra instructions. Split address spaces retain the original cap. The existing stop checkpoints and other admission conditions still apply. Shared-native single-register transfers also fold natural alignment and range into one check. Pair transfers retain the page-end check.

On the same scratch binary, replacing the 250,000 extra cap with 1,000,000 gave four-vCPU work speedups of 1.102× and 1.130×, and CLI speedups of 1.071× and 1.078× across two opposite-order pairs. Two independent 500,000/1,000,000 pairs gave work speedups of 1.064× and 1.069×. The direct four-vCPU diagnostic saw full no-request early acknowledgement capacity of 1.986, 1.345, and 0.704 vCPU-seconds at the three caps. Explicit stop p99 was 56.3, 50.4, and 55.3 microseconds in the single diagnostics. A separate two-worker timing control straddled parity. Its 250,000/1,000,000 probes measured 0.366→0.108 vCPU-seconds of early acknowledgement capacity and 31.8→35.9 microseconds at stop p99. [Cap timings and direct traces](../artifacts/aarch64-node-shared-mm/next-f1d5658b/README.md)

The isolated scalar change passed the precise fault and alignment tests. Its Mac four-vCPU work ratios were 1.002× and 1.021×, with host CPU reduced in both pairs. The shortened Windows interpreter case used 32 rounds per worker and four vCPUs. Its two work pairs were 1.868→1.345 seconds and 2.131→1.354 seconds. [Scalar checks and both hosts](../artifacts/aarch64-node-shared-mm/scalar-guard/README.md)

A scratch ORC address observer resolved the busiest recipe to the pinned guest ELF's `longest_match+0x78`, pinned PC `0x14e2d28`. The four-vCPU one-second work samples contained both hot memory accesses and branch-link operations in that function. An exact self-edge change measured work ratios of 1.005× and 0.994×. Adding the cyclic GPR promotion pass produced a verified direct host backedge, but the two CLI ratios were 0.9999× and 1.0014×. The emitted host function grew from 736 to 1,196 bytes. Both self-edge experiments remain outside the production changes. [ELF match](../artifacts/aarch64-node-shared-mm/next-f1d5658b/hot-guest-elf-match.json) · [Emitted code and negative experiments](../artifacts/aarch64-node-shared-mm/next-f1d5658b/README.md)

The combined cap and scalar release was built from the frozen runtime and test delta with SHA-256 `f7010c74f003a3ccac9fe088a0cc9bc482d63861b2f1e80e43d43c23a2bd4a08`. Three rotated old/new pairs per vCPU count used that release and the clean `f1d5658b` package. All 16 runs, including warmups, passed the same guest checksums and byte counts. [Matched run data](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-timed-node/summary.json)

| Metric | f1d5658b, 1 vCPU | Combined, 1 vCPU | f1d5658b, 4 vCPUs | Combined, 4 vCPUs | Four-vCPU paired speedup |
| --- | ---: | ---: | ---: | ---: | ---: |
| Work wall | 6.913 s | 6.953 s | 2.827 s | 2.481 s | 1.137× [1.133, 1.159] |
| CLI wall | 8.969 s | 9.009 s | 4.221 s | 3.865 s | 1.092× [1.090, 1.110] |
| Host CPU | 18.087 s | 18.104 s | 16.185 s | 15.763 s | 1.029× [1.025, 1.035] |

The same-package one-to-four vCPU paired work speedup rose from 2.451× [2.413, 2.481] to 2.803× [2.768, 2.821]. CLI speedup rose from 2.125× [2.079, 2.138] to 2.331× [2.292, 2.349]. The one-vCPU work and CLI pair ranges both crossed parity. [Matched run data](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-timed-node/summary.json)

The combined package was also compared in three rotated two-worker Node pairs at two vCPUs and 32 MiB. Work median fell from 2.320 to 2.125 seconds, speedup 1.092× [1.062, 1.102]. CLI time fell from 3.604 to 3.386 seconds, 1.069× [1.052, 1.073]. The static pthread control stayed within 0.7% of baseline work time across the one- and four-vCPU pairs. Mac native tests passed 10/10 with SMP and 7/7 with SMP compiled out. Mac managed tests passed 54/54 and 31/31. Make/GCC and asynchronous Node passed the interpreter, exact, and region modes, with confirmed generated code execution in parallel slices for both LLVM modes. [Two-worker Node](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-timed-two-worker/summary.json) · [Static pthread control](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-timed-pthread/summary.json) · [Archived test logs](../artifacts/aarch64-node-shared-mm/next-f1d5658b/README.md)

The full pinned Zstd regression used LLVM exact, four configured vCPUs, and the same final package for both job counts. The `make -j4` spot took 95.451 seconds in Make and 96.667 seconds end to end. The later `make -j1` spot took 220.362 and 221.525 seconds. The ratios of these two single observations are 2.309× for Make and 2.292× end to end. The previous `f1d5658b` package's separate `-j4` spot was 96.892 seconds in Make. The archive digest, all 33 C translation units and round-trip result matched. [Final parallel spot](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-zstd/summary.json) · [Final serial spot](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-zstd-j1/summary.json) · [Prior runs and fixture](aarch64-zstd-build-benchmark.md)

Single-runnable CoreMark at 200,000 iterations compared the old SMP-disabled, combined SMP-disabled and combined four-configured-vCPU builds in three rotations. Medians were 16,354.57, 16,396.13 and 16,298.59 iterations per second. The new four-configured-vCPU/disabled throughput ratio was 0.9941× [0.9885, 1.0058], and all CRCs passed. [CoreMark pairs](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-coremark/summary.json)

Separate low-instrumentation runs built from the combined source measured 18.846 billion guest instructions in 6.875 native CPU-seconds at one vCPU and 18.862 billion in 8.000 CPU-seconds at four. Native CPU per retired instruction was 0.365 and 0.424 nanoseconds, a 16.3% difference. The preceding `f1d5658b` diagnosis measured 15.7%. The combined four-vCPU profile had 10,228 fully selected no-request rounds and 0.631 vCPU-seconds of early acknowledgement capacity, or 8.23% of that category, compared with 1.945 vCPU-seconds and 20.78% in the baseline profile. [Native CPU scopes](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-profile-v4/native-engine-summary.json) · [Round data](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-profile-v4/round-work-summary.json)

The combined profile saw 4,175 explicit stops. Time to the last peer acknowledgement summed to 27.966 ms, 1.17% of the 2.394-second work window. Stop p50/p95/p99/p99.9 were 3.250/21.792/54.625/117.167 microseconds. The baseline's separate sample had 19.061 ms of summed drain and a 44.417-microsecond p99. These single observations track a larger stop tail alongside substantially less idle capacity after completed budgets. [Baseline rounds](../artifacts/aarch64-node-shared-mm/timer-fix/release-profile-v4/round-work-summary.json) · [Combined rounds](../artifacts/aarch64-node-shared-mm/next-f1d5658b/release-profile-v4/round-work-summary.json)

## Windows foreground TTY wake

The guest ran with four configured AArch64 vCPUs in interpreter mode. Its
foreground process blocked in a canonical terminal read while a separate
process group ran four busy pthreads. Each request checked the exact input and
one acknowledgment. The busy runs confirmed background progress for all 480
measured requests across both builds. The first candidate polled every 1,024
instructions in both shared and solo ARM slices.

| Rotated pair, 80 requests per build | Old median | Urgent checkpoint median | Old p95 | Urgent checkpoint p95 |
| --- | ---: | ---: | ---: | ---: |
| 1 | 343.60 µs | 200.90 µs | 797.3 µs | 731.9 µs |
| 2 | 296.80 µs | 190.95 µs | 819.4 µs | 521.9 µs |
| 3 | 357.75 µs | 156.95 µs | 671.1 µs | 556.2 µs |

Busy-reader medians dropped 35.7–56.1%. The measured interval includes both host
pipes, guest wake, and guest output. The run maxima remained between 4.49 and
6.34 ms. The background progress counters cover the entire request window,
including the pause before host input. [Busy samples](../artifacts/aarch64-node-shared-mm/urgent-ingress/windows-tty-busy/summary.json) · [Fixture and reproduction](../tests/aarch64/README.md#foreground-terminal-wake-latency)

The final release polls every 1,024 instructions in a shared round and every
16,384 instructions in a solo ARM slice. Two fresh, oppositely ordered busy
pairs against the same old release had medians of 354.50→283.75 µs (−20.0%)
and 907.75→480.10 µs (−47.1%). P95 moved 570.0→788.6 µs and
1,455.3→805.0 µs. The median improvement held with substantial host run-to-run
variation. [Final busy samples](../artifacts/aarch64-node-shared-mm/urgent-ingress/windows-tty-final-busy/summary.json)

Removing the workers kept the vCPU setting, two host pipes, and guest terminal
stack unchanged. Two initial 28-request pairs had medians of 536→608 µs and
457→657 µs. In five larger 96-request pairs, the median paired difference was
+18.5 µs (+5.0%) and the per-pair range was −9.0 to +110.9 µs (−2.4% to
+31.8%). P95 moved in both directions. In two 64-request pairs that used the
same old package on both sides, median differences were −34.7 and +19.1 µs,
with p95 differences of +57.5% and +33.2%. The idle results suggest a possible
latency increase, with substantial host and fixture variability and no
isolated scheduler measurement. The two final-release idle pairs had medians
of 440.65→427.20 µs and 409.65→422.85 µs (−3.1% and +3.2%), with p95
changing in opposite directions. The initial idle increase did not reproduce
consistently. [Idle samples](../artifacts/aarch64-node-shared-mm/urgent-ingress/windows-tty-idle/summary.json) · [Larger idle repeat](../artifacts/aarch64-node-shared-mm/urgent-ingress/windows-tty-idle-repeat/summary.json) · [Same-package control](../artifacts/aarch64-node-shared-mm/urgent-ingress/windows-tty-idle-aa/summary.json) · [Final idle samples](../artifacts/aarch64-node-shared-mm/urgent-ingress/windows-tty-final-idle/summary.json)

The managed dual-guest focused suite passed 80/80. A deterministic test
published urgent work from an external thread during a worker's synchronous
AArch64 `clock_gettime`. The owner handled the work after the SVC completed.
The guest checked a sentinel that an SVC replay would have overwritten. Both
AArch64-only and mixed i386-owner rounds passed. An external default
`SIGSTOP`→`SIGCONT` test observed the stopped guest before posting a
task-directed or process-directed continue, then verified guest exit.
[Focused test results](../artifacts/aarch64-node-shared-mm/urgent-ingress/urgent-final-sigcont.trx) · [Managed fixture](../Fiberish.Tests/Core/KernelSchedulerUrgentIngressTests.cs)

The stop-and-continue fixture covers default dispositions. The existing
`FiberTask` job-control path resumes the process when it consumes the default
`SIGCONT` action. Its mask checks, ignored dispositions and custom handlers
can bypass that step. [Job-control delivery](../Fiberish.Core/Core/FiberTask.cs)

## macOS external signal and foreground wake latency

The external signal probe uses the AArch64 interpreter on Apple M5 Max, with four configured vCPUs. One case has only the target task runnable. The other adds three peer threads in the same guest process. A dedicated host producer waits for a guest progress marker from each task, timestamps before `SignalTaskFromAnyThread`, and observes the delivered signal number with an acquire read. The signal handler publishes that number in its first instruction, `stlr w0, [x20]`, before any guest syscall or pipe exchange. The endpoint includes the host call and marker visibility. The progress markers establish that the peers ran in the sample's phase, before the host call. The signal mask control verifies pending state while blocked, continued guest progress, and delivery after `rt_sigprocmask` unblocks the signal. [Signal fixture and reproduction](../tests/aarch64/urgent-signal/README.md)

The initial solo implementation reused the 1,024-instruction shared dispatch checkpoint. In the valid 200,000-iteration LLVM exact CoreMark spot, solo throughput fell from 16,200 iterations per second with SMP compiled out to 14,394 with four configured vCPUs and one runnable task. Increasing the solo checkpoint to 16,384 restored throughput in the subsequent checks. This is a nominal guest instruction interval at safe dispatch boundaries. A syscall that completes can observe urgent work sooner. The shared path retains its 1,024-instruction stop checkpoint and 4,096-instruction outer checkpoint. [Cadence experiment](../artifacts/aarch64-node-shared-mm/urgent-ingress/solo-cadence.log)

Three order-rotated interpreter pairs retained 555 samples per build and runnable count after excluding 15 warmups per process. The baseline is the preceding `f7010c74` runtime snapshot. The final native dylib SHA-256 begins `af0b905f3e6b`, and the cumulative runtime and test delta from `4847b014` begins `9dd15f037cc5`. Values are microseconds from the host call to its observation of the handler marker. [Raw run summary](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-signals-summary.json)

| Runnable guest tasks | Baseline p50 / p95 / p99 | Final p50 / p95 / p99 | Per-run p99 range, baseline → final |
| --- | ---: | ---: | ---: |
| 1 | 3,876.79 / 4,003.83 / 4,064.42 | 6.96 / 10.17 / 11.58 | 4,064–4,148 → 10.50–12.96 |
| 4 | 114.29 / 131.17 / 139.67 | 6.92 / 7.83 / 8.67 | 135.25–205.04 → 8.67–9.38 |

One separate LLVM exact pair used two JIT workers and hot threshold 32. Its 185 retained samples per build and runnable count gave p50/p95/p99 of 2,735.58/3,549.21/3,847.33 → 6.67/9.46/10.04 microseconds with one runnable task. Four runnable tasks gave 126.13/159.63/367.29 → 20.21/41.67/53.96 microseconds. All signal-mask controls and guest exit statuses passed. [Exact samples](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-exact-signals-summary.json)

The final 200,000-iteration exact CoreMark control ran a sole guest task in every process. Three rotated measured sets after warmup gave medians of 16,287.97 iterations per second for the preceding four-configured-vCPU build, 16,441.96 with SMP compiled out, 16,105.65 with SMP on and one configured vCPU, and 16,303.90 with SMP on and four. Paired final throughput relative to SMP compiled out was 0.980× [0.976, 1.004] with one configured vCPU and 0.997× [0.984, 1.001] with four. All CRCs and CoreMark duration checks passed. [CoreMark pairs](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-coremark/summary.json)

The same final package ran the four-worker, 64 MiB Node fixture in LLVM exact with the finite start gate and no benchmark-generated urgent ingress. Three rotated baseline/final pairs at each vCPU count passed all checksums. The four-vCPU work window was slower in all three pairs, while the four-vCPU CLI results ranged from parity to 1.9% slower. The final package's paired one-to-four-vCPU speedup was 2.825× [2.748, 2.835] for the work window and 2.333× [2.323, 2.368] for the CLI. [Node pairs](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-node/summary.json)

| Node metric | Baseline / final, 1 vCPU | Paired baseline/final | Baseline / final, 4 vCPUs | Paired baseline/final |
| --- | ---: | ---: | ---: | ---: |
| Work wall | 6.926 / 7.026 s | 0.995× [0.974, 0.998] | 2.425 / 2.478 s | 0.962× [0.948, 0.985] |
| CLI wall | 9.010 / 9.025 s | 0.999× [0.976, 1.008] | 3.812 / 3.867 s | 0.986× [0.982, 1.000] |

The mode checks built and ran the Make/GCC fixture in the interpreter, LLVM exact, and LLVM region modes, each with `make-check=171`. The same runs confirmed both V8 TurboFan worker completions and `node-check=2755658240,2063620608`. The exact and region logs also show that Podish executed native generated code inside a parallel vCPU slice. [Interpreter](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-acceptance-off.log) · [Exact](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-acceptance-exact.log) · [Region](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-acceptance-region.log)

One additional exact-mode pair used the full zlib 1.3.1 fixture with GCC 13.5.0, `-O3`, a fresh guest build tree per job count, and the same final four-vCPU executable. `make -j1` took 23.094 seconds and `make -j4` took 9.340 seconds, or 2.473× in Make. CLI elapsed was 29.519 and 15.994 seconds, or 1.846×. Both self-tests passed and both `libz.a` artifacts matched SHA-256 `5667f830a5b2c3827ee0393f736a8dac4f93ca22ba00a4f2782fe964d18f118d`. The spot ran `smp-make-benchmark.py` with `--workload zlib --jit-mode exact --warmups 0 --repetitions 1 --control-repetitions 0`. [zlib pair](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-zlib.log)

The final macOS exact foreground TTY check had four busy background workers and a foreground reader made runnable by host input. Three rotated sets contributed 240 requests per build. Pooled p50/p95/p99 changed from 110.58/291.54/2,633.54 to 78.58/246.04/3,081.17 microseconds. Individual pairs reduced p50 by 20–36% and all reduced p95. The pooled p99 rose. This endpoint includes host input transport, the guest read and acknowledgement, and host stdout observation. All input, foreground-group and worker-progress checks passed. [Mac TTY samples](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-tty/summary.json) · [Fixture and reproduction](../tests/aarch64/README.md#foreground-terminal-wake-latency)

On macOS the native CTests passed 10/10 in AArch64-only SMP, 10/10 in dual-architecture SMP, and 7/7 with SMP compiled out. The targeted managed checks passed 73/73, 76/76, and 46/46 respectively, covering scheduler wake and signal ordering, mixed i386/AArch64 execution, resident pages, and timers. [Native dual logs](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-build-dual.log) · [Managed dual logs](../artifacts/aarch64-node-shared-mm/urgent-ingress/production-managed-dual.log)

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
