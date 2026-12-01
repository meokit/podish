# GCC optimizer paths at matched AArch64 PCs

The integrated macOS ARM64 build ran the same GCC 13.5 `cc1` and frozen `deflate.i` under region JIT and the threaded interpreter. LLVM removed per-instruction dispatch at sampled in-region edges, while generated loads and stores still probed the software TLB. At the same halfword load in `constrain_operands`, the clean interpreter ran a 20-instruction host fast path through dispatch. A region object emitted with counters disabled used 12 host instructions from the guest load's line through the host `ldrh`, with the TLB base already live. Both paths could replay the load. [Host assembly](host-excerpts.txt)

The identities are `cf4ee31e` plus the integrated AArch64 FMUL and shared-safe baked-handler changes, using the 3 MiB baking preset on Apple M5 Max. The unprofiled dylib SHA-256 starts with `e65db9b44674` and the separate diagnostic dylib with `76f2d9a83358`. Every direct run produced assembly SHA-256 `2c84254f7c04026567dc614742fdeeac42a787c9c7b5065a250841628b81f1e9`. Both zlib modes produced archive SHA-256 `5667f830a5b2c3827ee0393f736a8dac4f93ca22ba00a4f2782fe964d18f118d` and passed the round-trip checks. [Full identities and calibration](validation.json) · [Integrated build](../../20261201-a64-native-profiles/integration.json)

| Unprofiled work window | Region | Interpreter | Region relative to interpreter |
| --- | ---: | ---: | ---: |
| Direct `cc1`, region first | 5.711 s | 5.665 s | +0.81% |
| Direct `cc1`, interpreter first | 5.653 s | 5.706 s | −0.93% |
| zlib `make -j4 libz.a`, one pair | 9.416 s | 8.896 s | +5.85% |

The two direct pairs changed sign. The zlib result is a single observation of the work window between configuration and verification. Region compilation and execution overlap while the jobs run, so these windows measure the policy and its start-up cost together. The earlier native Linux samples and GCC phase measurements locate most of the wall gap in optimization and code generation. [This session's timings](matched-paths.json) · [Prior GCC profile](../../20261201-a64-native-profiles/gcc/README.md)

## Coverage and loop selection

Seven symbol ranges came from the earlier native and cooperative profiles. The table reports exact per-address retirements in the diagnostic region run. A matched memory PC executed an ordinary load or store in both modes. The widest matched optimizer loop candidate was `get_ref_base_and_extent`. `bitmap_set_bit` supplied a heavily executed backedge and a paired store replay, `constrain_operands` supplied a halfword load next to an in-region branch, and `wi::force_to_size` supplied a copy with separate read and write probes. [Ranges](cc1-ranges.txt) · [Retirement and path counts](matched-paths.json)

| Direct `cc1` range | Matched PCs | Matched memory PCs | Interpreter retired | Generated retired |
| --- | ---: | ---: | ---: | ---: |
| `bitmap_set_bit` | 154 | 61 | 4.863 M | 80.934 M |
| `constrain_operands` | 345 | 98 | 16.619 M | 42.444 M |
| `ggc_internal_alloc` | 195 | 69 | 6.937 M | 22.685 M |
| `get_ref_base_and_extent` | 461 | 174 | 24.341 M | 35.695 M |
| `get_ref_base_and_extent_hwi` | 0 | 0 | 0.141 M | 0 |
| `tree_strip_nop_conversions` | 36 | 13 | 1.106 M | 19.842 M |
| `wi::force_to_size` | 60 | 7 | 1.381 M | 28.842 M |

The seven ranges recorded 285.832 million retirements in direct `cc1` and 1.248 billion in the full zlib invocation. Six of the seven reconciled exactly between interpreter-only and mixed-mode runs for both workloads, including every reported optimizer site. The allocator differed by 36 direct retirements and 10,540 in zlib (+0.0044% of the range). Its return at `0x830644` differed by a single retirement in direct `cc1`. [Reconciliation](validation.json)

## Data accesses and exits

Replay rates are conditional on arriving at a selected fast path in that mode. Interpreter attempts include retries handed back by generated code. A checked fast transfer includes the software TLB and any address or alignment guard. These counters combine failures of those guards in the replay category. [Counts and instructions](matched-paths.json)

| Guest PC | Direct interpreter fast / replay | Direct generated fast / replay | zlib interpreter fast / replay | zlib generated fast / replay |
| --- | ---: | ---: | ---: | ---: |
| `0xc11790` `ldrh w1, [x19]` in `constrain_operands` | 229,916 / 3,201 | 137,507 / 1,538 | 1,317,532 / 7,065 | 262,135 / 548 |
| `0x83b8c0` `stp xzr, xzr, [x6]` in `bitmap_set_bit` | 172,720 / 402 | 167,389 / 214 | 850,125 / 1,803 | 632,938 / 630 |
| `0xcec8a0` `ldr x1, [x5]` in `get_ref_base_and_extent` | 126,918 / 0 | 183,132 / 0 | 650,797 / 1 | 118,746 / 0 |
| `0xcec8a4` dependent `ldrb w2, [x1, #6]` | 126,918 / 0 | 183,132 / 0 | 650,750 / 48 | 118,746 / 0 |
| `0xf61e20` `ldr x7, [x8, x6]` in `wi::force_to_size` | 57,553 / 36 | 1,417,338 / 35 | 1,365,270 / 315 | 3,972,640 / 176 |
| `0xf61e24` `str x7, [x0, x6]` | 57,589 / 0 | 1,417,338 / 0 | 1,365,501 / 94 | 3,972,630 / 10 |

The interpreted halfword handler decodes the immediate from its slot, forms the guest address, checks the address and page, looks up the software TLB tag and addend, loads the halfword, and tail-dispatches. The matching generated region used a known zero displacement and hoisted the TLB base. It still checked the page edge and the full page tag, loaded the addend, and executed `ldrh`. In the generated `wi::force_to_size` recipe the neighboring load and store each ran a bounds check and their own read or write TLB tag/addend lookup. These instruction sequences describe host work on specific code paths. Prologues, branch predictors and cache state can change the elapsed cost. [Host fast paths and replay branches](host-excerpts.txt)

A failed generated guard exits through `FiberArmJitRetry` and retries the same guest operation in the interpreter. The timer covers `ExecuteMemorySlow` plus step completion, after committing interpreter dispatch state. The generated exit, interpreter retry and earlier shared-TLB retry precede the timing bracket. The table reports means of bracketed host thread-CPU readings at two sites. It includes the measurement overhead and supplies no latency distribution. The similar means are expected because both origins reach the same slow transfer implementation. [Slow-path sums and counts](matched-paths.json)

| Site and workload | Interpreter-origin slow accesses / mean CPU | Generated-origin slow accesses / mean CPU |
| --- | ---: | ---: |
| `0xc11790`, direct `cc1` | 1,663 / 115 ns | 1,538 / 115 ns |
| `0xc11790`, zlib `-j4` | 6,517 / 118 ns | 548 / 118 ns |
| `0x83b8c0`, direct `cc1` | 188 / 167 ns | 214 / 160 ns |
| `0x83b8c0`, zlib `-j4` | 1,173 / 178 ns | 630 / 176 ns |

All 402 direct replays of the paired store completed with a refetch, including 214 initiated by generated code. The seven ranges recorded 21,116 retiring refetches and zero fault or alignment exits in direct `cc1`. The full zlib run recorded 13,473 retiring refetches and 30 intermediate fault or alignment exits in the allocator range. The focused counters do not assign these exits to individual page-fault causes. [Refetch and fault counts](matched-paths.json)

## Branches at the same guest PC

The four columns inside each path count taken edges by outcome. Internal edges stay in the generated region or an interpreter intra-block branch. A linked edge uses the fast decoded-target lookup and tail branch. A nonbudget miss tries the slow resolver, which can still find a cached block. Budget exits are a separate outcome. Conditional fallthrough counts are in the data and are excluded from this table. [Branch and fallthrough counts](matched-paths.json)

| Taken edge | Interpreter internal / linked / miss / budget | Generated internal / linked / miss / budget |
| --- | ---: | ---: |
| `0xc11794 → 0xc11a58`, direct `cc1` | 0 / 166,829 / 1 / 54 | 127,691 / 0 / 0 / 0 |
| `0xc11794 → 0xc11a58`, zlib | 0 / 1,126,156 / 29 / 3,949 | 171,981 / 41,180 / 0 / 231 |
| `0x83b8c8 → 0x83b7c8`, direct `cc1` | 0 / 172,874 / 2 / 32 | 167,603 / 0 / 0 / 0 |
| `0x83b8c8 → 0x83b7c8`, zlib | 0 / 849,338 / 50 / 1,914 | 505,747 / 127,548 / 0 / 269 |
| `0xcec8fc → 0xcec8a0`, direct `cc1` | 0 / 25,577 / 1 / 6 | 0 / 129,404 / 0 / 37 |
| `0xcec8fc → 0xcec8a0`, zlib | 0 / 264,780 / 15 / 1,231 | 118,746 / 0 / 0 / 0 |
| `0xf61e30 → 0xf61e20`, direct `cc1` | 0 / 32 / 2 / 0 | 0 / 114 / 0 / 0 |
| `0xf61e30 → 0xf61e20`, zlib | 0 / 1,005 / 62 / 5 | 2,680 / 37 / 0 / 1 |

The branch immediately after the `constrain_operands` load stayed in the direct fixture's generated region for all 127,691 taken visits. Its clean interpreter handler reads a decoded link, tests its validity and target, charges the next block, and jumps through a handler pointer. The region body branches to local code with a budget check. The directly measured `get_ref_base_and_extent` backedge landed on a separate decoded target even in generated code. Under zlib it stayed internal on all 118,746 generated taken visits. These differences show why same-page membership alone cannot establish the dynamic link path. [Generated branch excerpts](host-excerpts.txt) · [Per-PC results](matched-paths.json)

## Measurement and reproduction

The probe preserves the integrated decoder and baked handlers and counts selected guest PCs in interpreter handlers and generated IR. A replay is an attempt. The path that actually completes the instruction receives the retirement. The calibration checked 4,096 iterations in native Linux and in each Podish mode, including a deliberate cross-page load, a fast load and store, and exactly 2,048 taken and 2,048 untaken conditional branches. All 4,083 exact-JIT replays and all 4,087 region-JIT replays of that cross-page load matched interpreter slow completions. macOS native CTest passed 15/15. [Calibration source](calibration.S) · [Calibration checks](check-calibration.py) · [Recorded results](validation.json)

Counting added about 25% to the direct region work window and 63% to the interpreter window relative to the clean medians. It also changes when LLVM can publish a region. Use these counts for in-run retirements and conditional rates, and the integrated package's elapsed windows for throughput. The dump-only run took 6.555 s and inserted DWARF guest line mappings without IR counters. The preserved objects describe code shape under that capture's region selection. No fast-path cycle measurements were taken. [Collector patch](arm-path-probe.patch) · [Timed captures](matched-paths.json)

Use the staged Mac and OrbStack fixtures listed in the prior GCC report. `INTEGRATION` contains the integrated `src`, `approved.patch`, and uninstrumented `candidate-cli`. `RUNTIME` contains `sdk11`, `store`, and the CMake dependencies under `native-smp/_deps`. `VM` names the OrbStack guest and `VM_ROOT` is the fixture path inside that guest containing the `gcc` rootfs. Keep counters and dumps in separate CLI processes. Each line in the range file is an absolute aligned guest start and exclusive end. The dump's mapping CSV supplies the member, guest word and byte offset. DWARF line `n` maps to the guest page plus `4 × (n − 1)`. `host-excerpts.py` records the specific recipes and offsets used for the checked-in assembly excerpts. New cold runs may select different recipe IDs or region members. [Previous fixture staging](../../20261201-a64-native-profiles/gcc/README.md#reproduction) · [Host assembly extractor](host-excerpts.py)

```sh
bash build-probe.sh "$INTEGRATION" "$RUNTIME"
bash run-calibration.sh "$RUNTIME" "$VM"
run_gcc() {
    python3 run-gcc.py . --integration-dir "$INTEGRATION" --runtime-dir "$RUNTIME" "$@"
}
run_gcc baseline cc1 --pairs 2
run_gcc counts cc1 zlib-j4
run_gcc dump cc1 --modes default
run_gcc baseline zlib-j4
bash capture-static.sh "$INTEGRATION" "$VM" "$VM_ROOT"
python3 summarize.py captures cc1-ranges.txt matched-paths.json --sites cc1-sites.txt
```
