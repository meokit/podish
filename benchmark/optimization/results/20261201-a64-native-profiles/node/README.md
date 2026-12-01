# Node.js on the M5 Max

The macOS arm runs `cf4ee31e` with default AArch64 LLVM region JIT, two compiler workers and a 96-instruction region limit. The Linux arm executes the same AArch64 ELF and input on the same Apple M5 Max in OrbStack. The Linux process is pinned to one vCPU for minification and four for the worker workloads. The matching Podish runs configure one and four guest vCPUs. Minification uses the frozen Node 14.21.3 binary, and the worker fixtures use the Node 16.20.2 image. ELF and fixture hashes matched across the two systems. [Baseline setup](../../20261201-a64-native-gap/README.md) · [Identity checks](identities.txt)

`phase` preserves the frozen Terser input and minification options, and checks SHA-256 `271d6d2918f7dd64273be432df8b0870b7f5116c3824492e693b43617ef5536a` for generated JavaScript. The 80-round steady probe checks the same digest and covers rounds 9–80 with an in-process timer. The async and 64 MiB worker probes use the staged fixtures from `native-gap-apps.py`, including the real concurrent optimization flags, output checksums and 64 MiB start gate. [Fixture staging and acceptance](../../../../../tests/aarch64/native-gap-apps.py)

## Cold minification

An uninstrumented run of the phase fixture reproduced the earlier startup and execution gap. Intervals use Node's elapsed clock relative to process startup. The launch measurement also includes the CLI or `taskset`/`chroot` wrapper and teardown.

| Interval | Native Linux | Podish default region | Podish / native |
| --- | ---: | ---: | ---: |
| Node start to JavaScript entry | 20.45 ms | 390.22 ms | 19.08× |
| JavaScript entry to module readiness | 28.84 ms | 691.85 ms | 23.99× |
| Module readiness to first minification | 11.02 ms | 298.84 ms | 27.12× |
| Launch | 65.53 ms | 1,950.39 ms | 29.76× |

Startup through module readiness accounted for 78% of the 1.381 s through first minification inside Podish Node. In the previous frozen two-call Bash batches, the median measured slowdown was 26.79×. The single phase probe verifies the timing split with direct process instrumentation. [Previous timing pairs](../../20261201-a64-native-gap/measurements.json)

Native `perf` took 2,391 user-clock samples across 48 fresh frozen minification processes with zero lost samples. The largest native leaf symbols were `v8::internal::Scanner::Next()` (225, 9.41%) and the UTF-16 identifier scan (111, 4.64%). Two line-ending calculations together had 142 samples (5.93%). Native V8 timeline pairs the broader cost with nearly the same amount of frontend activity in Podish. `V8.ParseProgram` had 193 native events totaling 20.14 ms and 195 Podish events totaling 333.18 ms. `V8.CompileIgnition` had 1,674 events totaling 6.08 ms and 1,689 totaling 147.43 ms. The `V8.CompileCode` event totals were 37.85 vs 746.85 ms. These inclusive events can nest and overlap across threads. V8 reported six GC pauses on each arm, with individual pause durations totaling 2.1 vs 23.9 ms. [Perf and timeline counts](profiles.json)

The 80-round V8 CPU profile showed `Terser minify` in 209 of 280 native isolate samples and 1,969 of 2,415 Podish isolate samples. The record also preserves sample timestamps, which vary around the requested 1 ms interval. In the separate phase timer in those invocations, rounds 9–80 took 248.2 ms vs 4,612.9 ms (18.59×), including the overhead of V8 CPU profiling. Native 80-round `perf` adds V8 property access, interpreter entry and TurboFan graph reduction to the hotspots. [Per-isolate and native profiles](profiles.json)

## Concurrent compilation and 64 MiB worker work

Both async timeline runs completed two concurrent `smpHot` optimizations with the same checksum. The two `V8.OptimizeBackground` events summed to 0.492 ms in Linux and 53.317 ms in Podish. V8's summed `V8.ParseProgram` interval covered 208 events on each arm and grew from 21.89 to 456.68 ms. `V8.CompileCode` was nearly equal in count (1,233 vs 1,234) and grew from 39.82 to 959.67 ms of summed event duration. Native `perf` found `Cr_z_inflate_fast`, line-ending calculation and `Scanner::Next` leading the sampled user CPU across short async processes. The frontend and isolate startup are larger measured phases than background TurboFan, even though background TurboFan itself was far slower. [Async trace and perf observations](profiles.json)

The 64 MiB native worker profile yielded 12,255 user-clock samples over eight invocations with zero lost samples. `longest_match` accounted for 44.15%, `deflate_slow` 14.98%, `inflate_fast` 5.94%, and `compress_block` 3.24%. The matched V8 worker-isolate profiles put 1,060 of 1,445 native samples (73.4%) and 2,208 of 3,430 Podish samples (64.4%) under the synchronous zlib binding. The latter captures the guest call stack while it executes the native guest library. The isolate sample totals exclude the idle-heavy main thread. In the separate timeline runs, both arms emitted 12 background optimization events across all V8 functions and 32 GC pause reports. Summed background optimization event time was 16.0 vs 403.4 ms, and summed GC pauses were 15.0 vs 161.7 ms. The guest work windows for those runs were 0.367 s and 2.713 s. Optimization and GC durations can overlap across V8 threads and isolates. [Worker CPU profiles, timeline and work-window records](profiles.json)

The one-vCPU and four-vCPU single-spot work intervals were 1.379 and 0.369 s on Linux, and 7.290 and 2.651 s under Podish. On this spot, one-to-four-vCPU speedup was 3.73× on Linux and 2.75× under Podish. The one-vCPU comparison retains four workers sharing a vCPU on both systems. The four-vCPU slowdown combines higher per-work execution cost with weaker scaling. [Wall and checksum records](profiles.json)

## Podish host attribution

macOS `sample` used a requested 1 ms interval. Its wall-clock thread samples include parked threads. The counts below exclude obvious wait or kernel leaves, such as idle condition variables and the runtime polling threads. They retain managed spin samples and unresolved host stacks. A host leaf share describes this sampled population. It is independent of the VM user-clock and V8 isolate sample clocks.

| Workload | Retained host samples | In interpreter and dispatch under named native frames | In LLVM compiler stacks |
| --- | ---: | ---: | ---: |
| Cold Terser, ten fresh processes in one CLI | 18,111 | 6,281 | 9,395 |
| Terser steady probe | 6,087 | 2,053 | 3,155 |
| Async TurboFan, four fresh processes in one CLI | 10,943 | 4,786 | 4,699 |
| 64 MiB workers | 11,581 | 4,321 | 3,140 |

Cold Podish leaves include `DecodeFields`, the generic memory replay handler, and the threaded load/store handlers. The compiler samples include LLVM alias/dependence analysis under GVN, instruction selection and register allocation. The 64 MiB active vCPU samples show sizeable shared-mode load/store interpreter work, as well as anonymous host-PC clusters. Separately the default-mode scheduler trace verifies LLVM regions are installed and entered, including parallel entry for both worker fixtures. Compiler worker time is summed independently across compiler threads. The traces observed 47 installations and 1.596 CPU s for cold minification, 34 and 1.465 CPU s for async V8, and 364 and 6.463 CPU s for the 64 MiB work. The latter trace took 4.925 s for the worker work window, so it represents an instrumented execution with a different profile from the 2.651 s wall spot. [Host leaf and scheduler samples](profiles.json)

A second 64 MiB host sample matched anonymous addresses to the uniquely sized 128 MiB Podish executable arena in a concurrent `vmmap` snapshot. Of 11,494 retained host sample leaves, 1,563 fell in that arena, 5,261 fell in named interpreter or dispatch frames, and 2,880 fell in LLVM compilation. The latest rebuilt diagnostic package also counted retired guest instructions. It observed generated code for 16.1% of 714.4 million instructions in the cold phase run and 78.9% of 20.278 billion in the full 64 MiB invocation, combining region and exact fallback. Retirement and host leaf observations use different denominators. [Host mappings and diagnostic counts](profiles.json)

The diagnostic package separately sampled the current guest PC at a cooperative checkpoint after a randomized thread CPU interval. ELF symbolization found `Scanner::Next` at 121 of 1,325 cold guest observations and the UTF-16 identifier scan at 62. The long worker profile found `longest_match` at 5,133 of 16,152 guest observations and `deflate_slow` at 1,811. Samples beyond the fixed executable text remain unresolved. Native `perf` and guest PC sampling agree on these leading C++ functions even though their sample clocks and opportunities differ. [Guest PC and ELF-symbol counts](profiles.json)

Within the cold guest profile, the most frequently sampled PC was `0xfb2238` (41 observations), the entry to the `Scanner::Next` token switch jump table. The ELF uses `adrp`, `add`, a scaled `ldrh`, `adr`, `add` and `br` there. In the UTF-16 scan, the PCs `0xfa70e4` and `0xfa7160` had 16 and 13 observations and enter repeated pointer loads, byte stores and dependent character checks. The checkpoint opportunity favors block boundaries. The next targeted test is to count region and interpreter link hits by scanner switch source and target and tie any remaining replay to the dependent memory accesses in this parse window. The global indirect-cache search and the baked-table lookup experiment below provide weak support for changing their sizes. [Selected machine instructions](scanner-assembly.txt) · [Perl indirect-cache results](../perl/README.md)

An initial compiler screen used the existing `LlvmPipeline` override without changing the default region mode. The O1 spots passed their checks, with small and mixed elapsed changes against the original default. The explicit `function(sroa,early-cse,instcombine,simplifycfg,sroa,early-cse,instcombine,simplifycfg)` pipeline failed all three Node checks. LLVM 21.1.8 reported `Instruction Combining on FiberArmJitPage_*_body did not reach a fixpoint after 1 iterations`. The async log also contained a signal in LLVM SelectionDAG on another worker, whose relation to the concurrent fatal error is unresolved. The failed runs contribute error evidence only. [Smoke timings and failure excerpts](profiles.json)

## Shared-safe interpreter fallback in region mode

Region mode now selects the existing bounded shared-safe baked handlers in cooperative shared slices. Those handlers optimize the generic shared-memory interpreter path seen in the 64 MiB host samples. Region capture retains the original instructions and decoded slot widths, and compiled replay can return to the baked handler at the current slot. Existing shared TLB and atomic-transfer rules apply. LLVM exact compilation uses the generic shared resolver. [Isolated source patch](shared-baked-region.patch)

The control is a new native build from the pinned source archive with the delivery package's managed assemblies. The candidate reuses that build's objects and replaces only `aarch64_engine.cpp.o` before linking. Both used one warmup and three alternating measured pairs per workload. Elapsed changes below use the median of the per-pair ratios. All runs verified the outputs. Every measured async invocation completed two concurrent TurboFan optimizations. [Per-trial results and library digests](baked-region-ab.json)

| Workload and interval | Control median | Candidate median | Paired elapsed change and range |
| --- | ---: | ---: | ---: |
| 64 MiB workers, gate through all results | 2.799 s | 2.732 s | −4.33% [−5.56%, −2.13%] |
| 64 MiB workers, full CLI | 4.647 s | 4.530 s | −3.78% [−3.88%, −2.51%] |
| 64 MiB workers, summed process CPU | 17.945 s | 17.790 s | −2.23% [−3.27%, −0.30%] |
| Async worker launch | 1.891 s | 1.891 s | −0.01% [−3.17%, +3.28%] |
| Two frozen cold minifications, full CLI | 3.271 s | 3.271 s | −0.02% [−1.88%, +0.16%] |

The rebuilt control passed 15/15 native CTests, and the isolated candidate passed 11/11 AArch64 cases, including default region, explicit region, SMP and hardware differential. An independently instrumented candidate 64 MiB trace still executed generated code in parallel and recorded 442 region installations. In the separate retirement-counter crossover, the control and candidate retired 20.278 and 20.284 billion guest instructions, with generated coverage of 78.9% and 76.3%. The counter records 4.20 and 3.30 million compiled replay events. These values are whole-invocation observations from the instrumented binaries. The same release pair improved the zlib `make -j4 libz.a` window by a paired median of 3.67% over two opposite orders, with the archive and self-tests verified. [Coverage and acceptance](profiles.json) · [GCC cross-check](../gcc/README.md)

The rebuilt control and the earlier delivery dylib have different hashes. Two additional measurements in opposite order gave 2.857 and 2.969 s for the rebuilt control and 2.714 and 2.665 s for delivery, a +5.3% and +11.4% paired work difference. The three-arm identity check found identical CLI and `Fiberish.Core` DLL hashes and the same .NET host. Both native builds used Clang 21.1.8, Release ThinLTO, the 3 MiB baking preset and both guest SMP options. Their exported optimization configuration strings are identical, including the baking plan hashes, pin bindings and TLB size. The `__TEXT.__text` sections have the same size, 5,716,932 bytes, and the rebuilt `__TEXT.__const` has 16 bytes more. The reused delivery build tree was subsequently reconfigured, so its current CMake cache is an incomplete record of the archived dylib's link inputs. The cause of the delivery-to-rebuild work-time difference is unresolved. The paired candidate result uses the single current build as its control. [A/A records and configuration](baked-region-ab.json) · [SHA-256 checks](identities.txt)

## Generated prefix indexes

A separate candidate narrowed each generated baked-handler table with at least 128 entries to a range indexed by the high byte of its first canonical word. Full-key comparison, exact and partial selection order, longest sequence order and flag-handler selection followed the existing tables. On the 3 MiB plan, 12 eligible tables each used 514 bytes of offsets. Under a uniform draw of table entries, the ordinary scalar exact lookup narrowed from 6,329 entries to a mean bucket of 298, the ordinary exact pairs from 3,434 to 223, and the ordinary sequences from 2,600 to 148. These are static table populations. The Mac link added 796 bytes of `__TEXT.__text` and 6,208 bytes of `__TEXT.__const`. [Isolated generator patch](prefix-index.patch) · [Configuration and section sizes](baked-region-ab.json)

Both arms reused the same engine object with shared-safe region baking. The candidate replaced only the generated AArch64 baking object. Each workload has an excluded warmup and paired alternating order. Every output check matched. The generator suite passed 15/15, Windows native AArch64 SMP tests passed 3/3, and Mac AArch64 tests passed 11/11. The prototype stays in the experiment archive. Perl empty startup improved, but the frozen Perl workload took longer in all three pairs and Node cold minification stayed level. [Paired measurements and expected outputs](prefix-ab.json)

| Workload | Measured pairs | Median elapsed change and range |
| --- | ---: | ---: |
| Two frozen Node minifications, full CLI | 5 | +0.014% [−0.006%, +1.629%] |
| Node minification rounds 9–80 | 2 | +0.10% [−0.86%, +1.06%] |
| Frozen Perl aggregate | 3 | +3.23% [+0.65%, +5.45%] |
| Perl empty input and startup | 3 | −4.37% [−6.03%, −3.87%] |
| Perl resident aggregation | 3 | +0.64% [−1.23%, +10.17%] |

## Reproduction

Use the previous runner's frozen panel and Node worker staging. From the Mac copy `profile.py` and `minify-phases.cjs` together into a scratch directory. On the original machine `WORKSPACE` contains `delivery-cli`, `panel-root` and `vm.path`. `RUNTIME` contains the SDK and image store. The Linux root path is VM-local. Each output directory must be fresh.

```sh
capture() {
  python3 profile.py "$@" --workspace "$WORKSPACE" --runtime "$RUNTIME" \
    --vm-root "$(cat "$WORKSPACE/vm.path")"
}

capture native phase wall results/native-phase-smoke
capture podish phase wall results/podish-phase-smoke
capture native cold perf results/native-cold-perf --repeats 48
capture podish cold host results/podish-cold-host --repeats 10 --sample-seconds 12
capture native steady perf results/native-steady-perf --repeats 6
capture podish steady host results/podish-steady-host --sample-delay 1.8 --sample-seconds 4
capture native async perf results/native-async-perf --repeats 30
capture podish async host results/podish-async-host --repeats 4 --sample-seconds 6
capture native workers perf results/native-workers-perf --repeats 8
capture podish workers host results/podish-workers-host --sample-seconds 4
for arm in native podish; do
  for job in phase async workers; do
    capture "$arm" "$job" timeline "results/$arm-$job-timeline"
  done
  for job in steady workers; do
    capture "$arm" "$job" js "results/$arm-$job-js"
  done
  capture "$arm" workers wall "results/$arm-workers-one" --vcpus 1
done
for job in phase async workers; do
  capture podish "$job" jit "results/podish-$job-jit"
done
capture podish workers host results/podish-workers-map --sample-seconds 4 --map-delay 1.5
python3 summarize.py results/* > profiles.json
```

The packaged OrbStack `perf` executable is `/usr/lib/linux-tools/6.8.0-151-generic/perf`. Its software `cpu-clock:u` event worked at 997 Hz. The VM rejected hardware cycle and instruction events during the shared preflight. Wrapper, profiler, loader, and sampled thread overhead vary between the instruments, so compare sample counts within each instrument and phases within their specific timing windows. [Runner](profile.py) · [Reducer](summarize.py) · [Observed counts and checks](profiles.json)

For the patched A/B packages, create an archive of the pinned checkout with `git archive --format=tar.gz cf4ee31e libfibercpu benchmark/decode tests/aarch64 scripts cmake`. From the Mac scratch directory run the following. The shared baked candidate links a replacement object and staged copies of the same managed files. The script measures three pairs after one warmup pair.

```sh
sh build-baseline.sh "$ARCHIVE" "$WORKSPACE" "$RUNTIME" "$PWD/clean"
python3 build-variant.py "$PWD/clean/source" "$PWD/clean/build" "$PWD/clean/cli" "$PWD/candidate"
sh run-shared-baked-ab.sh "$WORKSPACE" "$RUNTIME" \
  "$PWD/clean/cli/Podish.Cli.dll" "$PWD/candidate/cli/Podish.Cli.dll" "$PWD/timed" 3
python3 build-variant.py "$PWD/clean/source" "$PWD/clean/build" "$PWD/candidate/cli" "$PWD/prefix" \
  --resolver-patch "$PWD/prefix-index.patch" --reuse-engine "$PWD/candidate/aarch64_engine.cpp.o"
for spec in cold:5 steady:2; do
  job=${spec%:*}
  PODISH_NODE_AB_WORKLOADS=$job sh run-shared-baked-ab.sh "$WORKSPACE" "$RUNTIME" \
    "$PWD/candidate/cli/Podish.Cli.dll" "$PWD/prefix/cli/Podish.Cli.dll" "$PWD/prefix-$job" "${spec#*:}"
done
```

For the diagnostic native build, apply the retirement and guest-PC patches reused from the GCC run. Its two traces enable `FIBERCPU_ARM_JIT_PROFILE` and `FIBERCPU_GCC_GUEST_PROFILE` on the same executable. For the candidate diagnostic package, relink the same diagnostic engine with the shared baked change before the indicated command.

```sh
capture podish phase engine results/podish-phase-engine --guest-pc --cli "$DIAGNOSTIC_CLI"
capture podish workers engine results/podish-workers-engine --guest-pc --cli "$DIAGNOSTIC_CLI"
capture podish workers engine results/candidate-workers-engine --guest-pc --cli "$DIAGNOSTIC_CANDIDATE_CLI"
llvm-readelf -W -h -l "$ELF" > elf.headers
llvm-nm -S -n --demangle --defined-only "$ELF" > elf.symbols
python3 guest-symbolize.py elf.headers elf.symbols results/podish-workers-engine/guest-pc.csv \
  > results/podish-workers-engine/guest-symbols.json
```
