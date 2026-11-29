# i386 intra-block branch experiment

KeepFusion is arm 1 and the default for fresh builds on this branch.

## Timing and output checks

Baseline uses unmodified `59935ff1`. All timed libraries use the dual-guest `3m` preset, Release ThinLTO and Homebrew Clang 21.1.8 on an Apple M5 Max with macOS 27.2.1. Podish used .NET 11 with tiered compilation disabled, `-XX:JitMode=off`, a 64 MiB block cache and 1 GiB of guest memory. Each arm ran against a private copy of the same i386 rootfs. The runner held `/tmp/x86emu-agsci-benchmark.lock` throughout every timed invocation.

Five rounds rotated arm order for each of the 17 Linux workloads. All 1,080 output SHA-256 checks matched the fixture manifest. Each workload's speedup is the median of its five paired baseline-to-arm wall-clock ratios. Panels and the overall row use the geometric mean of workload speedups.

| Panel | Baseline | KeepFusion | BreakFusion | AllFusionVariants |
|---|---:|---:|---:|---:|
| Training | 1.000× | 0.998× | 0.992× | 0.990× |
| Regression | 1.000× | 1.005× | 1.002× | 1.005× |
| Blind | 1.000× | 1.018× | 0.994× | 1.012× |
| Compiler transfer | 1.000× | 0.994× | 0.996× | 0.985× |
| Overall | 1.000× | 1.002× | 0.996× | 0.996× |

| Panel | Workload | Baseline median ms | KeepFusion | BreakFusion | AllFusionVariants |
|---|---|---:|---:|---:|---:|
| Training | `gzip` | 718.5 | 0.989× | 0.978× | 0.980× |
| Training | `gunzip` | 618.2 | 1.005× | 0.975× | 1.006× |
| Training | `sed` | 790.0 | 1.003× | 1.005× | 0.991× |
| Training | `sort` | 553.1 | 0.979× | 1.023× | 1.020× |
| Training | `sha256` | 848.8 | 0.991× | 0.924× | 0.906× |
| Training | `tar` | 553.7 | 1.002× | 1.011× | 1.000× |
| Training | `du` | 732.4 | 1.020× | 1.024× | 1.013× |
| Training | `ls` | 613.2 | 0.996× | 1.003× | 1.005× |
| Regression | `grep-fixed` | 561.0 | 1.020× | 1.009× | 1.025× |
| Regression | `grep-regex` | 556.7 | 1.006× | 0.984× | 0.991× |
| Regression | `node-minify` | 2,177.6 | 0.988× | 0.995× | 0.997× |
| Regression | `mawk-aggregate` | 915.5 | 1.009× | 1.022× | 1.024× |
| Regression | `diff-revisions` | 662.6 | 1.004× | 1.003× | 0.989× |
| Blind | `blind-perl-groups` | 1,593.3 | 1.011× | 0.979× | 1.002× |
| Blind | `blind-rev-lines` | 1,192.1 | 1.026× | 1.008× | 1.022× |
| Compiler transfer | `codegen-gzip-o1` | 674.1 | 1.003× | 1.006× | 0.993× |
| Compiler transfer | `codegen-gzip-o3` | 696.8 | 0.985× | 0.987× | 0.978× |

CoreMark ran 100,000 iterations per invocation for three rounds. It validated all five CRCs in all 12 runs (60 CRC comparisons). The speedup column uses the median paired ratio of the guest-reported iterations per second.

| Arm | Median iterations/s | Mean iterations/s | Speedup |
|---|---:|---:|---:|
| Baseline | 3,047.39 | 3,049.54 | 1.000× |
| KeepFusion | 3,077.87 | 3,078.99 | 1.009× |
| BreakFusion | 3,037.30 | 3,042.48 | 0.997× |
| AllFusionVariants | 3,088.33 | 3,084.22 | 1.012× |

## Native and Wasm size

Native handler deltas count linked scalar and fused intra-block handlers by symbol. Both Jcc widths share the same condition-specific scalar handler in each direction. JMP rel8 and rel32 share one scalar handler per direction. AllFusionVariants adds 692 Jcc, 34 JMP and 134 direct CALL handlers. These are forward and backward clones of the stock operand-specialized fusions with statically resolvable targets. Indirect branches and returns resolve their targets at runtime.

Emscripten 5.0.4 built standalone dual-guest ThinLTO reactors with i386 static specialization enabled for all four arms. CODE counts section payload bytes. Node v22 validated each module and the Brotli-11 round trip reproduced each module byte for byte.

| Arm | New handlers | Native `__text` B | Δ text B | Wasm raw B | Δ raw B | CODE B | Δ CODE B | Brotli-11 B | Δ Brotli-11 B |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Baseline | 0 | 3,783,348 | +0 | 5,940,341 | +0 | 5,337,147 | +0 | 579,060 | +0 |
| KeepFusion | 34 | 3,786,364 | +3,016 | 5,945,622 | +5,281 | 5,342,157 | +5,010 | 579,682 | +622 |
| BreakFusion | 34 | 3,786,596 | +3,248 | 5,945,841 | +5,500 | 5,342,376 | +5,229 | 580,028 | +968 |
| AllFusionVariants | 894 | 4,116,464 | +333,116 | 6,388,367 | +448,026 | 5,776,072 | +438,925 | 602,366 | +23,306 |

## Block-cache allocation

A separate untimed pass used the same four builds with a counter at each successful i386 block allocation in `DecodeBlock`. The counter accumulates requested bytes and block counts across guest processes, address-space changes and cache generations in each Podish invocation. It measures the `BasicBlock::CalculateSize` allocation request. The mean divides total bytes by total blocks.

| Arm | Linux block count | Linux bytes | Mean B/block | CoreMark block count | CoreMark bytes | Mean B/block |
|---|---:|---:|---:|---:|---:|---:|
| Baseline | 305,072 | 78,680,284 | 257.91 | 3,500 | 907,602 | 259.31 |
| KeepFusion | 299,441 | 76,810,858 | 256.51 | 3,414 | 877,978 | 257.17 |
| BreakFusion | 295,722 | 76,015,282 | 257.05 | 3,357 | 862,482 | 256.92 |
| AllFusionVariants | 295,711 | 76,010,140 | 257.04 | 3,355 | 861,296 | 256.72 |

## Dispatch and verification

The decoder compares the absolute target EIP with each retained instruction start. It stores the physical slot offset, budget adjustment and prepaid suffix in the spare word of the 32-byte branch slot. The regular chain link occupies the other word of the second slot. A SuperOpcode and a scalar entry can share that link in KeepFusion. BreakFusion masks eligible branch entries from the matcher so shorter fusions can still end before the branch. AllFusionVariants selects the directional clone of the matched fusion.

A forward edge refunds skipped instructions and tail-dispatches within the prepaid block, including when the batch budget expires at the branch. A backward edge checks the budget after refunding the suffix, matching the normal resolver's taken-edge check. The budget exit uses a cold tail call. JIT-hot and region blocks use their regular branch path. Taken edges clear pending memory replay state. A restarted read may hit a warmed TLB and leave its pending result behind, which produced a gzip trailer CRC mismatch in the first prototype. The reported runs include the clear.

- Native CTest on KeepFusion passed 24/24, including LLVM hot-loop promotion and decode storage.
- .NET 11 on KeepFusion passed 3,276/3,276.
- The Node Wasm interpreter/JIT self-test on KeepFusion passed 15/15 with zero failed compilations.
- The native decode tests covered forward skips, backward self and inner loops, rel8 and rel32 JMP budget exits, absorbed NOP and mid-instruction targets, the three fusion policies, pending-memory replay, SMC and ReadOp/revalidation.
- The native `llvm-objdump` audit located 34 scalar handlers per variant with zero frame setup instructions, calls or stack accesses. In AllFusionVariants, 46 of the 860 fused clones had stack frame setup and accesses on paths to an indirect tail dispatch. Four needed a call on all such paths.

## Selection

KeepFusion had the highest Linux geomean, preserved the stock fusion decisions and reduced Linux allocation requests by 2.38%. AllFusionVariants delivered another 0.32 percentage points of CoreMark speedup and added 330,100 B of native text beyond KeepFusion. BreakFusion dispatched eligible branches through separate scalar handlers, which displaced stock fusions on those paths.

Set `-DFIBERCPU_X86_INTRA_BLOCK_BRANCH=0`, `1`, `2` or `3` at CMake configure time to select Baseline, KeepFusion, BreakFusion or AllFusionVariants. Per-round timing, verification digests, module sizes and allocation counts are in [measurements.json](measurements.json).
