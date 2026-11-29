# Minimal AArch64 intra-block B.cond

The candidate ran at **1.0033×** baseline across 17 Linux workloads. Native `__text` grew by **2,976 B** and cumulative block-cache allocation fell by **0.37%**. The result is close to parity. Exp A's KeepFusion arm recorded 0.991× in a separate run. This experiment changes branch coverage, dispatch and decode together, so the timing does not isolate their individual effects.

## Runtime

Baseline `59935ff1` and the candidate used the stock dual-guest `3m` preset with Clang and LLVM 21.1.8, Release ThinLTO, and an Apple M5 Max running macOS 27.2.1. The CLI ran with .NET 11 tiering disabled, `-XX:JitMode=off`, a 64 MiB block cache, and 1 GiB of guest memory. Five paired rounds alternated AB and BA under `/tmp/x86emu-agsci-benchmark.lock`. All **170** timed SHA-256 checks matched the frozen corpus.

Each workload speedup is the median of its five paired baseline-to-candidate ratios. The geomeans weight workloads equally.

| Panel | Workloads | Speedup |
| --- | ---: | ---: |
| Training | 8 | 1.0053× |
| Regression | 5 | 0.9992× |
| Blind | 2 | 1.0118× |
| Compiler transfer | 2 | 0.9970× |
| Overall | 17 | 1.0033× |

Times are median milliseconds per command, dividing each sample by its workload's repetitions.

| Panel | Workload | Baseline ms | Minimal ms | Speedup |
| --- | --- | ---: | ---: | ---: |
| Training | `gzip` | 207.156 | 205.700 | 1.0006× |
| Training | `gunzip` | 28.538 | 28.271 | 1.0115× |
| Training | `sed` | 114.762 | 114.795 | 0.9974× |
| Training | `sort` | 31.847 | 31.177 | 1.0154× |
| Training | `sha256` | 26.808 | 26.684 | 0.9995× |
| Training | `tar` | 12.396 | 12.306 | 1.0074× |
| Training | `du` | 29.322 | 29.343 | 1.0032× |
| Training | `ls` | 12.988 | 12.963 | 1.0081× |
| Regression | `grep-fixed` | 11.986 | 11.997 | 1.0016× |
| Regression | `grep-regex` | 21.381 | 21.490 | 1.0009× |
| Regression | `node-minify` | 1302.795 | 1293.384 | 0.9963× |
| Regression | `mawk-aggregate` | 96.608 | 96.693 | 1.0003× |
| Regression | `diff-revisions` | 30.151 | 30.198 | 0.9968× |
| Blind | `blind-perl-groups` | 257.782 | 254.309 | 1.0085× |
| Blind | `blind-rev-lines` | 274.130 | 271.101 | 1.0150× |
| Compiler transfer | `codegen-gzip-o1` | 35.941 | 35.982 | 0.9999× |
| Compiler transfer | `codegen-gzip-o3` | 36.163 | 36.156 | 0.9941× |

## Binary size and block cache

| Metric | Baseline | Minimal | Delta |
| --- | ---: | ---: | ---: |
| Native `__text` bytes | 4,445,644 | 4,448,620 | +2,976 |
| AArch64 baked wrappers | 14,871 | 14,871 | +0 |
| Standalone Wasm raw bytes | 3,464,172 | 3,468,436 | +4,264 |
| Wasm CODE bytes | 3,105,317 | 3,109,384 | +4,067 |
| Wasm Brotli-11 bytes | 427,604 | 428,604 | +1,000 |
| Cumulative block allocations | 233,217 | 232,598 | -619 (-0.27%) |
| Cumulative block bytes | 53,939,824 | 53,739,120 | -200,704 (-0.37%) |
| Mean requested bytes per block | 231.29 | 231.04 | -0.25 |

The separately instrumented cache pass matched another 34 output hashes. It counts successful allocations and requested block bytes, including redecodes. The allocation delta measures the effect on cache demand across the corpus. Node 22 validated both standalone Wasm modules, checked the two guests' exports and verified the Brotli-11 round trips.

## Decode and dispatch

The existing decode loop records B.cond candidates for conditions 0–13. After normal fusion selection, a candidate needs an in-block retained target and an unfused terminal slot. Blocks with an empty candidate mask skip target selection, and the physical-offset pass runs only when selection yields a compact branch. Generic and scalar-baked B.cond use the new handlers in eligible cached blocks. Pair, sequence and lowered compare-branch fusions keep their wide terminal slots. LLVM entry tracking, region capture and stack single-stepping use the regular layout.

Each selected branch uses one 16 B slot. Its payload holds a signed seven-bit physical delta, a five-bit budget field and a five-bit target ordinal. Forward branches refund the number of skipped guest instructions. Backward branches encode the cycle length minus one and charge the full cycle. The cold backward exit retains the original branch suffix to refund the unretired tail and publishes the target guest PC.

`llvm-objdump` audited all 14 forward and 14 backward handlers. The bodies occupy 1,488 B and contain zero stack frames, spills, branch-and-link instructions or state-memory operands. The forward EQ handler tests NZCV's Z bit, extracts the budget refund with `ubfx` and forms the signed byte offset with `sbfiz`. The backward EQ handler tests the budget sign bit before loading the payload, converts the encoded cycle to a negative adjustment, and tail-branches to the cold exit on exhaustion. All 14 forward handlers omit a budget test.

## Verification

- Native CTest passed **24/24**, including exact and region LLVM JIT. The new cases cover forward and backward layout, retirement at each budget, a 32-instruction cycle, preserved fusions and baked CBZ/TBNZ, and a guest write to the loop through a writable alias.
- The hardware differential suite matched 276 encodings and 82 baked handlers, plus eight invalid encodings and 22 dead-NZCV handlers.
- The .NET 11 suite passed **3,276/3,276** against the candidate native library.

[Raw samples, output hashes, full handler disassembly and reproduction commands](measurements.json)
