# AArch64 memory transfers in parallel GCC

The matched LLVM-exact macOS Zstd build took a median 221.509 s with one Make job and 145.676 s with four. The native AArch64 build took 12.834 s and 4.157 s. This investigation measures one source of extra guest work during parallel execution. Scheduler imbalance, JIT and service costs are measured separately. [Zstd build benchmark](aarch64-zstd-build-benchmark.md)

## Transfer paths

The baseline tags data translations as shared during cooperative execution. A properly aligned TLB hit uses the width-specific relaxed atomic transfer directly in the interpreter handler. An unaligned access can replay through the generic helper, which splits a transfer into naturally aligned atomic chunks. Backing that cannot use the host's native atomic widths uses the serialized fallback. The direct emitter checks the flat TLB before accessing native backing and replays other accesses through the interpreter. LDXR, STXR and LSE atomics keep their architected semantics in both modes. [TLB fill](../libfibercpu/src/mem/tlb.h) · [Interpreter transfers](../libfibercpu/src/aarch64/memory.h) · [Direct memory emitter](../libfibercpu/src/jit/arm_fast_memory_builder.inc)

Shared block lowering excludes ordinary baked memory handlers and fusions that expect direct translations. The direct translation check requires the complete unmarked TLB tag. An uncertified or externally mapped page can still be serviced atomically through a shared translation or the MMU callback. Shared-safe baking uses the tagged shared transfer path. [Block lowering](../libfibercpu/src/aarch64/aarch64.cpp) · [Baked handlers](../libfibercpu/src/aarch64/baked.h)

## Windows transfer microbenchmark

The interpreter runs 16 alternating load/store pairs per loop against pre-mapped backing. Five rotated trials compare direct and shared native slice APIs with one worker and with four independent workers. The values below are the four-worker medians in nanoseconds per guest transfer. Every case checked the final PC, output bytes and fault status. The stores and loads are guest instructions. The test has no filesystem work or guest service loop.

| Transfer and alignment | Direct | Shared | Split candidate, shared |
| --- | ---: | ---: | ---: |
| Scalar 32 aligned | 0.87 | 1.47 | |
| Scalar 64 aligned | 0.80 | 1.53 | 2.72 |
| Scalar 64 +1 | 0.81 | 16.99 | 8.98 |
| Scalar 64 +4 | 0.82 | 13.99 | 6.54 |
| Scalar pair 64 aligned | 1.53 | 1.64 | 3.02 |
| Vector 128 aligned | 3.36 | 3.46 | 4.32 |
| Vector 128 +8 | 3.40 | 14.75 | 4.27 |
| Vector 128 +1 | 3.35 | 18.18 | 10.66 |
| LDXR/STXR | 5.68 | 5.61 | |

The split candidate handles unaligned native-backed hits without looking up the same translation again. It uses two 64-bit atomic chunks for an 8-mod-16 vector. The shared handler acquired additional call-frame work on aligned transfers. The candidate was discarded. The source and raw measurements are `aarch64-memory-transfer-micro.cpp`, `windows-arm-transfer-micro-stock.log` and `windows-arm-transfer-micro-split.log` in the development `artifacts/aarch64-smp-cold-read` directory.

## Actual GCC transfers

The Windows probe runs GCC 13 `cc1 -O3` on the same 1,135,884-byte preprocessed Zstd 1.5.7 `zstd_fast.c` translation unit in four independent guest processes. The input SHA-256 starts `ecba2dd42b85`. All assemblies from the serial and concurrent runs matched SHA-256 `20976c320fe119d59f18ec2ce115dacfa00fc394cb00fe0df0271ec263958b0c`. ELF and library pages come from the standard OCI image. JIT was off to isolate interpreter traffic. The instrumented processes use per-native-thread counters, so their elapsed times are diagnostic.

| Path | Four serial compiles | Four overlapping compiles |
| --- | ---: | ---: |
| Interpreter direct TLB transfer | 16,655,249,701 | 1,126,865 |
| Interpreter shared inline TLB transfer | 7,777 | 16,589,918,228 |
| Interpreter shared replay | 41,107 | 72,207,802 |
| MMU callback, direct | 69,672,273 | 4,320 |
| MMU callback, shared | | 62,097,471 |
| Native architected atomic | 1,919,287 | 1,922,420 |
| Global transfer lock | 0 | 0 |

Shared replay occurs on 0.43% of shared inline or replay transfers in the concurrent run. The 49,512,972 half-aligned vector replays account for 68.6% of those replays. The 81,018,360 atomic split calls overlap the replay and callback categories. This mix gives the aligned path much greater reach than the split candidate. The matching macOS Zstd sample also found few out-of-line transfer helper leaves. The target Apple compiler reports lock-free 16-byte operations. The Windows raw probe lives in `artifacts/aarch64-smp-cold-read/windows-arm-transfer-cc1`.

A second diagnostic validated two overlapping compiles and classified 8,294,963,820 aligned shared-inline transfers. Single scalar transfers accounted for 67.69%, pairs for 31.28% and single SIMD/vector transfers for 1.03%. The pair count includes scalar and SIMD pairs. Of 36,114,016 generic replays, 11,346,788 came from native-backed TLB hits with addresses misaligned to the smaller of the element width and eight bytes. This is 0.14% of shared inline and replay transfers.

Among 127,606 dynamically sampled memory-handler invocations, the existing baked single resolver found a handler for 71.20%. The block-local scan found a potential sequence, pair or partial-pair fusion covering 28.80%. These categories can overlap. The scan uses a live-flags assumption and checks coverage in the original block without modeling the lowerer's greedy choices or estimating interpreter speedup. The second raw probe lives in `artifacts/aarch64-smp-cold-read/windows-arm-transfer-eligibility-cc1`.

## Private-backing experiment

The scratch experiment enables direct phase selection only after the scheduler proves matching, exclusive native and managed MM identity for an ordinary ARM cooperative round. Native data translation still requires a per-mapping certificate. The certificate starts on a fresh pooled private anonymous demand-zero write fault published in an exclusive round. Existing file, copy-on-write, raw and shared mappings retain atomic data tags. The test build can select either path with the same binary through `PODISH_PRIVATE_BACKING_ABLATION`.

| Transition | Scratch behavior |
| --- | --- |
| `mprotect`, unmap, `MAP_FIXED` or `mremap` | Native owner protection drops the certificate. Unmap and owner map/remap invalidate the affected translations and publish unmarked entries. A re-used host address must be certified again. |
| Fork, including a read-only COW alias | Native MM cloning permanently disables the private phase on both cores and advances the parent's TLB invalidation sequence. Same-backing child and parent views stay atomic. `exec` can supply a new core. |
| `CLONE_VM`, or switching from one to several active lanes on one MM | The scheduler selects the shared phase. Native runtime mode switching flushes data TLB entries. Changing a lane's profile retires its old decoded/compiled cache before dispatch and clears the invocation register TLB. |
| Cross-MM `MAP_SHARED`, private file pages before COW, raw or externally supplied mappings | No certificate. Masking explicit map permissions prevents callers from introducing the bit. |
| Host service copyin and copyout | The live service allowlist copies only the issuing task's guest memory, synchronously on its worker. Other guest services and cross-task memory inspection return to the scheduler owner after the join. Mixed and traced execution use existing shared admission. |

The scratch experiment also checks that the supported native caller has bounded mutation and clone phases. Its exclusive-run API relies on the managed scheduler's admission proof. A general raw caller can supply host backing aliases and has no such proof. [Fault admission](../Fiberish.Core/Memory/VMAManager.ParallelFaults.cs) · [Scheduler identity checks](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs) · [Synchronous service copies](../Fiberish.Core/Core/Engine.MixedSmp.cs)

The Windows ARM-only native instruction, MMU and SMP tests passed. The added test checked native TLB tags for exclusive write allocation, a shared phase on the same core, fork and a child COW write, protection changes, replacement and relocation via the raw mapping API. Two overlapping, checksum-validated `cc1` compiles in the initial same-binary pair took 113.843 s with private mode and 58.858 s with the baseline shared phase. This was a single warm pair. The regression was large enough to stop the experiment before further repetitions. The private mode was discarded. The result is consistent with routing frequent uncertified pages through the slower shared replay after a direct miss. This pair leaves the share of the slowdown attributable to replay unmeasured. The raw logs and scratch generator are in `artifacts/aarch64-smp-cold-read/windows-arm-private-cc1-paired` and `artifacts/aarch64-smp-cold-read/podish-arm-private-backing.py`.

## Shared atomic baked handlers

The second broad candidate specializes generated memory handlers for existing `SharedFast` transfers. Its cooperative profile can choose baked single instructions or also allow baked fusions containing ordinary memory operations. The TLB tags, relaxed host atomic transfers, misalignment and permission replays, and architected atomic handlers are unchanged. The generic replay restarts at the member that missed. Integer-only baked handlers share their existing implementation. The scratch build keeps all three configurations in one native library so the benchmark controls the build and toolchain.

The Windows native instruction, MMU and SMP suites passed in all three configurations. The cooperative microbenchmark used four independent engines and fixed scalar and pair words present in the generated tables. It checked guest bytes, PC and fault status across nine rotated runs per shape and mode. Values are median nanoseconds per guest transfer, with the observed ranges in parentheses.

| Aligned transfer | Generic shared | Shared baked singles | Shared baked singles and fusions |
| --- | ---: | ---: | ---: |
| Scalar 32 | 1.521 (1.496–2.365) | 1.043 (0.994–1.118) | 1.001 (0.994–1.010) |
| Scalar 64 | 1.518 (1.502–2.400) | 0.933 (0.919–1.816) | 0.931 (0.925–1.878) |
| Scalar pair 64 | 1.671 (1.656–1.795) | 0.992 (0.976–1.028) | 0.992 (0.977–1.187) |

The pair fixture measures the selected single-pair load and store handlers. The microbenchmark leaves the incremental contribution of multi-instruction fusions open. Generating shared variants for the entire plan grew Windows native text by about 1.50 MB, from about 2.64 MB to 4.14 MB. The prototypes and transfer samples are in `artifacts/aarch64-smp-cold-read/podish-arm-shared-baked.py`, `artifacts/aarch64-smp-cold-read/podish-shared-baked-micro.py` and `artifacts/aarch64-smp-cold-read/windows-arm-shared-baked-micro.log`.

Two order-balanced Windows pairs used the same release DLL (`2f89be64…`) and the same managed package from the frozen pre-continuation baseline. Each invocation compiled the preprocessed Zstd input twice in overlapping processes with four virtual CPUs configured and the JIT disabled. The generic and baked times were 59.266/52.333 s and 58.613/52.027 s. The paired median was 1.130× (range 1.127–1.132×). All eight assemblies matched the pinned SHA-256. This experiment measures two active compiler jobs. Full Make scaling and LLVM-exact behavior require separate evidence. The raw comparisons are in `artifacts/aarch64-smp-cold-read/windows-arm-shared-baked-cc1-paired`.

The 3m generator's ordinary table was verified byte-for-byte against the baseline. The duplicate shared data sits in a compile-time SMP guard.

An initial same-binary macOS LLVM-exact pair ran four Zstd translation units in 31.987 s with generic handlers and 31.720 s with shared baked handlers. Process CPU was 103.373/100.624 s. A separate frozen baseline run took 31.419 s. Both object hashes matched, and the macOS native suite passed 10/10. The experiment leaves the exact-mode wall benefit uncertain. The raw build and pair logs are under `artifacts/aarch64-smp-cold-read/zstd-shared-baked-mac`.

The bounded follow-up retains the training plan's top 512 shared memory words, 256 partial words, 256 pairs and 128 sequences containing memory. Those 512 exact memory words represent 98.09% of the accumulated frequency of the plan's exact memory entries. That frequency comes from the training plan. Actual compiler coverage is measured separately. Integer and ordinary-mode selections keep their full existing tables. The initial measurements selected shared baking for cooperative interpreter execution with LLVM compilation disabled or compiled out. The standalone fixture covers an aligned tagged hit, replay after misalignment and a page-boundary fault inside a generated fusion, checking the prefix and post-index writeback exactly once. The bounded scratch diff is `artifacts/aarch64-smp-cold-read/podish-arm-shared-baked-bounded.patch`.

The Windows bounded DLL has 2,873,670 bytes of native text against a 3,145,728-byte budget. Its two same-binary compiler pairs took 58.437/53.594 s and 58.593/54.614 s for generic and bounded shared baking, respectively. The paired median was 1.082× (range 1.073–1.090×). All eight assemblies matched. The native suite passed in all three scratch modes. In six pairs on one pinned host CPU, one runnable BusyBox SHA process took a median 1.50% longer with the bounded scratch binary than with the previous release. The range was 1.84% faster to 12.75% slower. The hashes matched and the mode selector stays on the ordinary path for a single runnable guest. These samples are in `artifacts/aarch64-smp-cold-read/windows-arm-shared-baked-bounded-cc1-paired`, `windows-arm-shared-baked-bounded-ctest.log` and `windows-arm-shared-baked-bounded-solo.csv`.

One macOS interpreter pair with four actual GCC translation units took 34.944/33.620 s with the bounded shared variants, a 1.039× speedup with matching object hashes. Process CPU fell from 77.334 to 73.061 s. This compact pair measures the interpreter and leaves full Make scaling to the release benchmark.

The LLVM experiment enabled the bounded table for cooperative shared execution in interpreter and LLVM region modes. Region capture reads the original instruction words and decoded slot widths. A compiled member that replays in the interpreter can use the shared-safe baked handler for its current slot. LLVM exact mode used the generic shared resolver while compiling. The direct emitter uses the generic shared resolver while tracking JIT entries. Native run options are immutable per run context. Lane caches inherit the MMU core's run options, and host threads can move between cores with different options. The thread-local single-op cache checks the resolver pointer in addition to the word and shared-transfer mode. A native fixture rebinds the same word on the same host thread across shared baked, generic shared and shared baked resolver choices. [Engine profile selection](../libfibercpu/src/aarch64_engine.cpp) · [Decode cache](../libfibercpu/src/aarch64/aarch64.cpp) · [Native focused tests](../benchmark/decode/aarch64_test.cpp) · [Region-mode Node comparison](../benchmark/optimization/results/20261201-a64-native-profiles/node/README.md)

The Windows SMP-off native comparison preserved all seven PE sections after normalizing debug metadata, including in the final integrated build. The `.text` section SHA-256 starts `37a95ca453bf`. The SMP-off instruction and MMU tests both passed. The integrated Windows ARM-only build used 2,874,630 bytes of native text and the dual AArch64/i386 build used 5,611,302 bytes against the 6,291,456-byte combined budget. The dual native suite passed 3/3 and the dual managed suite passed 313/313. An integrated interpreter run also produced both expected Zstd `cc1` assemblies with the bounded resolver enabled by default.

The final integrated build's six-pair pinned solo SHA recheck measured a median 0.33% reduction in wall time. The range was 1.54% faster to 3.55% slower. All outputs matched. The PE comparison, native suite, compiler smoke check and solo timings are in the `windows-production-baked-*` experiment artifacts.

## One Podish instance versus four independent instances on Windows

The same frozen ARM-only Windows release (`c5f19eab…`) and GCC 13 `-O3` interpreter command compiled the Zstd 1.5.7 `fse_compress.c` translation unit. All jobs compiled the same read-only 1,004,354-byte preprocessed input with SHA-256 starting `0a424d43e5d4`. Every assembly matched `c8b98c30ea809a02aaa9333748e93193087822be3ff282e48c9912d9a14cee67`.

The Ryzen AI MAX PRO 390 host ran the test on logical processors 0, 2, 4 and 6, one thread from each of four physical cores in one L3 group. A single task used one of those CPUs. The four separate single-vCPU processes each inherited a different single-core mask. The single four-vCPU process inherited the combined mask so Windows could migrate its threads within those cores. Two independently warmed sets contained one run in each order. Values show the median and full range of the four measured runs per configuration.

| Configuration | Compiler window, seconds | Whole CLI, seconds | Individual job duration, seconds |
| --- | ---: | ---: | ---: |
| One one-vCPU CLI, one compiler job | 5.949 (5.912–6.148) | 6.755 (6.736–6.944) | 5.912–6.148 |
| One four-vCPU CLI, four compiler jobs | 7.879 (7.853–8.308) | 8.689 (8.651–9.125) | 7.261–8.308 |
| Four one-vCPU CLIs, one compiler job each | 6.126 (6.037–6.176) | 7.021 (6.971–7.159) | 5.935–6.150 |

The compiler window starts at the first guest shell's timestamp immediately before `cc1` and ends at the last timestamp immediately after it. The outer wall timer also includes CLI startup, guest shell setup, SHA calculation and teardown. Compiler start skew stayed below 26 ms in the measured four-job runs. The whole-CLI time for the independent configuration spans the life of all four processes, whose startup and teardown can overlap. They use separate in-process schedulers and caches while reading the same pinned data and OCI files through the host cache. The guest compiler window retains each compiler's own guest startup and faults. The single-instance window was 1.272–1.355× as long as the independent one within matched trials. Four independent jobs lengthened the compiler window by 0.45–3.49% relative to one job.

Windows `GetProcessTimes` sums process user and kernel FILETIME, divided by 10,000,000 for seconds. It covers the whole lifetime of each launched CLI process. The scheduler creates vCPU worker threads within that process. A process-tree snapshot of the independent warmup showed four direct CLI children under the launcher and no further host processes beneath them. The clock reported 6.297–6.641 CPU-seconds for the single job and 25.547–26.031 summed CPU-seconds for four independent processes. The SMP reading varied from 1.734 to 8.422 seconds despite nearly identical guest times. Selected-core busy ticks also varied unexpectedly. Those two tick counters leave SMP CPU-seconds unresolved. Summed `QueryProcessCycleTime` was much steadier and measured 90.286/90.769 billion process cycles in the two SMP runs with cross-checks, versus 87.672/88.112 billion for independent processes, a roughly 3% difference. Process cycles and wall time remain separate measures. The raw logs, source and controls are in `artifacts/aarch64-smp-cold-read/windows-cc1-process-scaling*` and `podish-windows-cc1-process-scaling.py`.

A scratch-only managed trace used the identical release native DLL. In its 7.797 s compiler window, full rounds without a stop request took 6.199 s. Selected lanes that finished before the last peer accumulated 1.097 vCPU-seconds of wait, 4.42% of full-round capacity. Full rounds with a stop request took 0.883 s and accumulated 0.252 vCPU-seconds of that wait. Another 0.675 s fell outside traced parallel rounds. The actual per-job times were 7.243–7.797 s, so this trace shows a last-job tail as well as waits within rounds. Measured idle capacity is a partial account of the same-instance slowdown.

The unpinned trace observed a different logical CPU after the previous round on 2,045 of 21,900 lane entries in normal full rounds. CPU numbers differed between entry and exit on 22 of those slices. Assigning each vCPU thread its own core within the same process affinity mask eliminated observed migration. With tracing off, pinning changed the two matched compiler windows from 7.917 to 7.435 s and from 7.733 to 7.422 s. The warmup comparison went from 8.220 to 9.235 s. With tracing on, the slowest job went from 7.797 to 7.486 s and the per-job spread narrowed from 0.554 to 0.158 s. Normal full-round early waiting fell to 0.923 vCPU-seconds. The corresponding wait in full requested rounds rose to 0.561 vCPU-seconds. These observations link part of the gap to host CPU placement on this workload. Trace data and scripts are in `artifacts/aarch64-smp-cold-read/windows-cc1-process-scaling-rounds`.

A second scratch control called `SetThreadIdealProcessorEx` once per worker lane. It used only a soft preference and left the owner and allowed affinity alone. With the fixed four-core mask and tracing off, the two matched runs improved from 8.441 to 8.138 s and 9.283 to 9.137 s. The extra unconstrained-affinity comparison went from 7.199 to 7.504 s. In the traced masked pair, between-round CPU changes fell from 4,523/20,792 to 2,564/20,744 lane entries, while normal full-round early waiting increased from 1.830 to 1.946 vCPU-seconds. All hashes matched. The release keeps the host's normal thread scheduling. The soft preference traces and samples are in `artifacts/aarch64-smp-cold-read/windows-cc1-process-scaling-ideal`.
