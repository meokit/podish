# Where AArch64 region JIT loses time

All three comparisons use the same AArch64 Linux program and input on one Apple M5 Max. The native process runs in OrbStack. Podish runs the ELF on macOS, using the default region JIT from `cf4ee31e`. Timed comparisons and diagnostic builds ran separately. Guest work intervals, full CLI wall time, active CPU samples and summed compiler thread CPU answer different questions. The three investigations include the fixture identities, profile clocks and output checks. [GCC](gcc/README.md) · [Node](node/README.md) · [Perl](perl/README.md) · [Frozen workload panel](../20261201-a64-native-gap/README.md)

| Work interval | Native Linux | Podish | Observation |
| --- | ---: | ---: | --- |
| GCC, one preprocessed translation unit through assembly | 0.266 s | 5.524 s | The 20.77× gap survives removal of Make, the driver and the assembler. |
| zlib, four-job Make window | 0.276 s | 9.801 s | Native `cc1` processes accounted for 95.8% of user CPU samples over the full invocation. |
| Node, entry to Terser ready | 28.84 ms | 691.85 ms | Loading and compiling the module already costs 24.0×. |
| Node, first minification after readiness | 11.02 ms | 298.84 ms | The same minification produced the same JavaScript digest. |
| Node, 64 MiB shared-worker work at four vCPUs | 0.369 s | 2.651 s | A one-vCPU control took 1.379 s and 7.290 s respectively with the same four workers. |
| Perl, fresh interpreter on the frozen input | 10.25 ms | 305.83 ms | The corresponding Podish interpreter-only run took 277.17 ms. |
| Perl, 32 passes over the input in one process | 0.298 s | 4.727 s | Keeping the process alive narrowed the slowdown to 15.9×. |

For GCC, a separate 96-instruction-region diagnostic counted 3.776 billion retired guest instructions in the direct run and 19.317 billion over the full zlib invocation. Generated code accounted for 23.70% and 8.05% respectively. LLVM worker CPU overlapped vCPU execution. GVN occupied about two fifths of sampled LLVM IR optimization stacks, so a reduction in GVN CPU needs an independent build-wall comparison. [GCC measurements and diagnostics](gcc/README.md)

For Node, native sampling found frontend scanning in cold Terser and compression in the worker test. Native `longest_match` alone accounted for 44.15% of the latter profile. Guest V8 isolate profiles put the zlib binding on 73.4% of native and 64.4% of Podish worker samples. The one-to-four-vCPU work speedups were 3.73× and 2.75×. Improving scheduling alone would still leave the 5.29× gap already present at one vCPU. [Node profiles](node/README.md)

For Perl, one fresh process and one persistent process lead to different JIT decisions. In a 16-pass persistent run, region took 2.832 s against 3.951 s in the interpreter. The native and guest profiles also separate interpreter opcode dispatch, regex matching and capture processing. The frozen script aggregates into an array of 97 buckets. [Perl profiles](perl/README.md)

## What the experiments changed

* GCC's timing report exposed an unsupported AArch64 vector multiply by indexed element. The failing PC contained `fmul v0.2d, v0.2d, v2.d[0]`. With the instruction implemented, three native/Podish pairs emitted matching assembly. Parsing took 0.02/0.22 s and optimization plus code generation took 0.25/5.49 s. The latter accounts for roughly 96% of the extra time in the report. The new instruction passed hardware differential tests, including generated-code execution. [GCC phase timings](gcc/phases.json)
* Region mode can use the existing bounded, shared-safe baked memory handlers during cooperative execution. In three alternating clean-build comparisons this reduced four-worker Node work by 4.33% and launch by 3.78%. In a separate two-pair zlib cross-check, the Make window fell by 3.67%. The one-variable rebuild and historical binary showed a measurable difference even before the source change. The 4.33% figure compares the two packages from the same build. [Node paired data and historical controls](node/README.md) · [GCC cross-check](gcc/README.md)
* Skipping GVN reduced direct compiler elapsed time by 1.68% and increased four-job Make elapsed time by 0.49%. Four LLVM workers in place of two reduced direct compiler time by 3.50% but increased Make time by 7.47%. The existing defaults remain appropriate for this mix of workloads. [GCC experiments](gcc/README.md)
* Increasing Perl's indirect branch cache from 256 to 1,024 entries raised warm hit rate from 97.58% to 99.95% without a repeatable wall-time gain. Removing duplicate decoding from memory replay also showed no repeatable improvement. Both changes were discarded. Warm regex execution accounted for 26.7% of native samples and approximately 30–31% of guest samples, depending on the sampling clock. The largest cold-only host signal was baked handler lookup. [Perl profiles and A/B results](perl/README.md)
* Restricting baked handler binary searches by the high byte of the instruction word improved Perl's empty-input startup by 4.37%. The same index slowed the real Perl input in every pair, by a median 3.23%. Frozen Node startup showed essentially no change. The shipped tables retain their original search. [Prefix-index experiment](node/README.md)

## Integrated comparison

The final package combines indexed-element FMUL with the shared-safe handlers for cooperative region mode. Both arms were built in the same CMake tree against identical managed binaries. The native library SHA-256 prefixes were `aec0ff61` for the control and `e65db9b4` for the candidate. Two opposite-order pairs covered nine workloads, followed by three additional GCC CoreMark pairs. All 42 measured launches passed their fixture checks. Mac CTest passed 15/15 on both builds and Windows CTest passed 5/5 on the integrated build. GCC emitted the expected assembly with its timing report enabled. [Integrated observations, hashes and tests](integration.json) · [Runner](integration.py)

| Interval | Control median | Integrated median | Median paired time change |
| --- | ---: | ---: | ---: |
| zlib Make `-j1` | 25.001 s | 25.050 s | +0.20% |
| zlib Make `-j4` | 9.734 s | 9.423 s | −3.20% |
| Node four-worker 64 MiB work | 2.823 s | 2.761 s | −2.19% |
| Node four-worker 64 MiB full launch | 4.695 s | 4.540 s | −3.27% |
| Node short async launch | 1.852 s | 1.844 s | −0.43% |
| Frozen Perl script | 310.3 ms | 307.7 ms | −0.86% |
| Persistent Perl, 12 passes | 2.325 s | 2.345 s | +0.88% |
| CoreMark, GCC ELF, five pairs | 9.365 s | 9.347 s | −0.01% |
| CoreMark, Clang ELF | 11.201 s | 11.383 s | +1.63% |

The four-job Make speedup calculated from the work medians rose from 2.57× to 2.66×. The earlier paired native Linux run measured 3.67×. One of the first two integrated GCC CoreMark pairs took 13.08% longer than its control. The additional three pairs spanned −0.25% to +0.11%. The gzip work median change was −0.32%. The paired median changes describe these runs and do not establish a worst-case regression bound. [Integrated pairs](integration.json) · [Native make comparison](../20261201-a64-native-gap/README.md)

## Priorities for further work

1. Measure backend execution cost in GCC optimizer and code-generator loops while comparing the same guest PCs across interpreter, compiled execution and native Linux. Four workers nearly doubled LLVM CPU in the zlib run and increased wall time even as generated coverage rose. Rank future compiler work by useful guest execution reached per compiler CPU second. The same-CLI warm compilations document the amount of reuse actually achieved today. [GCC guest PC and recipe measurements](gcc/README.md)
2. Track Node's frontend and its compression workers separately. Cold `Scanner::Next` and the UTF-16 identifier scanner appear on both guest and native profiles. In the worker benchmark most retired instructions already execute in generated code. Compare code shape and memory replays at `longest_match` and `deflate_slow` before choosing another shared-memory change. [Node guest PCs, generated coverage and host samples](node/README.md)
3. For Perl, compare the emitted and interpreted code at the hottest regex and scalar-operation PCs in a persistent process. Keep the fresh Perl launch and full input as acceptance cases. Coverage rose from 13.5% in the cold diagnostic to 66.2% in the persistent diagnostic, and the cache experiments showed how little a large internal counter improvement can change elapsed time. [Perl sampling, coverage and cache layouts](perl/README.md)
