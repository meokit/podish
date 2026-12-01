# GCC 13.5 on Apple M5 Max

The same GCC `cc1` AArch64 ELF compiled the same `deflate.i` in OrbStack Linux and in macOS Podish. The direct call used one guest CPU, `-quiet -fpreprocessed -O3 -frandom-seed=deflate`, and a fresh output directory. The zlib 1.3.1 build used `make -j4 libz.a` with four guest CPUs in both arms. Linux used VM-local tmpfs and `taskset`. Podish used the delivery package from `cf4ee31e`, the 3 MiB baking preset, and default region JIT. Output assembly, the zlib archive, and the zlib round-trip checks matched. [Fixture preparation and previous paired results](../../20261201-a64-native-gap/README.md)

| Artifact | SHA-256 |
| --- | --- |
| `cc1` | `c06cd58cc8b785ed1741862df5ea47b6cf10f55a452795143cb0d09bcc2eabe3` |
| `deflate.i` | `c39752f7224289931821063c09a0c87d68c3234e33e709d5c6f1a38bd17dba0b` |
| `deflate-1.s` | `2c84254f7c04026567dc614742fdeeac42a787c9c7b5065a250841628b81f1e9` |
| `libz.a` | `5667f830a5b2c3827ee0393f736a8dac4f93ca22ba00a4f2782fe964d18f118d` |
| Frozen Podish `libfibercpu.dylib` | `eeafbb81981beda6ad4a180741234a5a715701897587aaa2b993fff05f9a14db` |

The previous direct check took 0.266 s on Linux and 5.524 s in Podish, a 20.77× gap through assembly emission. In this session, the unprofiled zlib `make` window took 0.276 s on Linux and 9.801 s in Podish, a 35.51× gap. The complete CLI invocations took 0.564 s and 16.768 s respectively. The build window starts after configuration and ends before archive verification and self-tests. [Previous direct check](../../20261201-a64-native-gap/jit-attribution.json) · [Current checks and measurements](measurements.json)

## Native Linux and macOS profiles

The native `perf` wrapper expected an OrbStack kernel-specific package. Running the installed `/usr/lib/linux-tools/6.8.0-151-generic/perf` directly supported `cpu-clock:u` at 997 Hz. The VM reported the `cycles` and `instructions` events as unsupported. Twelve direct `cc1` runs produced 2,699 user-mode observations. The executable accounted for 2,561 observations and libc for 138. The full native zlib invocation yielded 1,216 observations, of which 1,165 (95.8%) belonged to `cc1` processes, including the compiler work in configuration and verification. Linux reported 1.014 s of user time and 0.042 s of system time in the profiled `make` window. [Profile counts](profile.json)

| macOS stack category | `cc1` observations | zlib `-j4` observations |
| --- | ---: | ---: |
| Guest execution threads inside AArch64 dispatch | 2,392 | 15,345 |
| Guest execution threads outside dispatch | 432 | 3,374 |
| Guest execution threads in condition or semaphore wait | 0 | 1,605 |
| LLVM workers inside IR optimization | 1,495 | 3,301 |
| LLVM workers inside machine code generation | 1,303 | 2,287 |
| LLVM workers elsewhere outside waits | 411 | 791 |
| LLVM workers in condition or semaphore wait | 2,439 | 3,783 |
| GVN inclusive inside IR optimization | 614 | 1,435 |

macOS `sample` collected 2,824 observations per thread during a four-second direct `cc1` window and 5,081 per thread during an eight-second zlib window. The direct capture began 0.62 s after launch. The full build capture began 3.8 s after launch and also recorded the scheduler trace. Both used a 1 ms requested interval. Snapshots include parked threads and measure visible stack occupancy. Generated code without unwind metadata can appear outside the dispatcher or in unresolved frames. [Stack counts and classifier](profile.json) · [Summarizer](summarize.py)

The worker trace recorded 5.752 CPU seconds in the direct run, which took 5.518 s through assembly output. It published 283 regions. The full build invocation used 18.142 worker CPU seconds and published 1,081 regions across the configuration, compilation and verification processes. A native program counter on a published page was common in both profiles. In the direct call, 1,353 of 2,561 native main-ELF samples (52.8%) were on pages where the Podish trace recorded at least one publication. In the full build, the count was 563 of 1,092 (51.6%). A page publication covers selected members and can occur after the original execution. Dynamic generated coverage requires separate retired-instruction counts. [Page-level observations](profile.json)

The largest visible LLVM IR cost was GVN, with 41.1% and 43.5% of the two IR sample sets respectively. `getNonLocalPointerDepFromBB` and `BasicAAResult::alias` were prominent under its nonlocal load analysis. The guest dispatcher was active throughout the work window, with decoded load/store and baked branch handlers among its hottest leaves. The worker CPU and vCPU work overlap, so removing an LLVM CPU second has an indirect effect on wall time through host contention and the time at which code becomes usable. [LLVM 21.1.8 O2 pass placement](https://github.com/llvm/llvm-project/blob/llvmorg-21.1.8/llvm/lib/Passes/PassBuilderPipelines.cpp#L663-L676)

## Guest functions, generated coverage, and syscalls

The [diagnostic patch](diagnostics.patch) adds separate guest PC and retirement experiments to `cf4ee31e`, with the 96-instruction region ceiling. The PC experiment samples `CLOCK_THREAD_CPUTIME_ID` at the existing AArch64 cooperative poll. Jitter schedules each observation about 0.75–1.27 ms of host thread CPU time after the previous one. The recorded PC is the next guest instruction at the poll boundary. Linux `perf` samples the interrupted user instruction. `cc1` is `ET_EXEC`, so both streams use the same absolute `.text` addresses. Symbol resolution uses sized entries from `.dynsym`, with unresolved code counted in the denominators. The direct run had 2,540 Linux and 5,067 Podish samples inside that text range. [Matched guest PCs and ELF symbol counts](profile.json)

| Direct `cc1` function | Linux samples | Podish samples | Podish / Linux share of main ELF samples |
| --- | ---: | ---: | ---: |
| `wi::force_to_size` | 10 | 85 | 4.26× |
| `tree_strip_nop_conversions` | 13 | 50 | 1.93× |
| `get_ref_base_and_extent` | 24 | 95 | 1.98× |
| `ggc_internal_alloc` | 25 | 60 | 1.20× |
| `constrain_operands` | 28 | 61 | 1.09× |
| `bitmap_set_bit` | 91 | 71 | 0.39× |

Large relative shifts occur amid small native sample counts, especially for `wi::force_to_size`. The sampling boundary differs across the two methods, so the ratios describe concentration within each profile. In the full zlib invocation, the same functions appeared again. There were 585 Podish samples in `wi::force_to_size`, 564 in `ggc_internal_alloc`, 560 in `bitmap_set_bit`, 394 in `constrain_operands`, and 392 in `_cpp_lex_direct` among 35,037 main-ELF samples. This spread places much of the cost in the compiler's own optimizer, allocator and operand handling. [Full symbol pairs](profile.json)

| Attribution | Direct `cc1` invocation | Full zlib `-j4` invocation |
| --- | ---: | ---: |
| All retired guest instructions | 3.776 billion | 19.317 billion |
| Generated retired guest instructions | 895.1 million | 1,554.9 million |
| Generated fraction | 23.70% | 8.05% |
| Multimember LLVM recipes compiled | 223 | 498 |
| Multimember recipe hits | 0 | 233 |
| Canceled multimember compilations | 5 | 77 |
| LLVM prepare, code generation, and linking | 5.829 CPU s | 16.095 CPU s |
| Guest syscalls entering the native hook | 999 | 98,363 |
| Synchronous syscall hook | 0.197 CPU s | 0.421 CPU s |

Generated counts include both single-member and multimember code. Each diagnostic covers the whole CLI run, including setup and checks, and both diagnostics verified the expected output. The syscall timer measures host thread CPU while the native interrupt hook runs. Deferred I/O, scheduler work and later completions can run outside that interval. The direct compiler call spent several CPU seconds on guest execution and on LLVM with overlapping workers. The full build had an even greater share of interpreted instructions. [Retirement and syscall data](profile.json)

## GCC phase timing

The frozen Podish package's `-ftime-report` failed after approximately 0.074 s, with the interpreter and default region mode delivering `SIGILL` at the same guest PC. GNU `objdump` decodes word `0x4fc29000` at `0xc9add8` as `fmul v0.2d, v0.2d, v2.d[0]`. GCC's `times@plt` call precedes the vector multiplication used to convert tick counts. The baseline profiles used the unmodified `cc1` command without the timing flag. [GCC 13.5 time variable collection](https://github.com/gcc-mirror/gcc/blob/releases/gcc-13.5.0/gcc/timevar.cc#L194-L224)

A separate native library rebuild added AArch64 vector FMUL by element. The complete macOS CTest suite passed 15/15, including the AArch64 hardware differential. The same `cc1` and `deflate.i` passed three alternating `-ftime-report` pairs with the expected assembly digest and GCC's reported `27M` total GGC allocation in both arms. The new library was used for phase timing only. [Six phase reports and library identity](phases.json)

| `-ftime-report` wall time, median of three | Linux seconds | Podish seconds | Ratio |
| --- | ---: | ---: | ---: |
| Total | 0.28 | 5.75 | 20.54× |
| Phase setup | 0.00 | 0.04 | Below timer resolution |
| Phase parsing | 0.02 | 0.22 | 11.00× |
| Phase optimization and generation | 0.25 | 5.49 | 21.96× |
| Callgraph function expansion | 0.23 | 4.90 | 21.30× |
| Callgraph IPA passes | 0.02 | 0.52 | 26.00× |
| Dominator optimization | 0.03 | 0.42 | 14.00× |
| RTL combiner | 0.01 | 0.36 | 36.00× |
| Instruction scheduling | 0.01 | 0.32 | 32.00× |
| Integrated register allocation | 0.01 | 0.15 | 15.00× |

Optimization and generation accounted for about 96% of the extra wall time based on the median phase counters. The expansion, IPA and individual pass lines cover work within the three top-level phases. GCC reports time at a 10 ms granularity, so individual pass ratios with one or two native ticks are approximate. The full same-ELF comparison, relative guest symbol weights and LLVM host samples all point to work across the optimizer and code generator. [Per-run user, system and wall counters](phases.json)

## LLVM pipeline experiments

An isolated build tested default O2 with only GVN removed, and a small function pipeline using SROA, EarlyCSE with MemorySSA, InstCombine, SimplifyCFG, LICM and ADCE. Both kept AArch64 region GPR promotion. The same direct fixture also tested the existing O1 and O0 CLI options, which use the custom-pipeline path and change the GPR promotion choice. The first custom pipeline used bare `instcombine` and aborted at LLVM's one-iteration fixpoint check. The corrected candidate used `instcombine<max-iterations=1000>` and produced the expected assembly and zlib output. [Scratch patch](pipeline-screen.patch) · [Paired observations](pipeline-screen.json)

| Pipeline arm | Direct `cc1` paired elapsed change | zlib `make -j4` paired elapsed change |
| --- | ---: | ---: |
| O2 with GVN omitted | −1.68% [−2.03%, −1.33%] | +0.49% [+0.26%, +0.71%] |
| Small function pipeline | −1.14% [−1.27%, −1.02%] | −0.67% [−1.08%, −0.26%] |
| CLI O1 | −0.56% [−0.81%, −0.31%] | — |
| CLI O0 | +5.53% [+3.91%, +7.15%] | — |

Each row uses the median of two opposite-order comparisons with the O2 control in the same experimental binary. The original delivery binary's direct work time was 5.534 s, compared with 5.513 s for the experimental control. The direct gains and full-build observations were too small or inconsistent to change the default pipeline.

## Queue capacity and recipe reuse

The default two workers get one CPU second of queue credit per elapsed second after the initial burst. Four workers double the refill and increase pending capacity. Two opposite-order unprofiled pairs on the M5 Max on AC power showed that the direct `cc1` call benefited modestly from more workers, while the four-vCPU zlib build took longer. A higher hot threshold delayed promotion without improving the direct call. Each arm verified the same assembly or archive and the zlib self-tests passed. [Queue implementation](../../../../../libfibercpu/src/jit/llvm_block_jit.cpp) · [Paired measurements](measurements.json)

| Queue knob | Direct `cc1` elapsed change | zlib `make -j4` elapsed change |
| --- | ---: | ---: |
| Four LLVM workers | −3.50% [−3.79%, −3.21%] | +7.47% [+6.71%, +8.23%] |
| Hot threshold 256 | +0.52% [+0.27%, +0.78%] | — |

Separate retirement runs show what the wider queue changed. The direct call's generated coverage rose from 23.70% to 34.47% and preparation, code generation and linking rose from 5.829 to 11.177 CPU seconds. The full build's coverage rose from 8.05% to 13.97% as LLVM CPU rose from 16.095 to 32.800 seconds. The four-worker full build regressed despite generating more coverage. The default worker count and threshold remain in place. [Coverage and LLVM CPU counters](profile.json)

A second experiment launched three fresh `cc1` guest processes sequentially in a single Podish CLI. Native elapsed times were 0.245, 0.237 and 0.236 s. Podish took 5.605, 5.344 and 5.338 s. The mean of rounds two and three took 4.71% less time than the first Podish round and 3.47% less time in Linux. A separate instrumented triple recorded 231 multimember recipe hits and 608 new multimember recipes, with 27.62% generated coverage and 16.939 LLVM CPU seconds in total. In the ordinary zlib build the 233 hits were 31.9% of successful multimember lookups. [Per-round timings](measurements.json) · [Recipe counters](profile.json)

## Shared-safe AArch64 dispatch cross-check

The Node investigation re-enabled the existing shared-safe baked interpreter handlers in cooperative AArch64 region mode. Its isolated candidate also improved GCC's four-vCPU zlib build. The two opposite-order pairs moved the `make -j4 libz.a` window from 9.833 to 9.490 s and from 9.713 to 9.340 s. Median paired elapsed change was −3.67% [−3.84%, −3.49%] for `make`, and −2.83% for the complete CLI invocation. The archive digest and self-tests passed in all four runs. [Cross-check measurements and library identities](measurements.json) · [Shared-safe dispatch change](../node/README.md#shared-safe-interpreter-fallback-in-region-mode)

## Reproduction

Stage the pinned GCC Bookworm ARM64 root in OrbStack and the corresponding GCC image in the Podish store. Use the frozen zlib archive, the same chroot and CPU affinity, and a fresh Podish CLI process for each cold arm. Copy `cc1-phases.sh` to the GCC chroot's `/benchmark` and to the Podish store's `podish-native-gap-input` directory. In the native chroot, run `bash /benchmark/cc1-phases.sh prepare /benchmark/zlib-1.3.1.tar.gz /benchmark/deflate.i` once. Copy that exact `deflate.i` to the same Podish bind directory. The measurements file records the input, executable and output checksums. [Image staging instructions](../../20261201-a64-native-gap/README.md#reproduction) · [Fixture helper](cc1-phases.sh) · [Checksums](measurements.json)

On the OrbStack side, run the real `perf` binary from the installed Linux tools package as shown below. Use `nm -D -S -C --defined-only` and `readelf -W -S` on the exact `cc1` from the same chroot to produce `native-cc1-dynsym.txt` and `native-cc1-sections.txt`. For the full build, substitute the four-CPU chroot command generated by `command_for("zlib-j4")` in the application runner. [Application runner](../../../../../tests/aarch64/native-gap-apps.py)

```sh
sudo "$PERF" record -F 997 -e cpu-clock:u -o cc1.data -- \
  taskset -c 0 chroot "$VM_GCC_ROOT" /bin/bash -ec '
    for i in {1..12}; do
      "$1" -quiet -fpreprocessed /benchmark/deflate.i -O3 \
        -frandom-seed=deflate -o /tmp/deflate-profile.s
    done
    sha256sum /tmp/deflate-profile.s
  ' gcc-profile /usr/local/libexec/gcc/aarch64-linux-gnu/13.5.0/cc1
sudo "$PERF" script -i cc1.data -F comm,pid,tid,time,event,ip,sym,dso,period \
  > native-cc1-perf-samples.txt
```

Use macOS `sample DOTNET_PID 4 1 -file podish-cc1.sample` for the direct call and `sample DOTNET_PID 8 1 -file podish-zlib.sample` for the build. Capture `cc1-scheduler.csv` and `zlib-scheduler.csv` with `FIBERCPU_LLVM_JIT_SCHEDULER_TRACE` in separate CLI runs when measuring elapsed-time comparisons. Run GCC phase reports with `CC1_TIME_REPORT=1` in the guest environment and the FMUL-capable Podish package. A CPU clock measurement becomes a guest PC at the next cooperative boundary in the diagnostic build. [Native build presets](../../../../../docs/build-presets.md)

For the diagnostic build, apply `diagnostics.patch` to `cf4ee31e` in a separate source tree and build the native library with the same 3 MiB LLVM Release configuration. Put the rebuilt library in a copy of the delivery CLI package. Run the runner with `--profile guest-pc` and again with `--profile retired`. Rename the resulting `<workload>-default-trial0.csv` files to `cc1-guest-pc.csv`, `zlib-guest-pc.csv`, `cc1-retired.csv` and `zlib-retired.csv` as appropriate. Use `native-zlib-perf-samples.txt` for the full native profile, then run the summarizer on the directory containing those profiles, the symbol data and the macOS traces. The pipeline experiment uses `pipeline-screen.patch` in its own clean source tree. [Runner](run-pipeline.py) · [Summarizer](summarize.py)

```sh
python3 run-pipeline.py --repo "$REPO" --dotnet "$DOTNET" --store "$STORE" \
  --cli "$DIAGNOSTIC_CLI" --workloads cc1 zlib-j4 --variants default \
  --warmup 0 --pairs 1 --profile guest-pc --profile-dir profiles --output pc.json

python3 summarize.py "$CAPTURE_DIR" profile.json
```
