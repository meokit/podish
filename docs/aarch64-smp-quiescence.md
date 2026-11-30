# AArch64 vCPU quiescence measurements

An AArch64 fault or deferred syscall can request a round stop so the scheduler owner can service it. Each selected worker must finish its current checkpoint and leave its native execution and worker-syscall scope before owner-side replay. Time spent rendezvousing is synchronization delay even when a peer retires useful guest instructions during that interval.

## What the probe measures

The diagnostic build traces the first successful transition of the native round flag from false to true. Two reads of `mach_absolute_time()` bracket the atomic exchange. The figures use the second read as the start, so request-to-acknowledgement time is a lower bound within the observed bracket. Managed hooks call the same clock directly. On the test Mac one clock tick was 41.67 ns. The native flag winner supplies the cause, while each lane separately records when it deferred a fault or syscall. Deferral can precede the flag transition, for example when a worker prepares an unpublished backing page before returning from a fault callback.

Every selected lane records dispatch, entry after wake, and acknowledgement after its native slice and worker callbacks return. The owner records return from round dispatch, entry into the first actual interrupt service or native fault retry, and the start of every later retry. Request-to-last-peer time excludes the flag winner and is zero when all peers have already acknowledged. A winner that returns after its peers contributes a separate unwind interval. Last-acknowledgement-to-first-service starts after all selected lanes have acknowledged, including the winner. It includes joining, staged-page promotion and any preparation ahead of replay. These three wall intervals are disjoint across rounds. A round can lack a replay, for example when the native exit reports cache pressure.

The part of peer-drain wall with at least one outstanding entered peer is the union of its active lane intervals. That scope can include guest instructions, approved worker callbacks, native teardown, or host preemption. The complementary interval covers selected peers that have yet to enter. Idle capacity from unassigned lane slots is a share of configured lane capacity during parallel rounds. Per-task latency from deferral to its own replay and sums across lanes are separate from the disjoint wall totals.

The whole-CLI denominator includes container setup and shutdown. For zlib the narrower window is bracketed by guest stdout markers around `make libz.a`. Configure and `make test` sit outside it. For Node the narrower window starts before the two JavaScript workers launch and ends when they both exit. The harness timestamps the markers when the host reads them, so those boundaries include output delivery jitter. Guest bash also reports Make's own elapsed time.

The probe and fault/syscall classifiers modify scratch copies only. Release timings use the ordinary production build targets. Profiles preserve the original workload outputs and use separate trace-on/trace-off comparisons to estimate the diagnostic overhead. Added timestamping and buffered output can perturb individual microsecond-scale gaps.

## Baseline

The baseline is the cached-readlink build from the [performance investigation](aarch64-smp-performance.md). The captures use the same M5 Max, macOS 27.2.1, .NET 11, LLVM 21.1.8, GCC image, zlib archive and two-worker Node 16 fixture. Both guest workloads configure four vCPUs. Exact and region each have three trace-on samples paired with trace-off controls from the same diagnostic binary, following excluded warmups. Each interpreter entry is a single trace-on control. Values in the tables are medians across runs. The latency columns are medians of each run's own per-round percentiles.

| Workload and execution mode | Parallel rounds / stop transitions | Peer-drain wall | Last ack to first service wall | Combined share of CLI / guest workload | Peer-drain p50 / p95 / p99 |
| --- | ---: | ---: | ---: | ---: | ---: |
| zlib exact | 134,888 / 130,014 | 1.942 s | 274 ms | 11.48% / 17.15% | 10.50 / 41.79 / 87.71 µs |
| zlib region | 134,996 / 130,201 | 1.932 s | 283 ms | 11.11% / 16.53% | 10.75 / 40.21 / 85.67 µs |
| zlib interpreter | 135,017 / 130,257 | 1.734 s | 248 ms | 10.72% / 16.13% | 9.63 / 35.00 / 78.54 µs |
| Node exact | 6,355 / 5,929 | 78.36 ms | 10.79 ms | 5.63% / 9.01% | 5.04 / 55.29 / 129.33 µs |
| Node region | 6,458 / 6,001 | 80.26 ms | 10.08 ms | 5.70% / 9.04% | 5.21 / 54.75 / 136.38 µs |
| Node interpreter | 6,330 / 5,874 | 71.49 ms | 9.99 ms | 5.33% / 8.50% | 4.50 / 50.75 / 121.33 µs |

For zlib exact the peer-drain wall ranged from 1.923 to 1.951 s. Combined intervals covered 11.36–11.50% of the CLI and 17.06–17.16% of the Make window. For Node exact the corresponding intervals covered 5.49–5.83% of the CLI and 8.73–9.37% of the workers' window. Whole-CLI denominators were 19.30 s for zlib exact, 19.95 s for zlib region, 1.583 s for Node exact and 1.585 s for Node region. In the exact mode profiles the peer was inside an entered slice during about 99.6% of zlib drain and 99% of Node drain. Unassigned capacity during parallel rounds was 3.56% for zlib exact and 46.33% for Node exact. The one-vCPU zlib and Node exact controls produced zero parallel rounds and zero stop transitions. CoreMark with one runnable task and four configured vCPUs likewise recorded zero parallel rounds across 1,820 solo slices.

For zlib exact the triggering task's own deferral-to-replay latency had p50/p95/p99 of 12.42/47.88/94.71 µs, totaling 2.315 s across triggering tasks. The corresponding Node exact values were 7.75/63.83/142.83 µs and 102.2 ms. Across all selected lanes the sum of time spent already safe while waiting for the joins was 5.36 thread-seconds on zlib exact and 142 thread-ms on Node exact. These latter sums overlap across lanes and with peer execution. The requester's separate post-peer unwind contributed a median 86 µs total to zlib exact and 8 µs to Node exact.

For the winning lanes the earlier deferral-to-native-flag interval totaled 68.06 ms on zlib exact and 9.42 ms on Node exact. Its per-round p95 was 1.96 µs and 4.21 µs, respectively. The peer-drain metrics start at the later native flag transition.

The first native transition was attributed by its actual winning lane. For zlib exact, write, instruction-fetch and read faults caused median peer-drain wall of 762, 553 and 305 ms, respectively. The leading syscalls were `openat` at 69 ms, `newfstatat` at 56 ms and `readlinkat` at 37 ms. For Node exact, writes accounted for 52.44 ms, instruction fetches 8.83 ms and `futex` 4.80 ms. These totals attribute time by the cause of the rendezvous. Peer work can still make progress during that time.

A separate exact baseline sampled fault metadata and syscall outcomes. Node had 4,875 restartable writes to absent private anonymous pages, all with a simultaneously selected peer using the same managed address space. There were 50 other anonymous write faults, 758 instruction fetches and 432 reads to file-backed regions with no managed page binding. Counts for denied VMA permissions, TB write protection and anonymous COW were zero in that Node sample. In zlib there were 54,448 restartable writes to absent private anonymous pages and another 1,578 to existing zero bindings, all with independent selected address spaces. File-backed absent bindings accounted for 43,451 instruction fetches and 18,703 reads.

Of 5,181 deferred `openat` replays in the zlib metadata sample, 4,612 used raw flags `0x100` and `AT_FDCWD`. Those returned 3,190 `ENOENT` and 1,422 successes. The 3,192 missing-file results spanned 263 distinct paths, with 1,362 fitting within 63 bytes. Of 2,597 `newfstatat` replays, 1,730 were successful empty-path descriptor queries, including 1,570 regular files in an immutable image layer. The ordinary path replays had 372 successes and 495 missing-file results.

The trace-on to trace-off zlib CLI differences ranged from −0.66% to +0.65% in exact and +0.01% to +0.64% in region. Node ranged from −0.58% to +3.43% in exact and −3.50% to +4.25% in region. The successful native exchange bracket had a p95 of one clock tick in the first exact samples.

## Final paired macOS profiles

The final source handles eligible private anonymous first writes on the worker. A shared address space publishes only new eligible writable, non-executable pages while peers run, and the owner promotes them after all lanes acknowledge. It also handles a private futex value mismatch or a wake with an empty matching queue, and empty-path stats on eligible immutable image-layer descriptors. The measurements compare the complete final build against the captured baseline. Each row uses three rotating paired trace runs after one warmup per build.

| Workload and mode | Parallel rounds before → after | Stop transitions before → after | Peer drain before → after | Last ack to first service before → after | Combined share of CLI / workload before → after |
| --- | ---: | ---: | ---: | ---: | ---: |
| zlib exact | 134,452 → 91,502 | 129,378 → 81,461 | 1.935 → 1.223 s | 276 → 178 ms | 11.48% / 17.18% → 7.24% / 10.79% |
| zlib region | 135,448 → 91,773 | 130,691 → 81,905 | 1.976 → 1.271 s | 281 → 180 ms | 11.28% / 16.86% → 7.20% / 10.67% |
| Node exact | 6,422 → 2,474 | 5,982 → 1,572 | 81.32 → 34.23 ms | 10.99 → 4.86 ms | 5.68% / 9.35% → 2.37% / 3.56% |
| Node region | 6,499 → 2,454 | 6,021 → 1,562 | 79.04 → 34.74 ms | 10.48 → 4.54 ms | 5.45% / 8.77% → 2.41% / 3.58% |

The nonoverlapping intervals totaled 2.212 → 1.396 s for zlib exact and 92.56 → 39.10 ms for Node exact over their respective CLI invocations. Some of this time overlaps useful guest work by peers. The release elapsed comparison below measures the effect on workload completion separately.

Zlib exact's combined share ranged from 11.30% to 11.50% of CLI time before and 7.22% to 7.49% after. The Make-window range went from 16.98–17.34% to 10.74–11.18%. Peer-drain p50/p95/p99 went from 10.50/41.75/86.67 µs to 10.42/42.13/92.13 µs in exact and from 10.92/40.83/86.54 µs to 10.88/43.00/94.04 µs in region. Exact write-fault drain fell from 765 to 96 ms across 54,544 → 5,273 stops. Stops first triggered by `newfstatat` fell from 2,417 to 950, with attributed drain falling from 53.01 to 21.75 ms. Instruction fetches and reads led the remaining drain at 559 and 290 ms. The triggering task's own deferral-to-service total fell from 2.312 to 1.425 s. Summed wait among safe lanes fell from 5.37 to 3.37 thread-seconds.

In zlib exact, 1.926 → 1.216 s of drain had at least one outstanding peer already in its slice. That was 99.56% → 99.44% of all measured peer-drain wall. Pending time with no entered peer fell from 8.57 to 6.86 ms. Unassigned lane capacity during parallel rounds went from 3.44% to 2.96%. Requesters' own deferral-to-service p95 was 48.00 → 47.79 µs, so fewer stops explain most of the drop in cumulative requester latency. These measurements cover slice activity and replay. They cannot identify the Make dependency graph's critical path or distinguish guest retirement from preemption within an entered lane.

The single interpreter observations went from 10.72% to 7.13% of CLI time and 16.13% to 10.62% of the Make window for zlib. Node went from 5.33% to 2.44% of CLI time and 8.50% to 3.58% of the JavaScript worker window.

Node exact's combined CLI share ranged from 5.46% to 5.86% before and 2.16% to 2.48% after. The worker-window range went from 8.84–9.48% to 3.22–3.61%. Region's combined CLI range went from 5.39–5.48% to 2.34–2.53%. Peer-drain p50/p95/p99 grew from 5.08/54.38/132.13 µs to 6.75/97.29/214.63 µs in exact and from 5.17/53.13/132.88 µs to 6.79/92.83/237.92 µs in region. Fewer short write-fault stops left a smaller set of longer remaining stops. In exact, the triggering task's own deferral-to-service total fell from 106.2 to 40.7 ms across its requests, and the summed safe-lane wait fell from 141.0 to 63.2 thread-ms. Stops first requested by futex fell from 114 to 87 in exact and 107 to 91 in region. The drain attributed to those remaining futex stops grew from 3.76 to 5.28 ms in exact and 3.94 to 5.83 ms in region.

The separate final exact metadata run counted 4,820 Node writes handled by workers in a shared address space and 45 deferred writes. The shared-MM eligibility and publish stages took 9,685 local gate acquisitions, including 356 failed immediate tries and 1.52 ms of summed blocking wall. Their summed hold time was 16.17 ms. The worker futex path returned 16 failed wait comparisons and 88 empty wakes. There were 46 deferred private wake calls. The final zlib metadata run counted 54,169 independent-MM writes handled by workers and 1,569 successful worker empty-path stats. The local deferred-write staging gate took 6,215 acquisitions with zero failed immediate tries.

The three trace pairs used the complete feature set before two final reserve-guard changes. The final revision publishes the reserve watermark after successful allocation and checks whether usage is already at or above that watermark. A separate exact trace of the final revision recorded 81,345 zlib stops and 1,554 Node stops. The combined intervals occupied 7.32% of the zlib CLI and 10.86% of Make, and 2.22% of the Node CLI and 3.24% of the worker window.

### Owner housekeeping on stopped and budget rounds

A separate probe on the final revision records mode selection before dispatch and promotion after the actual joins. Each number below is observed wall from one warmed exact run. Native prepare time is part of selection. Marked native commit time is part of the promotion loop. A call from a publisher can find the staged entries already promoted by another publisher of the same address space.

| Whole-CLI scope | Rounds | Fault mode selection | Post-join promotion loop | Native commit calls from publishers / elapsed |
| --- | ---: | ---: | ---: | ---: |
| Node, all | 2,530 | 1.064 ms | 0.903 ms | 1,497 / 0.663 ms |
| Node, no stop flag | 844 | 0.133 ms | 0.294 ms | 807 / 0.214 ms |
| zlib, all | 91,615 | 9.498 ms | 3.638 ms | 0 / 0 ms |
| zlib, no stop flag | 9,950 | 0.775 ms | 0.265 ms | 0 / 0 ms |

Node recorded native commit calls in 500 no-stop rounds. Native preparation occupied 0.480 ms across all Node rounds. Zlib used independent address spaces and had zero native staged prepare or commit calls. Its promotion loop measured the scan and empty checks. The total measured housekeeping was about 0.12% of the Node CLI and 0.07% of the zlib CLI in these runs. For stopped rounds the promotion loop is already inside last acknowledgement to service.

## Final release wall and CPU time

The following Node comparison uses five rotated pairs after one warmup per build. Both release binaries use four vCPUs and leave V8 concurrent recompilation enabled. The timing runs omit V8 and Podish trace flags. Separate traced acceptance verified both workers' TurboFan completion, the matching checksum and generated Podish LLVM code executing in parallel slices.

| Node mode | CLI median before → after | Host CPU median before → after | Paired CLI speedup and range |
| --- | ---: | ---: | ---: |
| LLVM exact | 1.411 → 1.351 s | 3.237 → 3.094 s | 1.044×, 1.002–1.046× |
| LLVM region | 1.404 → 1.404 s | 3.276 → 3.177 s | 1.005×, 0.957–1.043× |
| Interpreter | 1.286 → 1.285 s | 1.932 → 1.831 s | 1.000×, 0.996–1.056× |

The zlib `-j4` comparison uses uninstrumented builds and three rotated pairs after warmup in each mode.

| zlib mode | Make median before → after | CLI median before → after | Host CPU median before → after | Paired Make speedup and range |
| --- | ---: | ---: | ---: | ---: |
| LLVM exact | 12.627 → 12.750 s | 19.200 → 19.390 s | 65.809 → 63.579 s | 0.989×, 0.984–1.014× |
| LLVM region | 13.278 → 13.283 s | 20.064 → 20.056 s | 69.570 → 66.921 s | 1.001×, 1.000–1.010× |
| Interpreter | 12.126 → 12.393 s | 18.511 → 18.866 s | 46.230 → 44.373 s | 0.978×, 0.969–0.988× |

LLVM exact's paired CLI speedup was 0.989× with a range of 0.986–1.007×. Its paired CPU ratio was 1.033× with a range of 1.029–1.048×. LLVM region's paired CPU ratio was 1.043× with a range of 1.038–1.044×. The interpreter's paired CPU ratio was 1.042× with a range of 1.038–1.044×, while all three interpreter Make pairs took longer. Every mode used less host CPU and spent less time on quiescence. Build completion time stayed around parity in LLVM and rose about 2% in the interpreter. The dominant drain intervals overlapped entered peer slices. Recoverable elapsed time depends on how those slices overlap Make's critical path.

### Real Make scaling on the final binary

The same final uninstrumented CLI and four configured vCPUs ran `make -j1` and `make -j4` in LLVM exact mode. The pinned GCC 13.5.0 image compiled fresh zlib directories at identical flags. There were three rotated pairs after one warmup per job count.

| Scope | `make -j1` median | `make -j4` median | Paired speedup and range |
| --- | ---: | ---: | ---: |
| `make libz.a` | 23.451 s | 12.667 s | 1.852×, 1.843–1.862× |
| Full CLI | 29.928 s | 19.318 s | 1.554×, 1.546–1.555× |

The ratio of guest CPU to build wall was 1.00× at `-j1` and 2.68× at `-j4`. All runs produced archive SHA-256 `5667f830a5b2c3827ee0393f736a8dac4f93ca22ba00a4f2782fe964d18f118d` and passed `make test`.

The final Mac AArch64-only and dual-guest native suites each passed 8 of 8 tests. The focused dual-guest managed suite passed all 166 tests, including mixed-guest quiescence, shared-page promotion, descriptor, and futex cases. Four-vCPU Make and Node acceptance passed in the interpreter and both LLVM modes. LLVM exact and region executed generated machine code during parallel slices and recorded active compiler workers on both workloads. The Make fixture returned `171` and the asynchronous Node fixture returned `2755658240,2063620608` in all three modes.

The SMP-disabled native suite passed 7 of 7 tests. The same-source CoreMark comparison used one runnable task, LLVM exact, 200,000 iterations, and three rotated pairs after warmup. SMP compiled out measured 16,318.54 iter/s. SMP enabled with four configured vCPUs measured 16,198.27 iter/s, a 0.74% throughput decrease. All runs validated their CRCs.

## Windows futex comparison

The Windows measurements used an AMD Ryzen AI Max PRO 390, .NET 11, the `3m` preset, and four AArch64 vCPUs in interpreter mode. The three variants used the same native DLL, with SHA-256 `9f2f99dabacceb60f163b5d798c7959aee0d03d33a3afaeb38f769e6c4fc3ec1`. Only the managed futex dispatch policy changed. Each scenario ran five rotated comparisons after an excluded warmup per variant.

The futex fixture exchanges 10,000 request and acknowledgement pairs while a third guest thread stays runnable. It checks the request payload and counts the successful wake claims returned by the kernel. The racing scenario publishes the request value before waking. The queued scenario keeps the futex word unchanged and repeats the request wake until the syscall returns one, verifying one parked request waiter per handoff. All runs printed checksum `50005000`. The static ARM64 guest, built by GCC 13.5.0 with `-O2 -Wall -Wextra -Werror -static -pthread`, had SHA-256 `ceb1dc1f9fb718be6ef5203fb169c69ae055e6dbee14a4c1ed72c3e82c6f63c1`. [Fixture source](../tests/aarch64/smp-futex-stress.c)

| Scenario and policy | Guest median | CLI median | Median successful wake claims | Paired guest speedup vs baseline |
| --- | ---: | ---: | ---: | ---: |
| Racing, owner baseline | 0.228681 s | 0.975362 s | 0 | — |
| Racing, worker claims queued waiters | 0.422992 s | 1.151942 s | 19,996 | 0.538×, 0.530–0.604× |
| Racing, worker completes only empty wakes | 0.113108 s | 0.848266 s | 2,059 | 2.022×, 1.088–4.173× |
| Queued, owner baseline | 0.678551 s | 1.409026 s | 10,000 | — |
| Queued, worker claims queued waiters | 0.424783 s | 1.144860 s | 20,000 | 1.600×, 1.567–1.618× |
| Queued, worker completes only empty wakes | 0.418122 s | 1.162111 s | 10,000 | 1.622×, 1.574–1.669× |

Both worker variants also completed wait-value mismatches. The owner baseline in the racing fixture always observed a changed word before a wait parked. Moving positive wakes onto workers changed that schedule and added nearly 20,000 parked transfers and their scheduler continuations. Completing only empty wakes preserved the gain in the queued scenario and ran faster than the full-worker variant in all five racing pairs. The production path uses a read-only queue check during the guest round. A matching waiter goes through the original owner handoff, including its continuation and wake ordering. The timing variant for empty wakes used a bucket gate. The final read-only check removes that gate.

## Windows single-runnable control

The final Release AArch64-only builds ran BusyBox SHA-256 on `/usr/local/bin/node` from `node:18-alpine`, using the interpreter and the `3m` preset. The harness pinned both processes to logical CPU 22 and checked that each child inherited that affinity. The ten measured pairs include the original three and seven additional pairs on the same binaries, with five pairs in each execution order. Both series followed excluded warmups. An interrupted attempt during a separate dual-guest build was excluded before the second series. Every completed invocation returned `121b6b8ae376f4de53592f1cca35ec4d4ee4691bb093dd650907e4eb7e6cef16`.

Median CLI elapsed across all ten pairs was 4.635479 s with SMP compiled out and 4.616131 s with SMP enabled and four configured vCPUs. Paired median speedup was 1.003775×, with a range of 0.947133–1.022218×. The median per-pair elapsed change was −0.376%, with a range from −2.173% to +5.582%. The +5.582% result from the original series was the only pair above +5%. The raw logs and the combined table `podish-windows-sha-combined-pairs.csv` preserve all ten pairs in the development checkout's quiescence artifacts directory.

The frozen earlier Windows SMP-off package and the freshly built SMP-off control both rejected `--vcpus 4` and used the ordinary AArch64 native slice exports. Their native DLLs differed by two COFF timestamp bytes and had identical loaded sections, including the native code. Their managed assemblies had different hashes and both lacked the SMP scheduler methods. A separate CPU-22 smoke invocation of the frozen package returned the same guest checksum.

On the same final Windows artifacts, 266 focused managed tests passed with SMP enabled and 232 with SMP compiled out. The SMP run passed each of the 33 previously failing test cases by exact test name.

## Shorter native pause checkpoints

The reserve-guard snapshot used for this checkpoint study had a 250,000-guest-instruction nominal round budget and checked the stop flag after each 4,096-instruction checkpoint. A selected lane started its first checkpoint even if the flag was already set. The single-runnable and exact single-step entry points used the noncooperative execution path.

LLVM exact compiles individual blocks. LLVM region compiles several same-page blocks, and the generated code checks the remaining budget at each member boundary. Both use the block-budget mode in cooperative rounds. The decoder caps a block at 32 guest instructions, so the last block can finish past its checkpoint's nominal budget. A shorter checkpoint can change total overshoot and which jobs run in each round. It also changes how often the outer native loop creates a new dispatch frame, checks the MMU and global LLVM cache epoch, checks for and publishes completed LLVM jobs, schedules candidates, and sets up indirect dispatch. The stop flag load is one part of that work. A host-preempted lane, a slow guest memory path or a worker callback can still take time without retiring instructions.

The following macOS experiment uses the final reserve-guard source and changes only the cooperative constant in scratch builds. The three Node variants were rotated for three measured trials per mode, following one warmup each. The diagnostics reuse the native request and acknowledgement clock. Counts include all recorded stop transitions. Percentiles include rounds whose peers had already acknowledged. Release wall and CPU are from separate ordinary builds with V8 concurrent recompilation enabled and trace flags omitted.

| Node mode | Checkpoint | Stop transitions | Peer drain | p50 / p95 / p99 | Release CLI | Host CPU |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| LLVM exact | 4,096 | 1,720 | 33.34 ms | 6.92 / 79.00 / 195.67 µs | 1.351 s | 3.122 s |
| LLVM exact | 1,024 | 1,637 | 16.27 ms | 2.58 / 37.00 / 82.88 µs | 1.351 s | 3.143 s |
| LLVM exact | 256 | 1,866 | 10.05 ms | 1.08 / 19.63 / 37.71 µs | 1.404 s | 3.265 s |
| LLVM region | 4,096 | 1,690 | 33.24 ms | 6.71 / 88.67 / 205.67 µs | 1.405 s | 3.141 s |
| LLVM region | 1,024 | 1,648 | 17.18 ms | 2.38 / 37.63 / 83.42 µs | 1.405 s | 3.162 s |
| LLVM region | 256 | 1,691 | 9.33 ms | 0.92 / 17.08 / 33.96 µs | 1.411 s | 3.290 s |

In exact the paired wall ratio at 1,024 was 0.997× with a range of 0.957–1.000×. At 256 it was 0.960× with a range of 0.957–0.962×. Region measured 1.004× with a range of 1.000–1.037× at 1,024, and 0.993× with a range of 0.961–0.995× at 256. At 1,024 median host CPU rose about 0.7% in both modes. At 256 it rose 4.6% in exact and 4.8% in region. The stop counts moved in both directions as schedules changed.

The zlib latency table is a single trace per setting and mode. Tests used fresh zlib source directories and four GCC jobs on four configured vCPUs.

| zlib mode | Checkpoint | Stop transitions | Peer drain | p50 / p95 / p99 | Combined share of Make window |
| --- | ---: | ---: | ---: | ---: | ---: |
| LLVM exact | 4,096 | 81,900 | 1.255 s | 10.50 / 43.88 / 92.83 µs | 11.04% |
| LLVM exact | 1,024 | 84,078 | 0.523 s | 3.25 / 23.08 / 47.75 µs | 4.71% |
| LLVM exact | 256 | 86,682 | 0.306 s | 1.83 / 11.75 / 24.04 µs | 2.79% |
| LLVM region | 4,096 | 82,056 | 1.285 s | 11.17 / 43.21 / 93.00 µs | 10.78% |
| LLVM region | 1,024 | 84,365 | 0.502 s | 3.21 / 21.50 / 46.50 µs | 4.41% |
| LLVM region | 256 | 86,675 | 0.306 s | 1.96 / 11.63 / 23.00 µs | 2.67% |

Zlib made more stop requests at shorter checkpoints. Cumulative drain still fell by more than half at 1,024 in both traces. Drain with no currently entered peer occupied 5.7–8.0 ms across the six runs. The largest reductions were within entered peer slices. All compiled archives had the same SHA-256 and passed the zlib self-test.

In a separate set of three rotated exact release comparisons after warmup, all variants again compiled the same archive and passed the self-test.

| zlib checkpoint | Make median | CLI median | Host CPU median | Paired Make speedup and range |
| --- | ---: | ---: | ---: | ---: |
| 4,096 | 12.697 s | 19.324 s | 63.360 s | 1.000× |
| 1,024 | 12.241 s | 18.863 s | 62.473 s | 1.037×, 1.026–1.041× |
| 256 | 12.999 s | 19.641 s | 65.950 s | 0.977×, 0.966–0.981× |

The paired whole-CLI ratio was 1.025× at 1,024 with a range of 1.020–1.026×, and 0.986× at 256 with a range of 0.977–0.986×. The optimized LLVM IR for the normal `RunArmEngine` function had the same SHA-256 across the three builds after stripping metadata identifiers. The checkpoint constant affects the cooperative instantiation.

Both shorter builds passed the Make and asynchronous Node acceptance in the interpreter, LLVM exact and LLVM region. The compiled modes recorded generated guest code running in parallel slices. A 200,000-iteration single-task CoreMark check validated all CRCs in each of the three builds.

A previous single exact trace provides a separate view of the far tail. Among positive-drain rounds, those lasting at least 100 µs contributed 13.27 ms of 30.96 ms on Node, or 42.9% across 61 of 1,500 rounds. They contributed 102.61 ms of 1.235 s on zlib, or 8.31% across 667 of 81,006. For the last acknowledging peer, the actual request-to-entry interval was 0.400 ms on Node and 22.169 ms on zlib. Those were 1.29% and 1.79% of drain, respectively. The traces measure entered-slice wall and do not identify host descheduling or elapsed time inside successful worker callbacks.

In the new exact comparison, the Node median count of at least 100 µs fell from 60 to 11 to 6 across the three quanta. Their total fell from 12.66 to 4.19 to 2.53 ms. The zlib exact traces fell from 671 to 45 to 19 such rounds and from 104.27 to 16.31 to 8.20 ms. The last peer's pre-entry time for Node stayed around 0.5–0.7 ms across all three settings. A shorter guest budget reduces work before an entered lane checks the flag, while host scheduling and work inside an instruction or callback still influence the tail.

### Windows interpreter checkpoint control

The Windows comparison rebuilt both native libraries from the same scratch source with the `3m` preset and used identical final managed assemblies. The sole code difference was the cooperative checkpoint constant. A native SVC-loop probe verified that both builds still finish the full first checkpoint when a callback requests a stop. The 4,096-instruction build processed 1,366 callbacks and the 1,024-instruction build processed 342. The stop-after-SVC experiment below used separate binaries.

On the AMD Ryzen AI Max PRO 390, four-vCPU Node 16.20.2 ran with V8 concurrent recompilation enabled and trace flags omitted. Three alternating measured pairs followed an excluded warmup per setting. Median CLI elapsed changed from 2.140290 s at 4,096 to 2.193649 s at 1,024, an increase of 2.49%. The paired speedup was 0.975675× (0.956006–0.995575×). Every run matched checksum `2755658240,2063620608`.

The same four-vCPU comparison ran zlib 1.3.1 `make -j4` with GCC 13.5.0, static `-O3`, and a fresh build directory per invocation. The paired medians from three alternating measured pairs were near parity. The 1,024-instruction Make times were 25.343, 25.068 and 28.933 s. The last pair took 3.09 s longer at 1,024. Every run produced archive SHA-256 `5667f830a5b2c3827ee0393f736a8dac4f93ca22ba00a4f2782fe964d18f118d` and passed the self-test.

| Windows zlib interval | 4,096 median | 1,024 median | Paired speedup and range |
| --- | ---: | ---: | ---: |
| Make wall | 25.837 s | 25.343 s | 0.998777×, 0.893202–1.030677× |
| CLI wall | 36.997 s | 36.462 s | 1.004002×, 0.922118–1.022720× |

### Stop check after a committed SVC

A separate Windows interpreter experiment checked the stop flag after a successfully handled worker SVC. It ran five fresh Release processes on an AMD Ryzen AI Max PRO 390. In a synthetic SVC, ADD, branch loop, the first SVC callback set the stop flag and then returned a committed X0 value. The baseline engine performed 1,366 SVC callbacks and 1,365 subsequent ADDs before acknowledging. The scratch variant performed one callback and zero ADDs. Both stopped after the SVC at `Code+4`. Clearing the flag and single-stepping advanced to `Code+8` and kept the committed X0 value without replaying the SVC. A flag preset before entry preserved the full first checkpoint in both builds. A run with no stop retired all 8,193 instructions, and the pure branch and explicit yield controls matched. This verifies safe resumption at that boundary in the synthetic interpreter case.

### Separating stop checks from publication

Another Mac scratch build kept the 256-instruction stop interval and restored a 4,096-instruction LLVM publication interval on artificial budget exits. It kept publication checks on ordinary native exits and retained the MMU and global epoch/flush checks at every boundary. The dispatch frame still restarted at 256. This isolates one part of the cost of a shorter checkpoint.

In three rotating release pairs, Node exact median wall was 1.411 → 1.406 s and host CPU was 3.271 → 3.227 s. Node region wall was 1.407 → 1.404 s and host CPU was 3.273 → 3.213 s. Region CPU improved in all three pairs. In one exploratory zlib exact pair, Make wall was 12.879 → 12.815 s and host CPU was 65.733 → 65.181 s. The split build passed the Make and Node LLVM exact and region acceptance with generated code in parallel slices.

These observations support further testing of a cooperative loop that keeps the dispatch frame and checks only the stop request and urgent cache state at short intervals, with LLVM publication at the original cadence. The cost and latency of that full loop remain unmeasured.

At 1,024, the Mac runs had lower drain on both workloads and faster exact zlib builds across all three release pairs. Node wall medians were near parity on the Mac. Windows zlib varied across pairs and Windows Node ran 2.49% longer by median. At 256, the Mac drain was shorter again and both workloads used more host CPU.

## Integrated stop checks and file faults

The cooperative AArch64 dispatcher now checks the stop flag and urgent MMU and LLVM cache state at approximately 1,024 retired instructions, keeping the same dispatch frame. Ordinary LLVM publication retains the 4,096-instruction outer budget and the existing native exit points. After a successful worker SVC, the lane can honour a pending stop once PC and the return value are committed. The first full outer checkpoint is still admitted when the stop was preset or the round has an i386 owner. Urgent cache pressure is checked inside that checkpoint and returns without retiring a fallback instruction. Ordinary single-runnable execution and exact step use the noncooperative dispatcher.

The [file-fault work](aarch64-parallel-file-faults.md) handles eligible resident page mappings within the round. The separate cold OCI demand-fill path uses one pooled allocation per eligible cache miss and keeps file I/O and publication on the owner.

The integrated comparison uses the preceding 4,096-stop-only baseline, archived as `bfd31f0481f38a24897f95b95ef6687727ce2785612b00bad84d0e873be2ea3e` with runtime source equal to the earlier D5B2 guard build. The integrated archive is `cd06419a501073e834347b006c362aa6cb403deb64970b1c24037c2a46f1d9b3`. Both preserve the same compiler preset, SDK and pinned OCI images. The real zlib release comparison rotates baseline `-j4`, integrated `-j4` and integrated `-j1` through the same three trials after warmup. Both job counts on the integrated side use the same uninstrumented CLI and four configured vCPUs.

The integrated release passed all ten Mac AArch64 native tests, including shared file faults, LLVM publication and executable remapping in both LLVM modes. Four-vCPU Make and asynchronous Node acceptance passed in all three execution modes. Both LLVM modes executed generated code during concurrent guest slices and recorded compiler worker CPU. Real zlib also matched the archive hash and passed its self-test in interpreter and region spot checks. Another exact zlib run using a 256 KiB LLVM arena observed eleven global cache epoch resets and passed the same output checks.

The cold Node release comparison ran five rotating pairs per mode with V8 concurrent recompilation enabled and tracing disabled. Each pair returned the two worker checksums. LLVM elapsed medians stayed near parity. Interpreter elapsed rose by less than 1% in this sample.

| Node mode | CLI median, baseline → integrated | Host CPU median | Paired CLI ratio and range |
| --- | ---: | ---: | ---: |
| LLVM exact | 1.351 → 1.348 s | 3.084 → 3.126 s | 0.997×, 0.966–1.005× |
| LLVM region | 1.351 → 1.351 s | 3.116 → 3.143 s | 1.000×, 0.996–1.049× |
| Interpreter | 1.281 → 1.291 s | 1.838 → 1.834 s | 0.996×, 0.992–0.999× |

| zlib LLVM exact, four vCPUs | Make median | CLI median | Host CPU median |
| --- | ---: | ---: | ---: |
| Frozen `-j4` | 12.739 s | 19.336 s | 63.512 s |
| Integrated `-j4` | 12.729 s | 19.336 s | 61.220 s |
| Integrated `-j1` | 23.326 s | 29.775 s | 51.029 s |

The same-binary Make scaling was **1.834×** with a paired range of 1.829–1.835×. The whole-CLI scaling was **1.544×**, with a range of 1.535–1.544×. Comparing `-j4` before and after integration gave a paired Make speedup of 1.002× with a range of 0.997–1.002×, and less host CPU in every pair. The CPU medians fell by 3.61%. All nine measured builds produced the pinned archive hash and passed `make test`.

The table below uses three separate warmed, rotating probe pairs. A stop counts only the first actual native flag transition in a round. Peer drain starts at that transition and ends when the last selected peer is safe. A round has zero drain if all selected peers have already returned, and the probe assigns no time to unselected lanes. Per-round percentiles include zero-duration drain. The last column adds the actual owner acknowledgement-to-service interval, including the join and pending promotion, and divides by the measured scope wall. This omits the service itself. Staged pages can also promote at the end of rounds without a stop. The mix of deferred system calls and faults can change between builds.

| Probe scope | Stop rounds | Peer drain sum | Drain p50 / p95 / p99 | Last peer ack to service sum | Request to service, % of scope |
| --- | ---: | ---: | ---: | ---: | ---: |
| Node interpreter, CLI | 1,561 → 1,771 | 29.89 → 20.59 ms | 6.17 / 82.79 / 197.46 → 2.33 / 41.96 / 97.42 µs | 4.26 → 4.08 ms | 2.25 → 1.62% |
| Node exact, CLI | 1,539 → 1,747 | 30.59 → 20.23 ms | 6.38 / 83.17 / 205.88 → 2.46 / 41.63 / 114.88 µs | 4.34 → 3.72 ms | 2.22 → 1.49% |
| Node region, CLI | 1,528 → 1,731 | 32.56 → 19.86 ms | 6.96 / 83.67 / 189.58 → 2.29 / 39.33 / 103.17 µs | 4.91 → 3.63 ms | 2.31 → 1.43% |
| zlib exact `-j4`, CLI | 81,323 → 29,372 | 1,217.36 → 254.01 ms | 10.42 / 42.04 / 89.83 → 3.29 / 33.71 / 70.83 µs | 178.99 → 47.16 ms | 7.22 → 1.55% |
| zlib exact `-j4`, Make window | 77,033 → 25,452 | 1,187.78 → 232.43 ms | 10.79 / 42.54 / 90.50 → 3.58 / 33.92 / 72.46 µs | 174.53 → 43.57 ms | 10.75 → 2.16% |

In the Node workload window, the request-to-service share fell from 3.34% to 2.00% in exact, 3.45% to 1.92% in region, and 3.40% to 2.15% in the interpreter. Node stop counts rose in all three modes. In the zlib Make window the whole peer drain fell by 80.4%. The three samples span 1,184.53–1,230.97 ms before and 232.24–240.05 ms after. The portion with an entered native peer fell from 1,181.48 to 227.60 ms. The portion with pending peers and none entered fell from 6.30 to 5.04 ms. Last peer acknowledgement to owner join fell from 161.56 to 38.13 ms, then join to first service fell from 12.21 to 4.90 ms. Each interval is summarized per run before taking the median. Parallel rounds in this Make window fell from 86,926 to 38,646.

| First cause in zlib Make window | Stop rounds | Attributed peer drain |
| --- | ---: | ---: |
| Execute fault | 38,571 → 998 | 539.57 → 4.76 ms |
| Read fault | 17,488 → 2,344 | 287.22 → 16.86 ms |
| Write fault | 4,867 → 5,003 | 91.32 → 57.60 ms |
| `openat` | 4,613 → 4,782 | 68.11 → 31.91 ms |
| `rt_sigaction` | 1,876 → 1,942 | 28.64 → 22.12 ms |
| `readlinkat` | 2,966 → 3,184 | 38.68 → 18.10 ms |

Separate counter runs on the same snapshot recorded 17,881 resident file reads and 42,507 resident instruction fetch installs during zlib. All used exclusive address spaces. Cold Node had zero resident installs. Preloading the Node executable and libc before the same worker fixture recorded 410 shared reads and 535 shared fetches, plus one exclusive read and two exclusive fetches. This warmed run checks that the shared path can be reached. It has a different cache state from the cold timing series.

The trace measures how long selected peers remain active after a stop, and some of that interval contains useful guest work. Shorter intervals and fewer stop rounds reduced measured synchronization time. The independent uninstrumented zlib result showed reduced host CPU with virtually unchanged Make critical-path elapsed. The probe records neither OS descheduling nor time inside successful worker callbacks, and no per-task critical-path decomposition was measured. These data cannot attribute the remaining elapsed to a particular kernel lock or code-cache gate. Comparing traced with untraced Node elapsed would also include the V8 acceptance trace flags.

The focused Mac mixed i386/AArch64 managed suite passed 165 tests. Its registry retirement test now holds both guests at explicit phase gates until both worker reads finish, allowing the owner to retire the target between phases. The test passed 24 additional fresh executions. The SMP-disabled build compiled and passed all seven native tests. A one-vCPU Node control executed with an empty round trace. With one runnable CoreMark task, SMP-disabled exact and SMP-enabled exact with four configured vCPUs measured 16,424.41 and 16,270.75 iter/s respectively, a 0.94% decrease. Three rotated 200,000-iteration pairs followed excluded warmups, and every run validated its CRCs.

### Windows stop and single-task controls

The Windows x64 interpreter ran on an AMD Ryzen AI Max PRO 390 with Clang 22.1.3 and the `3m` preset. One matched pair of builds isolated the native stop changes. A callback on an entered lane set the stop flag, and the probe measured the time until native return across 301 samples after warmup. The probe excludes host wakeup and owner join time.

| Callback | Subsequent ADDs, baseline → split | Median, baseline → split | p95, baseline → split |
| --- | ---: | ---: | ---: |
| Resolved load fault | 2,048 → 512 | 3.30 → 1.20 µs | 3.30 → 1.39 µs |
| Committed SVC | 2,048 → 0 | 3.20 → 0.30 µs | 3.30 → 0.30 µs |

On the isolated split build, three rotated Node worker pairs gave a paired CLI speedup of 0.993× (range 0.980–1.011×). Two rotated zlib `-j4` pairs gave a Make speedup of 0.983× (range 0.923–1.043×). All Node checksums, archive hashes and zlib self-tests passed. The paired ranges span parity.

The single-runnable control used fresh SMP-disabled and integrated SMP-enabled builds from the same sources. Each launched AArch64 BusyBox to hash `/usr/local/bin/node` from `node:18-alpine`. The enabled build configured four vCPUs. Both child processes inherited the same logical CPU 22. After a warmup for each build, ten measured pairs used balanced launch order and retained every sample. All SHA-256 checks passed. Median CLI times were 4.606189 s disabled and 4.677687 s enabled. The median paired elapsed increase was **1.991%**, with individual changes from −2.225% to +4.999%.

The release build that also decodes shared staged RX pages repeated this control with the same affinity, ten new pairs and a new warmup for each build. Median CLI times were 4.597743 s disabled and 4.653004 s enabled. The median paired elapsed increase was **1.157%**, with individual changes from −4.439% to +4.427%. Every hash matched. The AArch64-only release native library fingerprint is `c02aac8a25835394175ae78e1f7454a074f12a8b20fcc3d7f22a6431d76f0beb`. Both control packages used the same .NET 11.0.0 host and identical third-party runtime files, dependency manifest and runtime configuration. Rebuilding the disabled package from the release sources reproduced every runtime file byte for byte, apart from two bytes in the native library's COFF timestamp.

The first Windows integrated AArch64-only packages passed 232/232 managed regressions with SMP disabled and 273/273 with SMP enabled, including all 33 historical ARM-only regression cases in each configuration. The native library and both runtime assemblies matched those timing packages by SHA-256. The registry retirement test passed 12 additional fresh executions. The release Windows dual-guest build with staged RX decoding passed all three native tests and 288/288 managed regressions.

## Mac final decoded staging validation

The final resident RX policy uses temporary decoded blocks in the executing lane, keeps them out of the LLVM queues and invalidates them at owner promotion. The final Mac source archive SHA-256 is `667b28a890c704c1bcfa7230cc0cbb5dd80b0b2b0260543ab513828bf7e1f0f7`. A later comment-only change in `mem/types.h` describes this same behaviour. The preceding integrated comparison uses the scalar staging archive, so its three-pair trace statistics remain labelled with that revision. See the [file-fault policy and warm Node measurements](aarch64-parallel-file-faults.md).

With the final archive, all ten Mac native tests passed, including temporary shared RX blocks and eager invalidation in LLVM exact and region. The mixed i386/AArch64 build passed 165 focused managed tests, including eager invalidation before the owner resumes. Make/GCC and asynchronous Node acceptance passed in interpreter, LLVM exact and LLVM region. The LLVM cases again executed generated code during parallel guest slices, and both Node workers completed V8 TurboFan recompilation.

The final exact zlib job-count test used the same binary, four configured vCPUs and three rotated measured pairs after warmup. `make -j1` took a median 23.524 s and `make -j4` took 12.824 s. Paired Make speedup was **1.832×** (1.824–1.834×). Whole-CLI elapsed was 30.024 s and 19.459 s respectively, with a paired speedup of **1.541×** (1.534–1.545×). All paired runs produced the pinned archive hash and passed the zlib self-test.

| Final rotation, exact `-j4` | Make median | CLI median | Host CPU median |
| --- | ---: | ---: | ---: |
| Frozen 4,096 | 12.687 s | 19.330 s | 63.545 s |
| Integrated scalar staging | 12.721 s | 19.340 s | 61.222 s |
| Final decoded staging | 12.824 s | 19.459 s | 61.604 s |

The final fixed-job Make speedup relative to the frozen checkpoint was 0.989× (0.987–0.993×), and relative to scalar staging was 0.991× (0.990–0.998×). The final build used 3.06% less host CPU than the frozen build in these medians. This measures both the final pause policy and the resident fault path on a compiler workload whose resident file installations are primarily exclusive.

Cold Node ran three rotated samples per build and mode, with V8 concurrent recompilation active and traces off. Every run returned both worker checksums. Each paired ratio compares runs from the same rotation.

| Cold Node CLI | Frozen 4,096 | Scalar staging | Final decoded | Paired frozen-to-final ratio | Paired scalar-to-final ratio |
| --- | ---: | ---: | ---: | ---: | ---: |
| LLVM exact | 1.351 s | 1.401 s | 1.403 s | 1.000× (0.957–1.005) | 0.997× (0.963–1.037) |
| LLVM region | 1.399 s | 1.388 s | 1.404 s | 0.996× (0.991–1.000) | 0.983× (0.963–1.000) |
| Interpreter | 1.334 s | 1.287 s | 1.346 s | 0.991× (0.956–0.997) | 0.956× (0.950–0.956) |

A separate five-rotation interpreter confirmation followed one warmup per build. The three CLI medians were 1.284, 1.291 and 1.291 s respectively. The paired frozen-to-final ratio was 0.998× (0.995–1.001×) and scalar-to-final ratio was 1.000× (0.993–1.016×). The first interpreter series' observed CLI slowdown did not reproduce. Its scalar-to-final median worker window rose from 0.748 to 0.770 s and time after the worker marker rose from 0.046 to 0.083 s, with host CPU changing from 1.833 to 1.827 s. The larger difference in the first series cannot be attributed to the staged RX path from these data.

Direct measurements below are single confirmation runs of the final source, using the same native stop and acknowledgement clock as the earlier three-pair measurements. The workload-marker scope excludes CLI startup and shutdown. The exact Node confirmation took 2.27 s before the worker marker, longer than the other confirmations. Its measured worker window remained 1.001 s.

| Final direct probe, workload markers | Stop rounds | Peer drain sum | Drain p50 / p95 / p99 | Last peer ack to service sum | Request to service, % of scope |
| --- | ---: | ---: | ---: | ---: | ---: |
| Node interpreter | 1,544 | 16.42 ms | 2.21 / 43.38 / 103.50 µs | 3.19 ms | 2.14% |
| Node exact | 1,861 | 18.83 ms | 2.46 / 43.38 / 108.92 µs | 4.65 ms | 2.34% |
| Node region | 1,621 | 14.57 ms | 2.21 / 34.54 / 85.83 µs | 3.08 ms | 1.80% |
| zlib exact `-j4` | 25,401 | 223.63 ms | 3.50 / 32.29 / 69.96 µs | 41.76 ms | 2.09% |

In the single final exact count runs, cold Node installed zero resident file pages. Preloading the Node executable and libc gave 411 shared reads and 535 shared fetches, plus one exclusive read and two exclusive fetches, with the same worker checksums. Zlib installed 17,881 resident read pages and 42,505 fetch pages, all exclusive. The real zlib interpreter and region checks also produced the pinned archive and passed the self-test.

The final SMP-disabled build passed seven native tests. LLVM IR for executable page lookup and block initialization matched the scalar snapshot in the disabled builds. The final one-vCPU exact Node run emitted an empty cooperative round trace. With one runnable CoreMark task, the disabled and SMP-on4 exact-build medians were 16,412.28 and 16,439.26 iterations/s, a 0.16% difference. Each of three rotated 200,000-iteration pairs after warmup validated its CRC. The paired on4-to-disabled throughput ratios were 1.001–1.016×.

## Reproduction

The temporary Mac workspace was `/private/tmp/podish-aarch64-smp.h3tBaM3i`. The sources, diagnostic scripts and aggregate logs are also in the development checkout under the gitignored `artifacts/aarch64-smp-quiescence` directory. The complete baseline source archive SHA-256 is `87fabd5e3e902ae4423d3e74b74c3685d0f34ad174b11e381f2d0e0516326426`. The intermediate exclusive-address-space and initial futex implementation archive is `18692a4950fd0dc1bae407f3967ad4bebfaa80c53b1705582d4291929220872b`.

The paired after-trace snapshot SHA-256 is `ea26c64a5c07cddf2a6de827f225a5098a9b808e9ec1a767931079314ddea97f`. The final source archive with the reserve guards is `d5b2f33df01236f0a21276c8ee7087bd5a4b4a5d23a8dd7f6f0141893c6f5483`.

Run the scratch scripts alongside the SDK, OCI store, zlib archive and native build dependencies described in the [performance investigation](aarch64-smp-performance.md). The only modifications made by the probe scripts are in scratch copies of the source. The run wrapper verifies the output checksum and applies identical workload markers to both builds.

```sh
mkdir quiescence-before-src quiescence-probe-before-src
tar xf baseline-source.tar.gz -C quiescence-before-src
tar xf baseline-source.tar.gz -C quiescence-probe-before-src
sh podish-quiescence-build.sh before arm library
python3 podish-quiescence-probe.py quiescence-probe-before-src
sh podish-quiescence-build.sh probe-before arm library
python3 podish-quiescence-run.py \
  --cli quiescence-probe-before-cli/Podish.Cli.dll \
  --workload node --workload zlib --mode exact --mode region \
  --iterations 3 --warmups 1 --out quiescence-before-samples --overhead
python3 podish-quiescence-summary.py --compact \
  quiescence-before-samples/*.run.json > quiescence-before-summary.jsonl
```

For the final release comparison and same-binary Make scaling test, use a fresh set of output paths and the final archive.

```sh
cp final-current-source.tar.gz quiescence-current.tar.gz
sh podish-quiescence-final.sh timing
sh podish-quiescence-final.sh scaling
sh podish-quiescence-final.sh owner
python3 podish-quiescence-owner-summary.py quiescence-owner-after/*.run.json
```

After building the final macOS release and probe, the checkpoint experiment builds its variants in a separate source tree. Its scripts and measurements are in the same scratch workspace and the development artifact directory.

```sh
sh podish-checkpoint-build.sh
for stage in node zlib_spot zlib_pairs verify split; do
  sh podish-checkpoint-run.sh "$stage"
done
python3 podish-quiescence-summary.py --compact \
  checkpoint-node-probed/*.run.json checkpoint-zlib-spot/*.run.json
python3 podish-checkpoint-tail.py \
  checkpoint-node-probed/*.run.json checkpoint-zlib-spot/*.run.json
python3 podish-checkpoint-solo-ir.py
```

The integrated build and matched comparisons use the `artifacts/aarch64-smp-cold-read` scripts. In the same Mac scratch workspace, keep the earlier plain and probe baseline binaries and add the integrated archive.

```sh
cp final-integrated-source.tar.gz quiescence-file-final.tar.gz
# The registry test synchronization change followed the production archive.
cp /path/to/podish/Fiberish.Tests/Loader/Elf64LoaderTests.cs podish-registry-test-final.cs
for stage in driver build acceptance timing traces stats epoch dual solo; do
  sh podish-smp-file-fault-integration.sh "$stage"
done
python3 podish-quiescence-summary.py --compact file-final-direct/*.run.json \
  > file-final-direct-summary.jsonl
python3 podish-file-fault-summary.py file-final-direct-summary.jsonl --trace-summary
sh podish-mac-dual-registry-repeat.sh
```

The final production decoded staging uses a separate archive and output set. The same runner rotates the frozen 4,096 build, the integrated scalar staging build and the final decoded build, with an extra final `-j1` case for zlib.

```sh
cp final-decoded-integrated-source.tar.gz quiescence-file-decoded-final.tar.gz
for stage in prepare build acceptance dual timing trace stats solo; do
  sh podish-final-decoded-validation.sh "$stage"
done
sed -n '/^{/p' file-decoded-final-timing-stage.log > file-decoded-final-timing-rows.jsonl
python3 podish-file-fault-summary.py file-decoded-final-timing-rows.jsonl
python3 podish-quiescence-summary.py --compact file-decoded-final-direct/*.run.json \
  > file-decoded-final-direct-summary.jsonl
python3 podish-file-decoded-fault-workloads.py \
  --cli quiescence-current-cli/Podish.Cli.dll \
  --cli quiescence-file-final-cli/Podish.Cli.dll \
  --cli quiescence-file-decoded-final-cli/Podish.Cli.dll \
  --workload node --mode off --iterations 5 --warmups 1 --quiet-v8 \
  --out file-decoded-final-interpreter-confirm > file-decoded-final-interpreter-confirm.log
```

For the Windows checkpoint control, `podish-stop-checkpoint-ab.py` and the raw log are in the development artifact directory. The script reads `podish-stop-checkpoint-4096-cli` and `podish-stop-checkpoint-1024-cli` under `%TEMP%`, checks their managed assemblies, and validates each workload result. Build both variants in one scratch tree with `kArmRoundCheckpoint` set in `libfibercpu/src/aarch64_engine.h` and package each resulting native library with the same managed CLI.

The `windows-production-stop.md` note in the development artifact directory records the isolated split build fingerprints and probe setup. The Windows single-task drivers `podish-stop-split-integrated-final-solo.py` and `podish-stop-split-decoded-ship-solo.py` each take the disabled and enabled `Podish.Cli.dll` paths. Copy `podish-smp-final-win-pinned-perf.py` beside the workload store under `%TEMP%` for the affinity helper. The drivers use the prepared benchmark store at `%TEMP%\podish-smp-c26d9c19-baseline`. The two sample sets and both regression TRX files are preserved separately.
