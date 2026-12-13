# Browser AArch64 interpreter dispatch study

## Retained Browser Android settings

| Setting | Release behavior | Evidence |
| --- | --- | --- |
| Interpreter | 768-slot window, five guarded successors, carry the next handler ID | [Linked loop measurements](#carrying-the-next-handler-id) and [additional guards](#extending-direct-successor-predictions) |
| Wasm JIT | Preserve BTI hints and load TPIDR_EL0 from the active guest state | [Compiler replay](#offline-compiler-replay) |
| Android hot count | 2048 | [Threshold comparison](#android-jit-threshold-sweep) |
| Android dynamic table | 4096 slots per vCPU, from the existing `WasmJitBatchSlots` policy | [Lane capacity and reentry](#browser-smp-lane-capacity) |
| Android instruction baking | Leave the Android-specific fusion and specialization trials disabled | [Baking comparison](#retired-android-baking-and-handler-sharing-experiments) |

The [Android device policy](../spec/android/device-v1.json) supplies the
two JIT values. Other devices without an explicit capacity retain 1024
slots per lane. The Android release workflow also links the existing
boot cache. The timing studies below describe their own build revisions.
The selected settings balance code coverage, installation cost and frame
intervals. Single-run FPS differences are inconclusive.

## Question and test version

A tail call removes the Wasm call stack growth, not necessarily the
cost of an indirect call. The owner Worker uses a shared CoreCLR Wasm
memory and table, and the scalar AArch64 interpreter dispatches a
12-byte Wasm32 decoded slot using a four-argument handler ABI. The decoded
handler is a Wasm table index in linear memory, not a first-class GC
function reference.

The locally tested Chrome release is 158.0.8127.108 (macOS arm64).
Chromium's [pinned V8 dependency](https://raw.githubusercontent.com/chromium/chromium/158.0.8127.108/DEPS#L308)
identifies V8 revision `87d7094b57ea42ac78cc43b88db46808eca9829f`,
[15.8.62.84](https://github.com/v8/v8/blob/87d7094b57ea42ac78cc43b88db46808eca9829f/include/v8-version.h).

## Relevant V8 lowering

- [Liftoff baseline](https://github.com/v8/v8/blob/87d7094b57ea42ac78cc43b88db46808eca9829f/src/wasm/baseline/liftoff-compiler.cc):
  `ReturnCallIndirect` performs the tail-call tier-up check and
  `CallIndirectImpl` obtains the dispatch table, checks bounds and
  canonical signature/null, loads code target and implicit instance,
  then prepares the call and tail calls. With indirect-call inlining
  feedback enabled, it also uses `Builtin::kCallIndirectIC`.
  The signature/null test can share a comparison on the common path;
  do not count two independent hot-path tests when the trap type is
  only distinguished in the slow path.
- [Turboshaft optimizing compiler](https://github.com/v8/v8/blob/87d7094b57ea42ac78cc43b88db46808eca9829f/src/wasm/turboshaft-graph-interface.cc):
  speculative same-instance and target equality guards can inline a
  small set of predicted targets; the dynamic fallback must still
  validate the table target. High-polymorphism handler slots do not
  guarantee useful inlining.
- [ARM64 machine-code helper](https://github.com/v8/v8/blob/87d7094b57ea42ac78cc43b88db46808eca9829f/src/codegen/arm64/macro-assembler-arm64.cc):
  Wasm code-pointer lookup and an additional sandbox CFI signature hash
  are distinct from Wasm's language-level function type check.
- A fixed-length table can eliminate a mutable length load. An exact
  non-null typed function table can eliminate semantic signature/null
  tests, but not necessarily target lookup, bounds checks, sandbox
  checks or feedback collection. First-class typed references avoid
  table lookup only when the holder really is a reference. Loading one
  through `table.get` from an integer slot introduces bounds,
  WasmTableObject entry lookup and possible lazy reference creation;
  then `return_call_ref` obtains the internal function and target.
  Function references cannot be embedded in the existing decoded
  slots in linear memory without redesigning their representation.
- These costs arise in synchronous Wasm dispatch. The historical JSPI
  prototype used the same dispatch between suspension points.

The browser release build exposed function tier and code sizes with
`--print-wasm-code`, but not native assembly text. The representative optimized h0 native instruction body sizes were 280 B (growable generic), 272 B (fixed generic), 248 B (nullable typed), and 224 B (non-null typed). Thus the above is
an exact-revision source analysis, not a claim that each individual
machine instruction was independently timed in Chrome. Older Node
disassembly is supporting evidence only.

## Isolated microbenchmark

The reproducible fixture in [tests/browser/dispatch-study](../tests/browser/dispatch-study/) builds
same-module and cross-module shared-memory Wasm handlers, 16-byte
slots, a wrapping trace, a deterministic checksum and an exact
instruction retirement budget. Every case also validates a 31-op
partial budget. All cases passed in a cross-origin-isolated dedicated
Chrome Worker. Each timing retires 524288 virtual operations;
reported values are the median of three trials. All 67 cases per Chrome mode passed. The random64 trace has about 5.19 bits conditional next-target entropy (2605 distinct transition pairs). Compilation and table
setup are out of the timed region. Default V8 may tier up during warmup
or measurement; `--liftoff-only` and `--no-liftoff` are separate
qualification-only comparisons, not proposed production flags.

| 64 targets, high-entropy trace (ns/retire) | Liftoff | Optimized | Default |
| --- | ---: | ---: | ---: |
| growable funcref table / return_call_indirect | 12.77 | 8.88 | 11.48 |
| fixed-size funcref table | 12.21 | 8.39 | 11.56 |
| exact nullable typed table | 12.13 | 9.37 | 11.19 |
| exact non-null typed table | 12.34 | 8.69 | 11.66 |
| table.get + return_call_ref (nullable) | 15.19 | 14.61 | 14.11 |
| table.get + return_call_ref (non-null) | 15.49 | 14.20 | 14.72 |
| loop + br_table | 2.88 | 5.65 | 5.61 |
| four-op illustrative fusion | 1.63 | 1.83 | 1.67 |
| cross-instance indirect | 12.87 | 9.35 | 10.37 |

The fusion case uses a simple ID-dependent accumulator for the three
extra operations, not real AArch64 handlers: it is an optimistic
dispatch-amortization experiment, not a claim of a sixfold CPU
speedup for Android.

For a 4-target cycle, default indirect is 1.50 ns, direct tail is
1.31 ns and loop 0.68 ns. For a 64-target cycle, default indirect is
4.80 ns vs loop 6.56 ns; the optimized-only corresponding values are
3.83 and 6.49 ns. The right design depends on transition entropy and
code size; one enormous global switch is not automatically faster.
The optimized-only random64 JSPI-promising wrapper, without actual
suspension, also showed indirect 9.33 ns, exact non-null 8.86 ns,
table.get+ref 14.13 ns, cross-instance 9.44 ns.

The test isolates dispatch using trivial semantic work rather than
the actual interpreter's register/TLB/exception logic. Do not apply
the absolute nanoseconds directly to guest CPI.

## Emulator experiments

The Browser trials measured AArch64 baked sequences followed by a
local loop that groups common integer handlers. The microbenchmark
above provides a controlled measure of target entropy. Android
startup measurements use the formal image and warmed OPFS.

## Reproduction

The fixture source is at [tests/browser/dispatch-study](../tests/browser/dispatch-study/README.md). Original raw JSON, source snapshot and Chrome logs are under the ignored
`artifacts/dispatch-study/` directory. The harness supports target
count and cycle/random/skew trace choices, same/cross instance,
and shared/unshared memory. Run
sequentially with other benchmark browsers stopped. The timing flags
do not alter production builds.

```sh
cd tests/browser/dispatch-study
python3 generate.py --wasm-as /path/to/qualified/emsdk/bin/wasm-as
python3 bench-chrome.py --mode liftoff --n 524288 --warmups 1 --repeats 3
python3 bench-chrome.py --mode optimized --n 524288 --warmups 1 --repeats 3
python3 bench-chrome.py --mode default --n 524288 --warmups 2 --repeats 3
```

## Retired Android-trained baked fusion experiment

The Browser trial used 40 pairs, 27 three-word and 29 four-word
integer sequences selected from real interpreter entries. The
96-binding plan added 26,985 bytes to the native Wasm module.
The small Browser plan, its controls and its ranking tools have
been removed. The raw measurements are retained below.

### Warm browser A/B (same binary, no hot counters)

Serial ABBA order on the M5 Max with Chrome 158.0.8127.108. The
formal image manifest and OPFS origin/profile were identical; all
four sessions had zero network cache misses. The only setting
changed was `armFusion`; each fresh owner verified its actual native
mode. Profile counters remained off for timing.

| run (execution order) | first Wayland frame | init boot_completed action |
| --- | ---: | ---: |
| off #1 | 121.319 s | 140.694 s |
| on #1 | 117.427 s | 137.919 s |
| on #2 | 124.243 s | 144.128 s |
| off #2 | 119.417 s | 138.127 s |
| off mean | 120.368 s | 139.411 s |
| on mean | 120.835 s | 141.024 s |

The first pair favored fusion by 3.2% for first frame and
2.0% for the init action. The reversed pair favored the control.
The plan was retired after the two pairs. Logs and result JSON use
the names `fusion-off-1`, `fusion-on-1`, `fusion-on-2` and `fusion-off-2`.

### Executed coverage (separate hot-profile run)

A separate Full-mode diagnostic build with exactly the same plan
observed 26 threads through the T+180 report. Cumulative counters
were taken once per observed thread, not summed across repeated
reports. Only the reported threads and initialized hot-profile
intervals are included.

| metric | diagnostic result |
| --- | ---: |
| interpreter fusion entries | 774,375,708 |
| fused guest operations | 2,787,393,241 |
| mean operations per fused entry | 3.60 |
| nominal indirect dispatches eliminated | 2,013,017,533 |
| share of accounted interpreter operations eliminated as dispatches | 24.33% |
| share of all observed retired operations executed in fusions | 12.92% |
| servicemanager share of eliminated dispatches | 95.01% |

For the nonfaulting integer plan each span accounts for `span - 1`
nominal eliminated handler transitions. This is measured entry
coverage in a diagnostic run, not a wall-time attribution or a
system-wide count. servicemanager alone eliminated 32.00% of its
accounted interpreter dispatches. The highest other reported app
threads had 1.7–17.3% reductions, and the hottest affected
SurfaceFlinger thread only 0.85%. Expanding the same exact-word plan
by raw frequency would likely keep favoring a single process;
the difference between measured coverage and A/B wall time does
not establish which other costs offset the savings.

Coverage artifacts include `fusion-coverage.log`,
`fusion-coverage/result.json` and `fusion-execution-counts.json`.

## Retired local-region dispatch

The Browser prototype grouped runs of two or more eligible decoded
slots using eight ADD/SUB and logical register kernels. The shared loop
advanced through tags in the four bytes of wasm32 slot padding. It kept
the original operand offsets, slot size and guest ordinals. The standalone
fixture exercised JIT prefix replay, partial budgets and entry into the
middle of a run.

### Warm Android A/B

The four timed runs used the same binary, prepared Android image,
warmed OPFS profile, 128 MiB RAM cache and grouped JIT. Each
session fetched zero image bytes from the network. The timed
binary excluded hot-handler counters. The native Wasm object
contains a single eight-way `br_table` and one
`return_call_indirect` at the loop exit.

| Run order | Local regions | First Wayland frame | Init boot-completed action |
| --- | --- | ---: | ---: |
| 1 | Off | 120.694 s | 138.988 s |
| 2 | On | 113.195 s | 131.917 s |
| 3 | On | 116.619 s | 134.985 s |
| 4 | Off | 109.677 s | 127.686 s |
| Off mean | | 115.186 s | 133.337 s |
| On mean | | 114.907 s | 133.451 s |

The first comparison improved both milestones by 7 seconds. The
reverse comparison favored the control by similar amounts. The
warm control's first-frame times differed by 11 seconds across
the session. These runs give no repeatable end-to-end speedup.
The implementation and its opt-in switch were removed.
The raw results are in `artifacts/android-browser-profile/local-regions-{1,2,3,4}/`.

### Executed local regions

The separate hot-profile run observed 25 Android threads
through the 180-second report. This calculation uses the last
cumulative snapshot per thread and covers the initialized profiling
intervals for the threads shown in the boot report.

| Metric | Diagnostic result |
| --- | ---: |
| Local region entries | 59,453,021 |
| Integer operations executed in regions | 144,126,951 |
| Mean operations per region entry | 2.42 |
| Two-operation region entries | 75.27% |
| Handler transitions avoided | 84,673,930 |
| Region coverage among counted interpreter operations | 1.80% |
| Avoided transitions per counted interpreter operation | 1.06% |

Servicemanager accounted for 32.72% of the avoided transitions.
Three `app_process64` processes accounted for almost all of the
remainder. SurfaceFlinger had zero observed local region entries.
The selected forms reached several processes, with short runs and
sparse coverage. The retained training windows show frequent
pairs involving one-source integer operations, logical immediates,
variable shifts and conditional compares. The eight-case prototype
covers few of those pairs. The next case selection should be
based on adjacent forms across processes.

The native instruction and Wasm suites passed 4/4. The frontend
suite passed 58/58 and the Chrome OPFS regression verified reload,
hash validation, durable predownload and quota isolation after
removing write batching. Raw coverage measurements are in
`artifacts/android-browser-profile/local-regions-coverage.log` and
`local-regions-coverage-counts.json`.

## Dispatch width sweep

On an Apple M5 Max, the crossover depended on the case bodies, target
order and V8 tier. The [fixture](../tests/browser/dispatch-study/README.md#finding-the-crossover)
ran on Node 22.21.1 (V8 12.4.254.21-node.33) and Chrome 158.0.8127.108
in a dedicated, cross-origin-isolated Worker. All numbers below are
nanoseconds per slot, including the handler. Lower is faster.

The simple accumulator fixture gave almost equal times on Node for a
64-target cycle (3.75 loop vs 3.74 indirect). At that width Chrome
took 6.96 vs 3.92 for the cycle and 5.73 vs 9.49 for uniform random
targets. These default-tier results use seven timed runs of 1,048,576
operations after five warmups, with three Node processes and two Chrome
processes. The cycle results were non-monotonic across widths.

### Integer bodies from the Browser build

The matched modules use 230 eligible single-slot AArch64 integer
handlers. The indirect variant retains the original tail dispatch.
The dense version reads a compact ID from the slot and branches
within one function. The tagged version models a dependent byte load
from an ID map before branching. There are 16,384 synthetic slots per
pass, 32 passes per timing, four warmups and seven timed samples.
Each cell is the median of process medians. The runner checks state,
end pointer and NZCV after every timing.

The weighted stream draws independently from the sampled frequencies
of the first K eligible handlers, renormalized at each width. The
source was 17,536 sampled interpreter block entries during Settings
drags, with 44,000 matching decoded slots across 83 integer handlers.
A sampled block can exit early. Neither the original transition order
nor actual retired counts are available from this histogram.

| Default tier, three processes | Indirect | Dense | Tagged |
| --- | ---: | ---: | ---: |
| Node, weighted 24 | 7.18 | 5.55 | 6.95 |
| Node, weighted 64 | 7.24 | 5.44 | 7.00 |
| Chrome, weighted 24 | 9.00 | 5.92 | 7.40 |
| Chrome, weighted 64 | 9.15 | 6.03 | 7.52 |

With short warmup the 512-case cycle on Node took 9.01 ns in the
loop and 6.57 ns with indirect tails. In one process the loop fell
from about 9 to 3.8 ns during the seven samples. Forcing optimized
compilation with `--no-liftoff` gave 3.63 vs 5.57 ns. The following
sweep uses that flag in both runtimes to avoid measuring a tier
transition. It is a diagnostic flag only.

| Optimized cycle, two processes | Indirect | Dense |
| --- | ---: | ---: |
| Chrome, 230 | 6.11 | 3.81 |
| Chrome, 1664 | 6.35 | 6.15 |
| Chrome, 1792 | 6.19 | 6.29 |
| Chrome, 1920 | 6.20 | 6.49 |
| Node, 230 | 5.56 | 3.34 |
| Node, 2048 | 5.80 | 5.68 |
| Node, 2176 | 6.15 | 6.59 |
| Node, 2304 | 5.99 | 6.39 |

**Widths above 230 repeat the same bodies** in additional functions
and cases. These results bound a crossover in this layout only. Both
processes agreed on the direction either side of the measured ranges.
Switching to uniform random, fixed eight hot targets or weighted draws
kept dense dispatch ahead at the largest completed widths. At 2560 in
Chrome, uniform random took 10.92 vs 19.39 ns and weighted took 5.77 vs
9.31 ns. At 4096 in Node the same comparisons were 12.32 vs 18.14 ns
and 5.42 vs 7.46 ns. The Chrome batch extending to 4096 did not return
and was excluded. The weighted trace keeps duplicate cases cold.

A small family can lose much of the benefit to a per-slot ID map.
Measure compact IDs written at decode time before committing to a
family width. Short blocks, cross-module transitions, compilation,
mixed memory and branch handlers, and full-block hit rate all affect
the end-to-end decision.

### Android static dispatch trial

The [local publish transform](../tests/browser/dispatch-study/README.md#static-dispatch-in-android)
appended a 61,646-byte loop to the original native module. It used the
decoded handler index minus 8731 for a 256-entry switch covering 152
integer and 62 memory handlers. A cold handler leaves the loop. The
JIT and linked cache retained their existing entry points.

Four Chrome runs on the M5 Max used two vCPUs, WebGPU and the same
Android image in baseline, static, static, baseline order. Each run
included two warmups, eight measured drags and six CPU-profiled drags.
Values are means of two runs per build. Worker time sums the owner and
peer leaf samples during the six profiled drags, divided by frame count.

| Metric | Original | Static |
| --- | ---: | ---: |
| First frame, seconds | 69.68 | 66.51 |
| Desktop, seconds | 115.37 | 108.33 |
| Settings FPS | 29.58 | 29.81 |
| Mean of run p95 frame intervals, ms | 50.46 | 48.34 |
| Settings FPS with CPU profiling | 29.10 | 28.92 |
| Interpreter, Worker ms/frame | 7.139 | 6.775 |
| JIT bodies, Worker ms/frame | 8.136 | 8.424 |
| Linked blocks, Worker ms/frame | 4.091 | 4.181 |

The interpreter includes 2.49 ms/frame in the static loop. The three
execution categories combined stayed near 19.37 ms/frame. Ordinary FPS
rose in one pair and fell in the other. Two launches per build leave
boot effects uncertain. All four benchmarks completed without reported
JIT installation failures. All logged a waiting main task at forced
shutdown. The final baseline had an extended trace collection delay
after the timed gestures.

Across the earlier sampled blocks the same 214 slots accounted for
56,134 of 142,044 decoded positions. Of 25,957 matching runs, 14,141
were singletons. A singleton still pays both entry and exit costs.
Keep the experiment opt-in. A follow-up can target consecutive
transitions and test bypassing isolated hits.

### Conditional branches and guarded successors

The [branch experiment](../tests/browser/dispatch-study/README.md#profile-guided-branch-experiment)
used a sparse 768-ID window, 121 hot entries including 17 conditional
branches, and two direct exit cases. The loop shrank from 61,646 to
29,017 bytes. In the training sample the mean decoded run rose from
2.16 to 4.14 slots. Taken edges shorten actual runs. Five guarded
successors increased the loop to 29,079 bytes. Both generated modules
reproduced byte for byte. Node differential tests covered 20 conditional
handlers, 218 memory exits and mixed traces with 198 integer cases.

Chrome ran the branch variant, the original build and two guarded runs
in that order. Each used two vCPUs, WebGPU, eight ordinary Settings drags
and six additional profiled drags. Worker columns sum the two Workers'
leaf samples per profiled frame. The combined column adds interpreter,
JIT and linked block time.

| Build | Desktop s | FPS | p95 ms | Profile FPS | Interpreter ms | Combined ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Original | 115.68 | 28.92 | 47.91 | 28.62 | 7.46 | 19.53 |
| Branch | 112.70 | 28.82 | 52.88 | 29.55 | 6.37 | 19.14 |
| Guarded 1 | 108.00 | 31.42 | 48.27 | 29.95 | 6.28 | 18.34 |
| Guarded 2 | 106.12 | 31.18 | 45.53 | 29.98 | 6.75 | 18.85 |

The guarded variant averaged 31.30 FPS and 6.51 interpreter ms/frame.
The baseline and branch-only variants each had one run. Reordering
cases also changes code layout, so the measurements cannot isolate
the contribution of prediction. All four completed with no reported
JIT installation failures. Each logged a waiting main task during the
harness's forced stop. This trial used a local copy of the publish. The guarded variant was subsequently promoted to the default SMP build.

## Retired Android baking and handler sharing experiments

The [per-run data](../tests/browser/dispatch-study/android-baking-results.csv)
includes the historical controls (`baseline`) and the interleaved control
(`control`). Both used the default Browser interpreter. The baking and
handler sharing experiments have been removed. The earlier local
`br_table` transform was evaluated separately.

The Android-specific table contained 6,144 exact and 1,024 partial
bindings, 4,096 pairs and 2,560 longer sequences. It was trained on
216,192 boot and 11,520 Settings drag block samples. The first trace completed
the eight training drags but failed a later profile screenshot check. A
separate full trace provided six held-out drags with 48,588 sampled positions.
Offline replay matched 78.25% of positions with the Android plan and 47.55%
with the 1.5m plan. Fusion matches covered 46.98% and 15.46% respectively.

Chrome 158.0.8127.108, two vCPUs, WebGPU, Android boot block cache and direct
JIT entries were common to both timing builds. Neither used the experimental
Wasm dispatch rewrite or instruction logging. The control is the median of
three earlier runs with the same image and flags. Its Browser build leaves
static baking off. The Android build has one timed run.

| Metric | Browser control | android |
| --- | ---: | ---: |
| First frame (s) | 70.08 | 80.29 |
| Home screen (s) | 115.68 | 126.90 |
| Settings drag FPS | 29.51 | 22.53 |
| Frame interval p95 (ms) | 49.50 | 69.41 |
| Main native Wasm (bytes) | 15,711,529 | 21,671,565 |
| Brotli (bytes) | 2,511,536 | 3,024,027 |

During the six additional profiled drags, owner interpreter self time rose
from 5.96 to 10.36 ms per frame. Single baked handlers accounted for 4.64
and fused handlers for 3.14 ms per frame in the Android build. Decode and
cache lookup rose from 0.99 to 1.12 ms per frame. The samples locate most
of the extra time in execution. They cannot separate code locality, V8
tiering and indirect dispatch costs.

### Separate scalar and fusion measurements

The split builds used the stock AArch64 `1.5m/scalar.json` with the same
shared-safe transfer generation and shared decode cache as the Android
experiment. The full table had 4,715 exact and 805 partial bindings,
3,222 pairs and 1,850 longer sequences. Each split disabled both budgets
for the other category. The resulting Wasm symbols contained 7,303
scalar handlers or 7,846 fusion handlers respectively.

The independent sharing experiment disabled baking and read width and
operation at execution time for selected integer families. It preserved
slot layout, shift policy, NZCV liveness, branches and memory handlers.
The linked integer handler count fell from 208 to 93. Both builds
retained 208 load/store handlers.

All rows use Chrome 158.0.8127.108 with two vCPUs and the same Android
image, ANGLE binary and boot cache manifest. Each row is a single run.
FPS and p95 cover eight Settings drags. Interpreter time is owner CPU
profile self time per frame over six additional drags. The final three
runs were interleaved to check run-to-run variation.

| Build | First frame (s) | Home (s) | FPS | p95 (ms) | Interpreter (ms/frame) |
| --- | ---: | ---: | ---: | ---: | ---: |
| Full 1.5m table | 77.23 | 125.98 | 27.84 | 52.70 | 7.02 |
| Fusion only | 78.31 | 126.18 | 27.35 | 57.08 | 6.31 |
| Scalar only | 76.03 | 124.76 | 27.75 | 52.34 | 7.12 |
| Shared integer handlers, run 1 | 70.34 | 118.22 | 30.32 | 48.30 | 5.79 |
| Default, no baking | 72.94 | 122.22 | 31.27 | 39.33 | 5.32 |
| Shared integer handlers, run 2 | 71.24 | 117.23 | 29.93 | 51.14 | 5.59 |

The two compact runs averaged 30.13 FPS. Non-branch integer self time
was 1.36 and 1.34 ms/frame versus 1.31 in the intervening control.
Load/store handlers took 1.86 and 1.64 versus 1.56 ms/frame. The earlier
three controls had median 29.51 FPS and reached home in 115.68 seconds.
The apparent direction of the small changes depends on which control is
used. Neither split baked build improved scrolling against either
control. Handler sharing showed no consistent benefit.

## Default guarded dispatch

Release AArch64 and dual Browser SMP publishes use the guarded variant.
The [profile](../Podish.Browser/scripts/dispatch_profile.json) identifies
the 121 trained entries and two direct exits by normalized handler symbol
and occurrence among equivalent slots. Non-null values select the five
forward edges from the Settings training run. The publisher resolves
slots and the Wasm handler type at link time and uses a 768-slot window
ending at the last test-bit handler. It leaves misses, taken branches,
memory replay and the existing JIT entry paths intact. The profile is
static. There is no runtime sampling or whole-block eligibility check.

| Verified publish | Handler type | First slot | Loop function | Wasm body |
| --- | ---: | ---: | ---: | ---: |
| AArch64 with Android boot cache | 0 | 8286 | 15671 | 29,079 B |
| Dual without boot cache | 5 | 286 | 9764 | 29,137 B |

Both builds matched all 123 cases and five predictions. The linked input
stays separate from the guarded module. The SDK fingerprints and compresses
the guarded module. See [build options](browser-shared-toolchain.md#local-build).

One Android 13 validation run on the M5 Max in Chrome 158.0.8127.108 with
two vCPUs, WebGPU and the boot cache reached first frame at 66.39 s and
home at 110.63 s. Settings produced 29.82 FPS with a 50.82 ms p95 interval
over eight drags, then 28.25 FPS over six additional CPU-profiled drags.
The run used the function-specific code print flag and reported no guest
errors or JIT install failures. The two workers spent a combined 6.63 ms
per profiled frame in the interpreter, including 2.98 ms in the owner loop
and 0.64 ms in the peer loop. This is summed CPU self time. The run did
not include a paired speedup test.

### ARM64 code generation

Two short Android launches with compilation tracing both reported 81,008 B
of Liftoff instructions and 31,696 B after TurboFan tier-up. The Chrome
release build printed sizes only. Its inlining trace marked the cold
indirect call megamorphic. Feedback changes code generation substantially.

The [d8 inspection tool](../tests/browser/dispatch-study/README.md#inspect-arm64-host-dispatch)
used the same linked module in V8 15.8.62 on macOS arm64. Forced eager
TurboFan produced 85,712 B in both d8 and Chrome. Warming a single
scalar slot in d8 instead produced 27,160 B. The following offsets are
from that synthetic warmup. Chrome's guest-specific layout may differ.

```asm
0002c  ldr    w9, [x8, x6]            // decoded handler table ID
00030  mov    x10, #-0x205e           // -8286
00034  add    w10, w9, w10
00038  cmp    x10, #0x300             // 768
0003c  b.hs   #0x5ab8                 // cold tail call
00040  adr    x16, #0x5e18
00044  mov    x2, x2
00048  mov    x2, x2
0004c  mov    x17, #0
00050  ldrsw  x17, [x16, x10, lsl #2]
00054  add    x16, x16, x17
00058  br     x16
```

Both d8 variants used 768 signed 32-bit offsets (3,072 bytes). Of those,
645 lead to the cold path. The remaining 123 each name a distinct target.
The hot path still executes an indirect jump, but avoids the original
Wasm function table lookup and tail call. The guard at 0xca4 loads the
next ID, compares it with 8917, and branches directly to 0x3988 on a hit.
On a miss it branches back to 0x1c. Three guards use a conditional jump
on hit and two fall through on hit.

All 116 unguarded fallthroughs in the sampled binaries load the successor
ID immediately before returning to the loop, which loads the ID again.
For example, offset 0xa0 loads from the old slot plus 24, 0xa4 branches
to 0x1c and 0x2c reloads from the advanced slot. The emitter discards
the original load result on these edges. The follow-up below carries the
already loaded ID around the loop and checks the effect on both V8 tiers.
No timing was attributed to individual instructions.

### Carrying the next handler ID

The baseline was `4977e9dd`. Two variants kept its 768 slots, 123 targets
and five guards. Both used the same linked module and Settings image.
For the local Android tests only the guarded loop and the corresponding
asset digest and compressed files changed.

* **Carry** seeds local 4 from the decoded slot once. Each ordinary or
  guarded continuation stores the original indirect-call index there.
  Guard misses, the next switch and cold tail calls consume that index.
  Taken branches retain the original block entry.
* **Defer** removes the early ID load and drop at the 116 unguarded
  continuations (97 with a 12-byte step and 19 with a 24-byte step).
  This local experiment keeps the load at the top of the loop.

On d8, carrying the ID also hoisted the memory base out of the loop.
One extra move copies the advanced slot address. The table input now
depends on the load in the preceding handler. The single-slot warmup
produced the following ARM64 sequence.

```asm
000a8  add     w9, w2, #0x18
000ac  ldr     w1, [x1, #0x18]
000b0  b       #0x2c

0002c  mov     x2, x9
00030  ldurb   w9, [x26, #-0xcf]
00034  cbnz    w9, #0x5d78
00038  mov     x9, #-0x205e
0003c  add     w9, w1, w9
00040  cmp     x9, #0x300
```

The differential suite covers both AArch64 and dual links. A synthetic
guard miss and an unguarded continuation supply sentinel ID zero while
the next slot contains a trap ID. This catches a reload at either the
switch or the cold tail call.

| Variant | AArch64 Wasm B | Chrome Liftoff B | Chrome TurboFan B | d8 warm B |
| --- | ---: | ---: | ---: | ---: |
| Baseline | 29,079 | 81,008 | 31,696 | 27,160 |
| Defer | 28,383 | 79,616 | 30,728 | 26,640 |
| Carry | 29,196 | 82,048 | 32,264 | 27,736 |

Chrome sizes came from separate Android boot traces. The carry loop
cost 568 extra TurboFan instruction bytes and took 10.81 ms to optimize.
The dual Wasm loop grew from 29,137 to 29,254 bytes.

The [linked scalar test](../tests/browser/dispatch-study/README.md#compare-linked-scalar-loops)
ran after Android exited. Numbers are medians of three process medians,
each with 21 samples in rotating order. Lower is better.

| Stream | Baseline ns/slot | Defer ns/slot | Carry ns/slot |
| --- | ---: | ---: | ---: |
| Hot eight | 5.891 | 5.916 | 5.298 |
| Settings weights | 6.133 | 6.087 | 5.471 |
| Cycle | 1.441 | 1.365 | 1.231 |
| Predicted pair | 0.477 | 0.466 | 0.463 |
| Uniform random | 6.798 | 6.773 | 6.079 |

The weighted stream took 8.1%, 11.0% and 10.8% less time with carry
in the three processes. The fixture uses long integer streams and omits
memory operations, branches and guest JIT transitions.

Android ran once per variant in the order shown on the same M5 Max,
Chrome 158, two vCPUs and WebGPU. FPS and p95 use eight Settings drags.
CPU columns sum owner and peer self time per frame during six additional
profiled drags. Loop time is included in interpreter time.

| Variant | First frame s | Home s | FPS | p95 ms | Profile FPS | Interpreter ms | Loop ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Baseline | 61.66 | 112.13 | 28.82 | 54.48 | 28.71 | 6.69 | 3.67 |
| Defer | 63.98 | 104.50 | 30.11 | 46.83 | 29.48 | 6.45 | 3.51 |
| Carry | 61.55 | 106.76 | 31.16 | 47.06 | 29.57 | 6.28 | 3.47 |

All three completed without reported guest errors or JIT install failures.
Keep carry for the consistent scalar throughput improvement. The Android
runs are directional only. Frame rate and time per frame vary together,
and these samples cannot establish a repeatable Android speedup.

### Extending direct successor predictions

The five-edge baseline is `85403005`. In the original Settings training
windows, 102,935 decoded positions had a redirected handler. The five
guards matched 7,304 adjacent pairs (7.10%). Four more guards brought
that estimate to 14,309 (13.90%). These counts include decoded slots
after taken branches. They do not measure executed guard hits.

| New edge | Matches | Source observations | Match rate |
| --- | ---: | ---: | ---: |
| 9036 → 8928 | 2,551 | 5,712 | 44.7% |
| 8606 → 8606 | 1,137 | 2,041 | 55.7% |
| 8924 → 8924 | 1,105 | 2,026 | 54.5% |
| 8826 → 8826 | 2,212 | 8,561 | 25.8% |

The first edge connects 8310 → 9036 and 8928 → 8917. Of its 2,551
matches, 2,532 occur in that exact four-handler sequence (1,457 during
ordinary drags and 1,075 during profiled drags). The sequence is a better
signal than 9036 alone. The terminal conditional branch retains its
original taken path.

Wasm forward branches require the sources to precede their targets.
The experiment orders guard sources by dependency and uses a nested
loop for a self edge. A self hit reinitializes the handler's scratch
locals, while a miss returns to the outer switch. In the d8 ARM64
single-slot warmup, all three chain hits fall through. A self hit
executes a conditional branch back to the handler including V8's
interrupt check. The miss also needs a register move and a branch
through a shared stub.

| Variant | AArch64 Wasm B | d8 warm ARM64 B |
| --- | ---: | ---: |
| Five | 29,196 | 27,736 |
| Five plus chain | 29,213 | 27,744 |
| Five plus three self edges | 29,237 | 27,976 |
| Chain plus two load self edges | 29,241 | 27,904 |
| All nine | 29,252 | 27,984 |

In a separate Chrome boot trace the nine-edge variant generated 82,588 B
of Liftoff instructions and 32,512 B of TurboFan instructions. TurboFan
grew by 248 B over the five-edge carry build.

The experimental guard benchmark
used d8 15.8.62 and the same AArch64 boot-cache module. Each number is
the median of three process medians, each based on 21 measured batches
with rotating module order. Units are ns/slot. The layout control emits
the five baseline guards with the nine-edge case ordering. The six-edge
variant adds only 9036 → 8928 to the baseline.

| Stream | Five | Layout control | Six | Nine |
| --- | ---: | ---: | ---: | ---: |
| Chain with scalar end | 0.735 | 0.737 | 0.670 | 0.712 |
| Repeated integer | 0.932 | 0.930 | 0.930 | 0.793 |
| Repeated load pairs | 1.591 | 1.586 | 1.586 | 1.455 |
| Mixed six IDs | 5.416 | 5.424 | 5.270 | 4.868 |
| Hot eight | 5.335 | 5.287 | 5.310 | 5.220 |
| Settings integer weights | 5.511 | 5.473 | 5.489 | 5.287 |
| Integer cycle | 1.241 | 1.256 | 1.253 | 1.254 |
| 8310 → 9036 alternating | 0.465 | 0.468 | 0.484 | 0.484 |
| Uniform integer | 6.083 | 6.083 | 6.108 | 6.084 |

The alternating pair always misses the new prediction after 9036.
It took 4.1% longer with nine guards. Repeated integer and load streams
improved by 14.8% and 8.5%. Neither isolates end-to-end guest behavior.

Chrome ran Android 13 with WebGPU and two vCPUs on the M5 Max. The first
row is the previous carry trial. The next two are fresh launches, with
eight timed drags and six extra profiled drags. CPU columns sum both
vCPU workers per profiled frame and the interpreter includes the loop.

| Build | First frame s | Home s | FPS | p95 ms | Profile FPS | Interpreter ms | Loop ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Five, previous | 61.55 | 106.76 | 31.16 | 47.06 | 29.57 | 6.28 | 3.47 |
| Nine | 62.18 | 122.19 | 29.31 | 50.81 | 30.30 | 6.48 | 3.48 |
| Five, repeat | 65.19 | 104.60 | 29.47 | 46.74 | 28.50 | 6.48 | 3.67 |

There were no reported guest errors or JIT install failures. The nine
guards reduced sampled loop time against the repeat but left total
interpreter time flat. One new run per configuration gives insufficient
evidence to attribute boot or FPS differences to the change. Keep the
five production guards. The additional four and the experimental emitter were retired.

## Browser AArch64 JIT coverage

### Why a hot block can stay in the interpreter

On the SMP path a linked-cache miss reaches the first-word eligibility
test in [InitializeArmDirectBlock](../libfibercpu/src/jit/arm_direct_jit.cpp).
A recognized system hint passes `BindOperation`. Once the hot count
expires, `CompileBrowserLane` requests shared Wasm code. If the builder
returns empty bytes, there is no install attempt and the block continues
to use the interpreter. This case does not increment the JS install
failure count.

The original [Wasm emitter](../libfibercpu/src/jit/arm_wasm_builder.cpp)
recognized a literal NOP but had no emitter for BTI. The first BTI
therefore stopped the prefix with zero instructions. Two six-word
probes used BTI c, ADRP, LDRB, CBZ, an atomic operation and RET. The
LDADDL and CASA cases both passed the eligibility test and returned
zero bytes. Changing only BTI c to NOP produced a 321-byte module in
both cases. After the BTI change the original words produced 321 bytes
with mask 0x0f. A taken CBZ leaves through the existing branch path.
On fallthrough the atomic operation still replays in the interpreter.

The fix follows the existing interpreter semantics for all four BTI
hints and keeps guest ordinals intact. A second change lowers MRS
TPIDR_EL0 to a load from the current CPU state. The value is read on
each execution so shared code observes thread changes. XZR discards
the result. Other system operations retain their existing behavior.

### Offline compiler replay

The independent Android word capture used for baking validation
(`capture2`) sampled interpreter entries. The boot window ends at
desktop. Eight ordinary drags and six separately profiled drags use
the recorded input windows. The first word was BTI c in 100,539 of
206,592 boot samples and 2,195 of 10,624 ordinary scroll samples.
One exact block starting with BTI c and EOR accounted for 69,507
boot samples, so this mix is very workload dependent.

The replay deduplicated to 44,519 word sequences, retained frequency
weights and ran each through the Browser SMP decoder and the shared
Wasm compiler in Node. Each sequence ended at a synthetic page boundary
to preserve the recorded length. No guest code was executed. Nonempty
counts modules with any compiled prefix. Full counts prefixes reaching
the end of the decoded words. Position coverage sums prefix lengths
including skipped hints and NOPs. Early exits, actual memory hits,
admission thresholds, installation and eviction are outside this replay.

| Window | Compiler | Nonempty blocks | Full blocks | Covered positions |
| --- | --- | ---: | ---: | ---: |
| Boot | Baseline | 43.65% | 39.76% | 28.83% |
| Boot | BTI | 92.32% | 76.98% | 92.46% |
| Boot | BTI and thread pointer | 93.93% | 79.86% | 94.47% |
| Scroll | Baseline | 63.49% | 57.01% | 65.03% |
| Scroll | BTI | 84.15% | 58.64% | 79.27% |
| Scroll | BTI and thread pointer | 86.88% | 64.22% | 86.18% |
| Profile | Baseline | 56.34% | 50.45% | 61.92% |
| Profile | BTI | 79.78% | 51.20% | 76.16% |
| Profile | BTI and thread pointer | 82.97% | 56.84% | 82.85% |

After both changes, 1,104 of 1,394 empty scroll samples began with DC
ZVA. They account for only 1,104 of the 12,469 uncovered positions.
A further 2,407 blocks compiled partially. The atomic helper family
alone contributed 1,922 six-word blocks in the scroll window. Counting
block entries alone understates the cost of interpreter suffixes.

[Raw replay counts](../tests/browser/dispatch-study/jit-coverage-replay.csv)
include all three builds and the number of blocks starting with each
of BTI c, MRS TPIDR_EL0 and DC ZVA. These are entry-weighted counts
from the original capture, not the post-change runtime distribution.

### Android timing

Release AArch64, Android 13, two vCPUs, WebGPU, boot cache and the five
original guards on Chrome 158.0.8127.108, M5 Max. Eight drags supply
FPS and p95. The last three columns sum sampled CPU self time on the
two vCPUs per frame in six extra profiled drags. The second baseline
is the nearest control. All four runs finished without reported guest
errors or JIT installation failures.

| Build | First frame s | Home s | FPS | p95 ms | Profile FPS | Interpreter ms | JIT ms | Linked ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Baseline 1 | 61.55 | 106.76 | 31.16 | 47.06 | 29.57 | 6.28 | 8.10 | 4.15 |
| Baseline 2 | 65.19 | 104.60 | 29.47 | 46.74 | 28.50 | 6.48 | 8.62 | 4.26 |
| BTI | 63.78 | 109.74 | 32.36 | 41.80 | 28.50 | 6.11 | 8.27 | 4.25 |
| BTI and thread pointer | 60.92 | 100.29 | 31.37 | 47.35 | 29.25 | 5.90 | 8.70 | 4.06 |

The interpreter share dropped, while the combined CPU totals for BTI
and BTI plus thread pointer were nearly identical at 18.63 and 18.66 ms
per frame. Each change has one timing run. The data supports broader
compiler coverage but does not establish a stable FPS improvement.

The final release link shifted the native function table by one slot.
The five guards resolved by symbol as expected. The dispatch loop
was function 15672 with window base 8287, scalar warmup slot 8311
and a 29,196-byte body. Earlier absolute indices in this study apply
only to the earlier links.

### Live block entries

A separate local diagnostic build of the combined change sampled
`CountJitBlockEntry` before decrementing the hot counter. Each thread
used a randomized interval averaging 4,096 observed entries. A record
contains the lane, route, decoded length, first word and remaining hot
count. The logger batched 256 samples per console message. The batch
timestamp determines its phase, so samples near drag boundaries can
land in a neighboring window. All lanes were included.

The diagnostic added a thread-local counter and a call on the sampled
path. A local copy of the guarded emitter preserved these two extra
operations in conditional handlers. The release emitter and timing builds
contain no coverage probe. This run is excluded from the timing table.

A block with FastJitFlag counts as dynamic JIT. A remaining entry equal
to the first handler counts as interpreter. Other entries use linked
code. These [sample counts](../tests/browser/dispatch-study/jit-coverage-live.csv)
describe observed entry routes only. A JIT prefix can replay a suffix,
self loops inside generated code bypass the hook and a taken branch
can retire fewer instructions than the decoded length.

| Window | Samples | Dynamic JIT | Linked cache | Interpreter |
| --- | ---: | ---: | ---: | ---: |
| Boot | 167,168 | 18.59% | 60.22% | 21.19% |
| Eight drags | 11,520 | 38.52% | 37.63% | 23.85% |
| Six profiled drags | 5,888 | 40.85% | 36.94% | 22.21% |

During ordinary drags 97 of 108 BTI c starts and 97 of 104 TPIDR_EL0
reads at block start entered dynamic JIT. The original offline capture
and this live sample have different selection criteria. Their percentages
cannot be subtracted to estimate a change in total JIT coverage.

The [Android preset](../spec/android/device-v1.json) uses a starting
count of 2,048. Of 2,748 interpreter entries during ordinary drags, 2,667
still had a positive counter, including 2,013 with more than 1,024 to go.
A positive counter can reflect a new or rearmed block. Zero can include
ineligible or pending entries as well as empty compilations. Among the 81
zero-count samples, 26 began with FADD, 12 with FCMP and 12 with DC ZVA.
The next useful comparison is to vary the threshold while measuring code
generation CPU, evictions, interpreter suffixes and frame intervals.

### Android JIT threshold sweep

The release above with BTI and TPIDR_EL0 support supplied the same native
module and symbol map for every run. Only the threshold in the embedded
Android policy and the corresponding resource hash and compressed copies
changed. Each case used a fresh local origin and Chrome profile. Short
independent diagnostic launches observed the expected maximum counter
at all four settings. The timed runs used the original release without
the coverage hook, with the same function-specific print flag as the
earlier control.

The [local test tools](../tests/browser/dispatch-study/README.md#compare-android-jit-thresholds)
prepare a copy and summarize [individual runs](../tests/browser/dispatch-study/jit-threshold-results.csv).
Run order was 2048, 1024, 512, 256, 1024, 2048. The final two runs repeat
the closest candidates in reverse order. The previous control above is
excluded from these comparisons.

Each launch included two warmups, eight ordinary Settings drags for
frame timings and six extra drags for CPU profiles. The last three
timing columns below sum worker samples per profiled frame. Emit covers
the inclusive CompileArmWasmBlock stack. Install covers InstallBrowserModule
including cache lookups, synchronous compilation on misses, instantiation
and publication. Background V8 compiler threads are outside these samples.
Short stacks have few samples, so the times are approximate.

The two repeated settings use arithmetic means of the per-run metrics,
including the per-run p95, without pooling individual frames.

| Threshold | Runs | First frame s | Home s | FPS | p95 ms | Interpreter ms | Emit ms | Install ms |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2048 | 2 | 61.43 | 102.01 | 29.41 | 50.90 | 5.602 | 0.021 | 0.115 |
| 1024 | 2 | 63.09 | 105.44 | 28.61 | 53.11 | 5.591 | 0.086 | 0.238 |
| 512 | 1 | 68.82 | 108.43 | 26.91 | 52.33 | 5.623 | 0.257 | 0.764 |
| 256 | 1 | 71.92 | 129.46 | 22.65 | 61.90 | 5.561 | 0.580 | 1.844 |

The [Android scheduler](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs)
reports new compilations as installations minus local and peer reuse.
The following counters span the entire session. The two repeated
settings again use per-run averages.

| Threshold | Compilations | Peer reuse | Local reuse | JIT evictions | Global cache reclaims |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 2048 | 6,945.5 | 3,969 | 6,546 | 12,299.5 | 11 |
| 1024 | 15,799 | 7,942.5 | 16,184.5 | 36,054 | 12 |
| 512 | 45,153 | 20,951 | 38,551 | 100,803 | 12 |
| 256 | 144,663 | 53,314 | 82,875 | 274,459 | 12 |

[Each Browser SMP lane](../libfibercpu/src/browser_smp.h) has 1,024
direct JIT slots. [The lane path](../libfibercpu/src/jit/arm_direct_jit.cpp)
runs before the owner batch path. WasmJitBatchSlots=4096 does not set
lane capacity. Replacing an occupied slot returns the old block to
the interpreter and rearms its hot count. Cached modules can therefore
avoid compilation while still paying for emission and installation.
The global code cache operates separately. Its logged reclaim count
changed much less than the per-lane replacement count.

Keep 2048 for now. Both 1024 FPS measurements fell inside the range of
the two controls (27.87 to 30.95 FPS). At 1024 the sampled interpreter
cost fell by only 0.011 ms/frame while compilations increased 2.27x
and evictions 2.93x. At 256 the emitter and installer together cost
2.424 ms/frame compared with 0.135 at 2048. These CPU samples do not
measure the fraction of block entries reaching JIT. To distinguish
capacity pressure from cold blocks, vary lane capacity at 2048 and
1024 and count reentries after eviction during drags separately from
first visits.

### Browser SMP lane capacity

The [SMP implementation](../libfibercpu/src/jit/arm_direct_jit.cpp) now
uses `WasmJitBatchSlots` for each vCPU's dynamic table range. The Android
policy already specifies 4096. No policy files changed. The previous
sweep used 1024 effective slots throughout. Module LRU limits, linked
boot handlers, clock replacement and eviction rearm thresholds are
unchanged. The range is allocated on first use. A reused worker can
reuse a sufficiently large reservation or grow a new contiguous range.
Each lane tracks only the requested number of slots.

The [capacity runs](../tests/browser/dispatch-study/jit-capacity-results.csv)
used the same release Wasm binary, native symbols, guest image, Chrome
version and scroll protocol across configurations. Case names are
`s<slots>h<threshold>`. The first 4096/2048 boot overlapped the separate
diagnostic build, so the table uses the clean repeat. The CSV retains
both. Each other cell has one run. FPS and p95 are from eight ordinary
drags. Interpreter and emit + install times are summed vCPU worker
samples per frame during six extra drags. Compiles and evictions include
boot through shutdown.

| Hot count | Slots | Home s | FPS | p95 ms | Interpreter ms | Emit + install ms | Compiles | Evictions |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2048 | 1024 | 100.02 | 31.33 | 47.22 | 6.406 | 0.176 | 6,634 | 12,515 |
| 2048 | 2048 | 103.70 | 31.41 | 45.96 | 5.476 | 0.085 | 6,988 | 6,246 |
| 2048 | 4096 | 105.33 | 30.79 | 45.54 | 5.352 | 0.064 | 6,522 | 1,029 |
| 2048 | 8192 | 101.61 | 29.33 | 50.51 | 5.448 | 0.088 | 7,191 | 0 |
| 1024 | 1024 | 107.38 | 28.01 | 57.14 | 6.459 | 0.293 | 17,459 | 39,260 |
| 1024 | 2048 | 101.18 | 28.80 | 53.46 | 5.554 | 0.421 | 15,582 | 25,897 |
| 1024 | 4096 | 99.35 | 28.32 | 54.45 | 5.033 | 0.206 | 16,690 | 15,025 |
| 1024 | 8192 | 108.51 | 28.94 | 52.01 | 4.964 | 0.252 | 15,491 | 0 |

At 2048 hot entries, increasing capacity from 1024 to 4096 reduced
evictions by 91.8%. Installs fell from 16,357 to 14,791, while new
compilations moved only from 6,634 to 6,522. An eviction counts a slot
replacement even if the victim never runs again. An install can also
follow address space invalidation or a switch to another lane. At 8192
slots there were no lane evictions at either threshold, yet lowering
the threshold still more than doubled new compilations. Retain the
Android policy of 4096 slots and a 2048 threshold. This sweep does not
establish a repeatable FPS improvement from increasing capacity.

#### Interpreter entries following lane eviction

For two separate diagnostic launches at threshold 2048, the coverage
probe marked a live block on lane eviction and cleared the mark on
successful lane reinstall. A newly decoded block starts unmarked, even
at the same guest PC. The mark identifies interpreter visits after
eviction during that block's lifetime. It does not track code lost to
global reclamation, invalidate/redecode cycles or another lane's copy.
The count includes repeated visits while the block heats up again.
The probe samples approximately one in 4096 block entries and assigns
batches of 256 samples to drag windows by log time. Boundary error
and run variation limit precision. RenderThread instrumentation was
active on both launches. Their frame rates are excluded above.

[Sample counts](../tests/browser/dispatch-study/jit-capacity-coverage.csv)
include both SMP lanes and solo dispatch. The first three percentages
use all sampled block entries as the denominator. The last column
counts marked entries among interpreter entries only.

| Drags | Slots | Dynamic JIT | Linked | Interpreter | Previously evicted / interpreter |
| --- | ---: | ---: | ---: | ---: | ---: |
| Ordinary | 1024 | 48.21% | 33.22% | 18.57% | 47 / 2,948 (1.59%) |
| Ordinary | 4096 | 49.47% | 33.78% | 16.75% | 5 / 2,573 (0.19%) |
| Profiled | 1024 | 50.07% | 33.98% | 15.95% | 164 / 1,756 (9.34%) |
| Profiled | 4096 | 55.92% | 31.04% | 13.05% | 0 / 1,336 (0%) |

Even with 1024 slots, most interpreter entries in these windows had
no observed prior eviction on the same live block. With 4096 slots,
2,513 of 2,573 ordinary interpreter entries had a positive hot counter.
The [Settings RenderThread breakdown](browser-android-renderthread.md)
separates HWUI execution from gaps after GLES and futex calls.
