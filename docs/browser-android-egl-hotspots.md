# Cold SwiftShader LLVM hot-path profiling and bounded Wasm JIT trials

Baseline `2a2a68fe`, independent worktree, follow-up to the
[Native/Browser EGL worker comparison](browser-android-egl-native-compare.md).
All measurements use the same actual prepared probe image SHA-256
`6701b668fac9ff37d25a9fffca04886c023889e629e6b60f30e4b724b911a191`
and retained actual probe binary SHA-256
`514a70fa6724abd2053f3a90aefa549b4ef9ed234e0b48cff4233ddba97895c5`.
Fresh Browser guest, one AArch64 vCPU, 1536 MiB, 540×320 software
Wayland SHM, 1.5m baking, exact Wasm JIT, **8 MiB decoded cache and
1,024 slots in all runs**. No guest, fence, timeout, property,
input, Host GL, or service changes. Four 90-second windows were
chosen initially (original and three independent experiment
builds); one further original/preflight pair used only 45 seconds
each because the fixture had already terminated within that time.
No long Launcher boot.

## Profile what actually executes

Opt-in `PodishBootProfile=true` and `PodishAArch64HotProfile=true`
enable native counters only for the measured EGL fixture's engines,
activated by its existing 500 ms per-thread profile. No hot-path
counter checks are compiled in the default build.

* Retired instruction count is the actual AArch64 run result.
* Dynamic block entries count actual threaded/compiled dispatch
  entry including direct chaining. A compiled-entry count does
  not imply that every member executed in generated code; a prefix
  may return to the regular handler.
* Each 256th actual block entry samples its first guest instruction
  Kind. This is a dynamic first-ordinal sample, not an exact opcode
  retirement histogram. Fixed-period sampling may alias periodic
  workloads; do not attribute all instructions to that distribution.
* Decode lookup hit/miss counts include slow dispatcher decode
  probes, not every direct link. One in 64 misses measures
  host wall elapsed through block decode/cache insertion.
* Actual emitted byte length and module build/install wall are
  distinguished from empty builder results, no-slot denial, and
  installation failure. A static prefix stop reason is not proof
  that a subsequent opcode actually ran.
* Existing actual guest futex, worker mapping, per-thread slice/
  ready timing and Chrome renderer/JS module construction reports
  provide context. Builder/decode sampled host times use the
  coarse Wasm clock, not exclusive flamegraph percentages; they
  include diagnostic measurement overhead.

The new profiler emits per-TID cumulative counters; the summary
script subtracts snapshots near measured wait boundaries. The
diagnostic branch is separate from the final small optimization.

### Baseline actual worker (TID 197, 25.044–37.111 s)

| Counter | Measured |
|---|---:|
| Retired guest instructions | 161,286,739 |
| Dynamic block entries | 21,055,516 |
| Generated-code entries | **0** |
| Decode lookup hit / miss | 368,335 / 126,148 |
| Decode miss timing samples | 1,971 (1.4 ms observed; ~89.6 ms extrapolation) |
| JIT-eligible/ineligible initialized blocks | 126,145 / 0 |
| Actual compile attempts | 26,064 |
| Empty builder result | 45 |
| No-slot denial after nonempty emission | **26,019** |
| Successful installs / install failures | **0 / 0** |
| Bytes generated then discarded | **26,392,439** |
| Builder time / denied build time | 85.295 / **85.290 ms** |
| Worker slice wall / summed ready queue | 1,070.4 / 8,658.6 ms |

Builder time is ~8% of sampled worker slice wall. Sampled decode
time extrapolates to another ~8%; do not treat these approximate
ratios as exhaustive exclusive CPU attribution. The no-owner
fallback path also scanned 1,024 slots for every denied nonempty
module, or 26,643,456 slot visits by the original loop, without
ever installing one. That is a code-structure calculation, not
a measured scan-wall counter. First-frame rendering still occurred
at T+36.539; actual cold fence was UNSIGNALED after its 2+2+8 s
waits (exit 1).

The dynamic 82,248 first-ordinal samples are dominated by:

| Kind | Samples |
|---|---:|
| LoadStoreImmediate | 26,084 |
| AddSubImmediate | 15,423 |
| LogicalShifted | 8,700 |
| LoadStorePair | 8,049 |
| AddSubShifted | 5,610 |

These common scalar and memory kinds already have builder paths.
Of 26,064 actual attempts, only 45 returned no module (41
unsupported-emitter, 4 non-retained-page). There were 1,673
static unsupported prefix stops, mostly System (1,607), but
many partial modules remained nonempty. Filling one obscure
opcode gap is not supported as the primary bottleneck: **the
worker had no available JIT slot and executed zero generated
blocks**. Actual mapped embedded LLVM codegen was established
in the preceding study. Neither ART nor a lost completed GPU
signal explains this observation.

## Rejected fair-use trials, same fixed table budget

Two temporary code experiments were run in the independent
checkout and then completely removed from production source:

1. Protect up to 16 slots per arena, borrowing oldest blocks
   only from the largest overrepresented donor until the
   requester reaches that floor; then use the original own-arena
   eviction. Transfer the exact old owner and rearm threshold
   only after successful installation. Avoid generating a module
   with no possible slot. No global FIFO replacement.
2. The same protected share, but at saturation require an
   additional 512 actual block entries to reconfirm heat for
   default hot thresholds, with rearm 512; explicit thresholds
   retain their old semantics.

Both create genuine generated-code entries for the worker.
The protected-share trial's real module churn was enormous:
653,188 global JS modules by 20.22 s, 1,397,805 by 40.22 s,
2,848,356 by 80.25 s (26.13 s accumulated synchronous module
construction). The original profile had approximately 18,270
modules and 279 ms construction near 87.5 s. The additional
heat requirement reduced but did not remove churn (376,604
modules / 3.99 s at 40.225 s). Neither variant is a viable
optimization, despite the correction to late-arena admission.

| Actual trial | First Wayland frame | Cold submit | Worker retired near final wait | Generated entries | Cold EGL gate |
|---|---:|---:|---:|---:|---|
| Original | 36.539 s | 1,609 ms | 161.29M | 0 | fail |
| Protected share | None by 90 s | 5,941 ms | 6.69M | 193,033 | fail |
| Share + heat512 | 47.189 s | 2,634 ms | 71.67M | 1,367,968 | fail |

All three probes really remained UNSIGNALED through their
bounded follow-through and exited 1; no pixels were read.
The rejected candidate's Wasm conformance including protected
transfer, original-owner rearm and donor-destruction test
passed 4/4. It still regressed performance. Do not infer a
deployable throughput fix from conformance alone. The compressed
experiment diffs are **evidence only**, relative to diagnostic
commit 9dc6bff8; neither is present in production files.

## Small measurable optimization: reject impossible installation early

The surviving small slice retains the original per-arena
victim policy, default threshold, capacity and ownership semantics.
It checks whether the table is full **before** building Wasm
module bytes. A scoped arena's exact live-slot count is
maintained on allocation, release and reset, so an arena with
zero owned slots immediately rejects instead of scanning the
entire table. If a full table has an own-arena victim, use that
same selected slot after successful byte emission; never evict
or publish on failed compilation/installation. The owner thread
is synchronous across the check/build/install. The unscoped
IA-32 selection and slot-copy semantics are unchanged. The
count map has at most one entry per live scoped arena and
does not increase the 1,024-slot budget.

A deterministic Wasm test fills all slots in a distinct
address space, verifies a newcomer still interprets correct
instructions and cannot steal an entry, then destroys the
donor and verifies the newcomer can install its distinct code.
Existing local eviction threshold behavior remains tested.

Two sequential A/B pairs with identical guest and diagnostic
build type, measured near the actual cold wait:

| Metric | First original | First preflight | Repeat original | Repeat preflight |
|---|---:|---:|---:|---:|
| Worker retired instructions | 161.29M | 179.21M | 132.68M | 199.77M |
| Worker slice wall | 1,070.4 ms | 1,082.9 ms | 960.2 ms | 1,288.5 ms |
| Retired per slice second | 150.7M | **165.5M** | 138.2M | **155.0M** |
| Normalized throughput improvement | — | **+9.8%** | — | **+12.1%** |
| Bytes built / discarded on worker | 26.39MB | **0** | 21.70MB | **0** |
| Worker denied builder wall | 85.29 ms | **0** | 73.68 ms | **0** |
| Actual first Wayland frame | 36.539 s | 35.209 s | 37.282 s | 34.865 s |
| Cold draw submission | 1,608.56 ms | 1,769.10 ms | 2,067.78 ms | 1,604.60 ms |
| Strict 2s initial EGL wait | fail | fail | fail | fail |

The original and optimized producer remained zero-JIT in both
pairs. The elimination of exact wasted emission/scan work and
the normalized slice throughput gain are real local improvements;
cold draw wall is variable and the gate is not solved. The two
pairs are bounded observations, not a statistically powered
benchmark of full Android startup. Global module counts remained
around 18k and renderer RSS at T+40 remained ~1.74–1.79 GB,
rather than the fair trials' multi-million module churn.
No new Launcher or input acceptance is claimed. This is
**a useful independent CPU work reduction, not a fix for the
remaining cold EGL deadline**.

## Reproduce

Publish with the original profile recipe, but also set
`-p:PodishAArch64HotProfile=true` for native AArch64 counters.
Use the same prepared image and a 45- or 90-second observer
window. For each run find the actual probe's producer TID
from its existing thread/futex lines, then summarize its
actual interval:

```sh
python3 tests/android/summarize-aarch64-hot-profile.py \\
  /tmp/browser-console.log --tid 197 --start 25.161 --end 37.111
```

Build diagnostic commit `9dc6bff8` for original policy,
and independent preflight commit `04240b6b` for the surviving
optimization. Summary helper is `0a06691a`. Do not apply rejected experiment patches
to the product. The actual consumer must still demand
the original fixture PASS, service exit 0 and real red pixels;
this Browser gate has not yet passed.

Evidence directory:
[original profile and summary](browser-android-egl-hotspots-evidence/profile-summary.txt),
[preflight profile and summary](browser-android-egl-hotspots-evidence/preflight-summary.txt),
[original repeat](browser-android-egl-hotspots-evidence/base-repeat-summary.txt),
[preflight repeat](browser-android-egl-hotspots-evidence/preflight-repeat-summary.txt),
[actual timeline](browser-android-egl-hotspots-evidence/timeline.txt).
The six compressed original console logs and rejected
experiment diffs are retained alongside these summaries.

Next boundary: the table-admission problem needs a policy
that preserves useful hot code instead of churn; the two
conceivable protected-share variants failed. Improving
runnable time fairness or reuse-aware hot admission has to
be validated with this same short strict EGL gate before
any long Launcher run.

## Final regression

* Normal dual-guest Native managed regressions (AArch64, waits,
  Binder and asynchronous syscalls): **117/117**.
* Native C++ AArch64 conformance with native exact JIT: **12/12**,
  including hardware differential and native JIT pool tests.
* Actual Wasm C++ conformance (including builder, instructions,
  MMU and full-table/no-owner/release test): **4/4** with diagnostic
  enabled, and **4/4** with hot profiling disabled.
* Final Browser Release publish with hot profiling disabled:
  successful; actual legacy Browser blocking I/O fixture returned
  guest exit 0. Python existing fixture/parser tests passed 4/4.

The final code retains default 8 MiB / 1,024 slots;
the rejected protected-share and heat-policy changes are absent.
