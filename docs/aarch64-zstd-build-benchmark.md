# AArch64 Make/GCC scaling with Zstandard

This benchmark builds the upstream Zstandard 1.5.7 static library with GNU Make and GCC. The normal `libzstd.a` target compiles 33 independent C translation units and one assembly object. Both arms of the comparison keep the upstream module and legacy-format defaults and use the default `-O3` optimization level. [Zstandard v1.5.7 release](https://github.com/facebook/zstd/releases/tag/v1.5.7)

## Workload and measurement

- Source archive `zstd-1.5.7.tar.gz` has SHA-256 `eb33e51f49a15e023950cd7825ca74a4a2b43db8354825ac24fc1b7ee09e6fa3`. [Upstream release archive](https://github.com/facebook/zstd/releases/download/v1.5.7/zstd-1.5.7.tar.gz)
- Both environments use the same `linux/arm64` `gcc:13-bookworm` manifest `sha256:4b7dec7edbee1a8fa73502fb4fa17634d1a71d2afd0ec3ccaae1372b9d2d28c3`, GCC 13.5.0 at `/usr/local/bin/aarch64-linux-gnu-gcc`, Make 4.3, and the binutils 2.40 archiver at `/usr/bin/ar`.
- Each invocation starts in a fresh container. It verifies the source digest and extracts to `/tmp/podish-zstd-benchmark/zstd-1.5.7` before timing. The timed region covers Make through archive creation. The jobs arguments are `-j1` and `-j4`. Every run checks the archive SHA-256 and links and executes a 256 KiB compression/decompression round trip with the resulting static library.
- The Bash timing output gives Make wall, guest user CPU and guest system CPU. Podish reports guest CPU from guest accounting. The host wrapper separately measures whole-CLI elapsed and child-process CPU, including LLVM workers. A separate compiler-overlap run timestamps C compiler commands bracketing execution of each real compiler command and checks the peak number of commands in flight. Those samples are excluded from the timed rotations.

The original Podish runs use the frozen AArch64 Release build on the M5 Max with .NET 11 and LLVM 21.1.8. Both job counts use the same binary, four configured vCPUs and LLVM exact without tracing. Host CPU is measured for the whole CLI process, including LLVM workers. [Frozen build provenance](aarch64-smp-quiescence.md#mac-final-decoded-staging-validation)

## Results

On the Apple M5 Max, the [integrated Podish build](#integrated-release-validation) completes Make in **221.257 s with one job and 97.651 s with four**, a paired speedup of **2.266×**. The frozen Podish engine laid out below reached 1.520×. The same pinned build in the native ARM64 Linux VM reached 3.087×.

| Frozen Podish LLVM exact, four vCPUs, three measured pairs | `-j1` median | `-j4` median | Paired speedup and range |
| --- | ---: | ---: | ---: |
| Make wall | 221.509 s | 145.676 s | **1.520×** (1.514–1.523×) |
| Whole CLI wall | 222.665 s | 146.877 s | 1.516× (1.510–1.519×) |
| Guest user CPU | 221.063 s | 356.560 s | — |
| Guest system CPU | 0.000 s | 0.000 s | — |
| Guest CPU divided by Make wall | 0.998 | 2.449 | — |
| macOS host CPU, whole CLI | 334.193 s | 474.715 s | — |

The three timed Make pairs were 221.509/146.270 s, 221.912/145.676 s and 221.284/145.571 s. The `-j4` runs used about 42% more host CPU across the whole CLI while returning sooner. Guest CPU is Bash's user and system time from the guest scheduler. The macOS process CPU includes the AArch64 and LLVM compilation workers. Per-lock attribution requires separate measurements.

### Compiler overlap

The separate Podish `-j4` run recorded all 33 C compiler invocations. From the first start to the last completion, the compiler interval was 145.837 s. Four commands were in flight for **119.711 s**, or **82.1%** of that interval. At least two were in flight for **128.355 s**, or **88.0%**.

| Compiler commands in flight | Interval time |
| ---: | ---: |
| 1 | 17.482 s |
| 2 | 0.327 s |
| 3 | 8.317 s |
| 4 | 119.711 s |

The command intervals include time waiting in each process. The trace run's reported guest CPU per second of Make wall was 2.440. Timed-run guest CPU ratios and whole-process host CPU are reported separately above.

### Native Linux comparison

The native runs used an AArch64 OrbStack Linux VM on the same Apple M5 Max as the Podish runs. Docker restricted the container to VM CPUs 0–3 and reported four available CPUs with no lower cgroup CPU quota. The VM ran Linux 6.17.8. The Podish configuration presents four guest vCPUs and allows host scheduling of the CLI and its LLVM background workers. These are comparisons of Make scaling within each environment, with their separate launch costs shown.

| Native Linux, three measured pairs | `-j1` median | `-j4` median | Paired speedup and range |
| --- | ---: | ---: | ---: |
| Make wall | 12.834 s | 4.157 s | **3.087×** (3.071–3.094×) |
| Container command wall | 13.021 s | 4.343 s | 2.998× (2.983–3.004×) |
| Guest user CPU | 12.670 s | 13.522 s | — |
| Guest system CPU | 0.165 s | 0.199 s | — |
| Guest CPU divided by Make wall | 1.000 | 3.298 | — |

All measured samples in both environments built the library with SHA-256 `78119fdb30e98f98f3b04ee7f4f4e83898b0f6887886fc0d382c076894450b41` and returned round-trip verification `262144,60820,4f2b21f9e23c85d1`.

A separate single native pair after the integrated Podish timings ran with the same image, CPU set and checks, following one warmup per job count. Make took 12.855 and 4.157 s, a speedup of 3.092×. The three-pair series above remains the comparison reference. The recheck is in `podish-zstd-integrated/native-oracle-recheck`.

## Scaling investigation

The frozen engine gave each selected AArch64 lane the same maximum instruction count. The owner joined every lane before handling any deferred service or selecting the next round. A ready compiler can therefore wait for other lanes even when no stop was requested. The direct trace records each lane's dispatch, entry, acknowledgement and owner join, with a separate timestamp for the first explicit stop request. Each diagnostic below is a complete build with the same output checks as the timed runs.

| Make-window measurement | Frozen `-j1` | Frozen `-j4` | Half-budget continuation `-j4` |
| --- | ---: | ---: | ---: |
| Instrumented Make wall | 222.672 s | 149.450 s | 126.458 s |
| Time covered by parallel rounds | 0.047 s | 130.585 s | 104.477 s |
| Explicit stop request to final peer acknowledgement | 0.024 s | 0.785 s | 0.787 s |
| Last acknowledgement to first deferred service | 0.003 s | 0.143 s | 0.137 s |
| Four-lane rounds without a stop | 0 | 164,614 | 127,226 |
| Wall covered by those four-lane rounds | 0 s | 117.805 s | 92.998 s |
| Capacity after a lane acknowledges and before the last peer acknowledges, in those rounds | 0 vCPU·s | **147.630 vCPU·s** | **59.798 vCPU·s** |

In the frozen `-j4` trace, the 147.630 vCPU·s represented 31.3% of four-lane capacity in full rounds without a stop and 24.7% of four-lane capacity across Make. The corresponding shares with continuation were 16.1% and 11.8%. Time from the last acknowledgement to owner join in those rounds dropped from 3.910 to 1.659 vCPU·s. The lane capacity figures sum idle intervals across lanes. They measure potential scheduling capacity. The explicit stop figures sum wall intervals once per round. The frozen request-to-peer-acknowledgement total accounted for 0.53% of Make wall.

The frozen run also captured three five-second macOS stack samples beginning 10, 45 and 100 seconds into Make. The four guest lane threads in `-j4` spent 30.4%, 28.6% and 30.3% of those stack observations parked. The two LLVM workers were parked in 37.3%, 38.7% and 86.5% of observations for `-j4`, compared with 62.8%, 66.7% and 90.6% for `-j1`. Sampled states describe the call stacks at those times. Host CPU is measured separately.

### Bounded continuation

The continuation lets a lane that finishes its nominal budget advance while other initially selected lanes are still finishing theirs. It applies to eligible full AArch64 rounds with no pending scheduler work. It keeps the existing stop checks and owner join. In the half-budget profile, 391,914 lanes entered continuation and retired another 37.635 billion guest instructions. 221,271 ended at their 125,000-instruction additional budget, 164,249 ended when the other initial lanes finished, and 6,394 stopped for service.

An uninstrumented prototype and an independent production-code replay compiled the whole library in **124.150 s** and **124.371 s** respectively, with the pinned archive and round trip. The frozen timed median was 145.676 s. The production-code replay used 462.373 host CPU seconds and reported 357.246 guest user CPU seconds, compared with the earlier frozen medians of 474.715 and 356.560 seconds. Mac native CTests and Make and asynchronous Node acceptance passed in interpreter, LLVM exact and LLVM region on that continuation build.

The half-budget cap was reached by 56.5% of continuing lanes in its diagnostic. Two opposite-order full-build comparisons then held the managed package fixed and changed the native continuation cap from 125,000 to 250,000 instructions. Half/full Make times were 124.371/116.153 s and 124.480/117.970 s. The full cap shortened Make by 5.2–6.6% in those pairs. Every build produced the matching archive and round trip, and both native builds passed their test suites.

The full-cap diagnostic completed Make in 118.541 s. Full rounds without a stop had 29.354 vCPU·s of early-acknowledgement capacity, or 8.7% of their four-lane capacity and 6.2% of the whole Make window's four-lane capacity. Of 351,944 continuing lanes, 106,429 hit the full cap, 236,636 finished when the last initial lane completed, and 8,879 stopped for service.

| Request to last peer acknowledgement in the Make window | Frozen | Half cap | Full cap |
| --- | ---: | ---: | ---: |
| First requests | 79,416 | 79,731 | 79,242 |
| Accumulated wall | 0.785 s | 0.787 s | 0.813 s |
| p95 | 33.375 µs | 33.167 µs | 34.208 µs |
| p99 | 78.625 µs | 75.458 µs | 78.375 µs |
| p99.9 | 220.667 µs | 200.000 µs | 197.542 µs |

Separately grouping each trace into 10-second windows with at least 1,000 requests gave 12, 11 and 9 windows respectively. Window p95 medians were 29.44, 28.71 and 30.75 µs. Window p99 medians were 73.88, 68.92 and 61.04 µs. These windows are subdivisions of each diagnostic run.

### JIT and per-lane cache screening

A separate four-object screening Make target used the upstream `-O3` recipes for `zstd_double_fast.c`, `zstd_fast.c`, `zstd_decompress.c` and `huf_compress.c`. The hash of the ordered object-checksum list was `e9da67972c4c50332446d2c06d25bac1202e28d01d1950bb18ad174c47c58ca8` across these variants. A scratch change that reused one stable cache lane for exclusive address spaces measured 31.786 s versus a 31.419 s frozen run. This one comparison did not establish a gain.

The matched JIT counter runs on the four objects used the frozen engine with counters at compiler and publication events. LLVM worker CPU tracks the compilation-pool threads. Host CPU covers the whole process.

| Four-object diagnostic | `-j1` | `-j4` |
| --- | ---: | ---: |
| Make wall | 45.376 s | 31.527 s |
| Whole host CPU | 85.308 s | 102.075 s |
| LLVM worker CPU | 38.341 s | 31.817 s |
| Host CPU outside LLVM workers | 46.967 s | 70.257 s |
| Global compiled cache hits | 9,927 | 19,043 |
| Compile misses, Solo / Shared | 7,650 / 31 | 476 / 5,432 |
| Waits on an already compiling recipe | 3 | 17 |
| Sum of those waits across workers | 5.1 ms | 61.5 ms |
| Global epoch resets with a live MMU | 0 | 0 |
| Local decoded-cache budget resets | 0 | 31 |

The global code cache reused 76% of the `-j4` compilation lookups. Every attempted publication in those samples installed its exact block. The parallel case submitted more jobs and spent less CPU in LLVM workers. The increase in CPU cost was in the rest of the runtime.

A second diagnostic reports host thread CPU inside `RunArmEngineImpl` and the native retired-instruction count. It tags the four `cc1` processes by input and includes inline and synchronous callback time in each engine interval. The total retired count differed by 0.0027% between the two runs, and the four object outputs matched. Both ran on the frozen engine.

| Four-object attribution | `-j1` | `-j4` |
| --- | ---: | ---: |
| Total retired guest instructions | 37.4274 billion | 37.4264 billion |
| Native engine host CPU | 45.580 s | 66.949 s |
| LLVM worker CPU | 38.368 s | 31.931 s |
| Host CPU outside both measured intervals | 1.424 s | 3.462 s |
| Recipes materialized in both Solo and Shared modes | 14 | 365 |

| GCC translation unit | `-j1` engine ns per retired instruction | `-j4` engine ns per retired instruction |
| --- | ---: | ---: |
| `zstd_double_fast.c` | 1.214 | 1.642 |
| `zstd_fast.c` | 1.098 | 1.691 |
| `zstd_decompress.c` | 1.393 | 2.184 |
| `huf_compress.c` | 1.323 | 2.100 |

About 91% of the additional CPU outside LLVM workers fell inside the native engine interval. The interval includes decoding, interpreter handlers, generated code, native cooperative checks and synchronous callbacks. Individual memory-operation cost and host core residency require more specific measurements.

The smaller controls below ran on the same frozen native library. Each case ran at least 36 million checked guest instructions per thread with warmed code, and the table shows median host thread CPU ns per retired instruction across five rotated comparisons. Solo runs use independent native engines and backings with normal serial dispatch. Cooperative runs keep the same independent backings and use four cooperative engines.

| Synthetic kernel | One solo thread | Four solo threads | Four cooperative threads |
| --- | ---: | ---: | ---: |
| Exact, ALU loop | 0.435 | 0.457 | 0.572 |
| Exact, aligned load/store loop | 0.632 | 0.601 | 0.411 |
| Interpreter, ALU loop | 0.305 | 0.302 | 0.340 |
| Interpreter, aligned load/store loop | 0.570 | 0.664 | 0.682 |

The cost change with concurrency and cooperative dispatch depends on the kernel and mode. These loops expose no uniform slowdown of the size measured inside the real GCC invocations. They use a single hot block and private data backing per thread. The source and timings are in the `zstd-native-micro` development artifacts.

### Local decoded cache pressure

On the separate four-object screen, one run raised the LLVM hot threshold from 64 to 256 and measured 31.212 s. One switched the LLVM pipeline to `O1` and measured 31.913 s. The frozen run measured 31.419 s. Those two controls did not establish a worthwhile gain.

A scratch nonblocking lookup and immediate publication of already-compiled Shared exact blocks measured 31.190 s and 101.236 host CPU seconds in one run. The frozen screen measured 31.419 s and 101.284 host CPU seconds. That change stayed in the scratch build.

Changing only the experimental per-address-space decoded cache option from 64 MiB to 256 MiB gave 31.419 to 28.529 s in the first four-object screen. In a same-binary attribution run, with the extra counters active in both cases, it gave 31.632 to 28.482 s. Local budget resets dropped from 31 to zero. LLVM worker jobs fell to 13,089 and worker CPU from 31.931 to 28.810 seconds. Whole host CPU fell from 102.342 to 93.694 seconds. Every object hash matched.

The same override on the full-cap production-code build gave one complete Zstandard run at **100.492 s**, against the two default-budget full-cap runs of 116.153 and 117.970 s. Guest user CPU was 312.689 s and macOS host CPU was 418.342 s. That run measures the performance opportunity from retaining decoded blocks and published entries. The option changes the configured limit for every address space and is an experimental control.

### Bounded per-address-space cache lease

The cache lease keeps the original 64 MiB default. The owner proves that exactly one selected guest engine can use the address space, then lets it use cache slot zero and borrow space up to the configured parallel budget minus bytes still retained in other slots. The owner restores a divided budget and releases oversized slots before a shared or mixed round starts. The normal serial cache stays separate. This preserves the existing per-address-space limit for the parallel caches and ties reuse to the address space even if its task moves to another physical vCPU. A native fixture checks quota restoration and executable remapping with exact and region JIT enabled.

The Mac experiment held the full 250,000-instruction continuation cap, image, executable, options and workload fixed. A scratch environment switch selected the stock per-lane split or the lease. The uninstrumented four-object pair ran split first and measured 27.999 to 25.590 s. The full-library pair ran in the reverse order and measured **115.600 to 97.841 s** for Make and 116.801 to 99.031 s for the complete CLI. Guest user CPU fell from 353.234 to 306.446 s and summed macOS host CPU from 452.450 to 413.401 s. Both archives passed the hash and round-trip checks. The full-library comparison is one pair.

| Separate four-object probe with the same exact binary | Split budget | Cache lease |
| --- | ---: | ---: |
| Make wall | 28.152 s | 25.474 s |
| Summed host CPU | 98.258 s | 89.557 s |
| Local decoded-cache budget resets | 32 | 0 |
| Compiler worker jobs | 20,397 | 9,244 |
| Global compiled cache hits | 15,151 | 4,501 |
| Compile misses | 5,246 | 4,743 |
| LLVM worker CPU | 28.422 s | 25.811 s |
| Summed worker waits on an already compiling recipe | 27.7 ms | 24.3 ms |
| Selected cache-slot changes on the same engine | 210 | 0 |
| Native host CPU in the four tagged GCC inputs | 65.429 s | 59.519 s |
| Retired guest instructions in those four inputs | 36.5086 billion | 36.5106 billion |

Native engine CPU fell across all four tagged inputs. `zstd_double_fast.c` went from 1.654 to 1.523 ns/retired instruction, `zstd_fast.c` from 1.691 to 1.542, `zstd_decompress.c` from 2.166 to 1.914, and `huf_compress.c` from 2.084 to 1.888. The lease reduced local cache flushes and repeated publication requests. Waiting for another LLVM job remained below 28 ms across both compiler workers in each run. The same-binary probes include instrumentation and are separate from the release timings above.

### Shared baked handlers

The full-table experimental SharedFast build was tested with an environment-only switch in a single native package for each mode. On the four-object Mac exact screen it measured 31.987 s with the switch off and 31.720 s with it on, with host CPU 103.373 to 100.624 s. The equivalent interpreter screen measured 34.846 to 33.617 s and 77.391 to 72.667 host CPU seconds. Each is a single pair. The enlarged native text was 3,438,204 bytes under a preset that reports a 3,145,728-byte budget, and the separate original exact screen measured 31.419 s. The full-table shape stayed in the scratch build.

The smaller interpreter-only follow-up used 512 top memory words, 256 partial encodings, 256 pairs and 128 fused sequences. It measured 34.944 to 33.620 s and 77.334 to 73.061 host CPU seconds in one Mac pair with the same four object hashes. Two Windows pairs on overlapping GCC invocations gave a paired wall speedup of 1.082× (1.073–1.090×). The bounded table initially shipped for cooperative interpretation. A later Node comparison also enabled it for LLVM region mode. [Region-mode follow-up](../benchmark/optimization/results/20261201-a64-native-profiles/node/README.md)

## Integrated release validation

The integrated build uses the 250,000-instruction continuation cap, the cache lease with its original aggregate budget, and the bounded interpreter table. Its source archive SHA-256 is `a8a4561e53c264c9f4cda99b536367153f2e5e0843d2eb91d421394d27185285`. It includes all Git-tracked and nonignored new source and tests from the working tree at freeze. Mac Release builds used the same macOS 27.2.1, .NET 11, Clang/LLVM 21.1.8 and preset `3m` as the frozen runs. Scratch instrumentation and comparison switches were absent.

A first qualification snapshot exposed an intermittent pre-existing Loader fixture failure when its PID 1 exited before its forked child. The failure renderer attempted to read the disposed CPU's PC while formatting the failed assertion. The integrated archive includes the fixed fixture, which waits for the child after the concurrent fault checks, and a regression for formatting a disposed engine. The Mac run rebuilt every managed package and verified the reused native binaries byte-for-byte against the CTest-tested builds. The native sources and native test sources were identical in the two snapshots. The timed rotations started with fresh warmups.

Mac native CTest passed 10/10 in both the AArch64 and AArch64+i386 SMP builds and 7/7 with SMP compiled out. The dual build passed 227/227 focused managed tests covering mixed architecture, memory, file transfer and syscall paths. The corrected fork and shared-address-space fault fixture passed all four cases in each of 24 separate processes. The four-vCPU [acceptance harness](../tests/aarch64/smp-acceptance.py) passed real Make/GCC and asynchronous Node in interpreter, LLVM exact and LLVM region. All modes produced `make-check=171` and `node-check=2755658240,2063620608` and completed V8 TurboFan optimization on both workers. Exact and region additionally reported execution of asynchronously compiled Podish LLVM code during a parallel slice in both workloads.

The sole-runnable Mac control ran 200,000 CoreMark iterations in exact mode with two LLVM worker threads and a hot threshold of 64. Across three alternating measured pairs after one warmup per build, the SMP-disabled package measured a median of **16,381.36 iterations/s** and the SMP-enabled package with four configured vCPUs measured **16,370.63 iterations/s** (−0.07%). Paired enabled/disabled throughput ranged from 0.9914× to 1.0014×. Every run validated the CoreMark result.

The final Zstandard timings use LLVM exact and four configured vCPUs for both job counts. They exclude one warmup for each job count and alternate order across three measured pairs. Make times in seconds for the pairs were 221.592/97.753, 221.257/97.651 and 220.314/97.337. All eight builds compiled 33 C translation units and passed the archive SHA-256 and the compression/decompression round trip.

| Integrated Podish, three measured pairs | `-j1` median | `-j4` median | Paired speedup and range |
| --- | ---: | ---: | ---: |
| Make wall | 221.257 s | **97.651 s** | **2.266×** (2.263–2.267×) |
| Whole CLI wall | 222.426 s | 98.841 s | 2.250× (2.248–2.252×) |
| Guest user CPU | 220.805 s | 306.278 s | — |
| Guest system CPU | 0.000 s | 0.000 s | — |
| Guest CPU divided by Make wall | 0.998 | 3.136 | — |
| macOS host CPU, whole CLI | 334.633 s | 413.211 s | — |

Compared with the frozen engine, the integrated build shortened median `-j4` Make time by **33.0%**, from 145.676 to 97.651 s. The median `-j1` time fell by 0.11%, from 221.509 to 221.257 s. Measured `-j4` host CPU fell by 13.0%. The parallel speedup remains below the native VM's 3.087× on the pinned workload.

### Final round trace

A separate final-source probe built and checked the complete library in 97.692 s. It distinguishes the physical vCPU that requested a stop from its address-space cache slot. This build also has the JIT and engine counters enabled. The samples are separate from the release timings and the continuation-only trace above.

In 118,090 full four-lane rounds without a stop, an early finisher's acknowledgement to the last peer acknowledgement summed to **18.242 vCPU·s**. That was 6.44% of the four-lane capacity of those rounds and 4.67% of four-lane capacity over the full build. The corresponding early-finisher capacity was 147.630 vCPU·s in the frozen trace and 29.354 vCPU·s in the full-cap continuation-only trace.

Across 79,236 first stop requests, request-to-last-peer wall time summed to **0.571 s**, or 0.58% of Make. Time from the last acknowledgement to the first deferred service summed to 0.112 s. Per-request p50, p95, p99 and p99.9 were 3.458, 24.542, 39.500 and 97.542 µs. The p95 and p99 medians across eight 10-second windows with at least 1,000 requests were 23.646 and 31.167 µs. These distributions describe one instrumented run.

### Residual engine CPU cost

A separate same-binary probe compiled the same four tagged GCC inputs from the final source in exact mode. All four object digests matched between job counts. Total retired guest instructions differed by 0.0025%. There were zero decoded-cache budget resets in both runs.

| Integrated four-object probe | `-j1` | `-j4` |
| --- | ---: | ---: |
| Make wall | 45.294 s | 25.587 s |
| Retired guest instructions | 37.4256 billion | 37.4265 billion |
| Native engine host CPU | 45.484 s | 61.006 s |
| LLVM worker CPU | 38.314 s | 25.927 s |
| Host CPU outside both measured intervals | 1.503 s | 2.735 s |
| Summed worker waits on an already compiling recipe | 10.6 ms | 34.3 ms |

Native host CPU per retired instruction, in the four inputs ordered as above, was 1.199, 1.104, 1.403 and 1.318 ns with one job, and 1.519, 1.552, 1.935 and 1.857 ns with four. The parallel case still uses 27–41% more CPU per retired instruction inside the native engine, which includes synchronous callbacks. LLVM worker CPU is lower. The earlier frozen four-job probe recorded 66.949 s inside the native engine. These measurements isolate the sampled scope where extra CPU is spent. Individual operations and host core residency are outside the scope of this probe.

## Reproduction

Use the [shared guest fixture](../tests/aarch64/smp-zstd-build.sh) and its [round-trip check](../tests/aarch64/smp-zstd-roundtrip.c). The [Podish runner](../tests/aarch64/smp-zstd-benchmark.py) checks the pinned manifest in the local OCI store and runs the benchmarks with LLVM exact and four configured vCPUs through both job counts. It excludes a warmup for each job count and alternates order across measured pairs.

```sh
python3 tests/aarch64/smp-zstd-benchmark.py \
  --dotnet /path/to/dotnet --cli /path/to/Podish.Cli.dll \
  --store /path/to/oci-store --archive /path/to/zstd-1.5.7.tar.gz \
  --out /path/to/new-results-directory --repetitions 3 --trace
```

In the native Linux VM, put the source archive and the two guest fixture files in the input directory. Resolve the pinned ARM64 manifest before measurement. The measured Mac setup loaded the verified image locally under the config ID shown below. Use one warmup per job count, then alternate `-j1` and `-j4` in fresh containers. The optional second guest argument `trace` records compiler intervals in a separate run.

```sh
docker --context orbstack run --rm --pull=never --platform=linux/arm64 \
  --cpuset-cpus 0-3 --network none --volume "$input:/benchmark:ro" \
  --entrypoint /bin/bash \
  sha256:3e6bc680c1c1e770790b8ff711b7c984bf75fa09ccfb37c252aa7d202800d2a6 \
  /benchmark/smp-zstd-build.sh "$jobs"
```

The native runner, raw run logs and verified image metadata are available in the development checkout under `artifacts/aarch64-smp-cold-read/native-zstd-oracle`. The frozen Podish timed runs, separate trace and parsed compiler intervals are in `artifacts/aarch64-smp-cold-read/podish-zstd-final`. The integrated package fingerprints, acceptance logs and clean timings are in `artifacts/aarch64-smp-cold-read/podish-zstd-integrated`.

The scaling investigation uses the Mac scratch workspace from the [frozen build](aarch64-smp-quiescence.md#mac-final-decoded-staging-validation). Copy the profiles and controller scripts from `artifacts/aarch64-smp-cold-read` into that workspace and the compact fixture into `store/podish-zstd-input`, together with the pinned source archive and the three tracked benchmark files. Examples from the investigation are shown below.

```sh
python3 podish-zstd-profile.py --cli quiescence-file-decoded-final-probe-cli/Podish.Cli.dll \
  --out zstd-smp-profile-baseline --jobs 4 1 --sample --trace-stop --stats
python3 podish-zstd-round-capacity.py zstd-smp-profile-baseline/*.run.json
python3 podish-zstd-sample-summary.py zstd-smp-profile-baseline/*-sample-*.txt
sh podish-zstd-screen.sh compact
sh podish-zstd-screen.sh jit-probe
sh podish-zstd-screen.sh attribution
sh podish-zstd-screen.sh jit-knobs
sh podish-zstd-cache-lease-screen.sh compact
sh podish-zstd-cache-lease-screen.sh full
sh podish-zstd-cache-lease-screen.sh probe
sh podish-zstd-bounded-screen.sh
```

The shell experiment scripts expect fresh output directories. The raw continuation, JIT capacity, cache lease and bounded handler comparisons are in `zstd-scaling-investigation`, the round traces in `zstd-smp-profile-baseline`, `zstd-continuation-trace` and `zstd-cap-full-trace`, and the compiler-tagged CPU samples in `zstd-attribution-exact`, alongside those development scripts.

The final source archive and `podish-zstd-official.sh` in the same development artifact directory reproduce the integrated run. The shell script builds the AArch64, dual-architecture and SMP-disabled Release packages. It runs the native suites, managed mixed-architecture and memory regressions, worker acceptance, single-runnable CoreMark control and the uninstrumented Zstandard pairs. Copy the archive as `quiescence-zstd-tuning-release.tar.gz` into the Mac work directory before running the five stages. Without a pre-existing byte-identical native package, the script does a clean native build and runs its native tests.

```sh
export PODISH_RELEASE_NAME=zstd-tuning-release PODISH_RELEASE_LOG_PREFIX=zstd-release
for stage in build acceptance dual solo timing; do
  sh podish-zstd-official.sh "$stage" || exit $?
done
```

Run the diagnostics after the timed rotations. The first command uses the same final archive to build a scratch binary and measure engine CPU on the four-object build. The second emits the full-workload physical-lane round trace and parses it. Copy `podish-quiescence-final-tuning-probe.py` and `podish-zstd-round-capacity.py` along with the other investigation scripts.

```sh
sh podish-zstd-final-diagnostics.sh attribution
sh podish-zstd-final-diagnostics.sh round
```
